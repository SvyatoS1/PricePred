using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using PricePred.Application.Common.Interfaces;
using PricePred.Application.Dynamics;
using PricePred.Application.Pricing;
using PricePred.Application.Recommendations;
using PricePred.Domain.Entities;
using PricePred.Infrastructure.Erp;

namespace PricePred.Web.Dashboard;

internal sealed class DashboardService(IServiceScopeFactory scopes, AuthenticationStateProvider auth) : IDashboardService
{
    public Task<PagedResult<PendingRecommendationItem>> GetPendingAsync(PendingQuery query, CancellationToken ct = default) =>
        InScopeAsync(sp => sp.GetRequiredService<IRecommendationQueries>().GetPendingAsync(query, ct));

    public Task<IReadOnlyList<string>> GetCategoriesAsync(CancellationToken ct = default) =>
        InScopeAsync(sp => sp.GetRequiredService<IRecommendationQueries>().GetCategoriesAsync(ct));

    public Task<ProductView?> GetProductAsync(Guid productId, CancellationToken ct = default) =>
        InScopeAsync(async sp =>
        {
            var product = await sp.GetRequiredService<IProductRepository>().GetByIdAsync(productId, ct);
            return product is null
                ? null
                : new ProductView(product, PriceGuardrailService.ComputeFeasibleBounds(product, product.CurrentPrice));
        });

    public Task<RecommendationView?> GetCurrentRecommendationAsync(Guid productId, CancellationToken ct = default) =>
        InScopeAsync(async sp =>
        {
            var rec = await sp.GetRequiredService<IPriceRecommendationRepository>().GetPendingForProductAsync(productId);
            return rec is null ? null : new RecommendationView(rec, ExplanationView.Parse(rec.ShapValuesJson));
        });

    public async Task<ActionResult> ConfirmAsync(Guid productId, Guid recommendationId, CancellationToken ct = default)
    {
        if (await CurrentUserIdAsync() is not { } userId) return Denied;

        var result = await InScopeAsync(sp => sp.GetRequiredService<ConfirmRecommendationUseCase>()
            .ExecuteAsync(new ConfirmRecommendationCommand(productId, recommendationId, userId), ct));

        return result.Outcome switch
        {
            ConfirmOutcome.Confirmed => new ActionResult(ActionKind.Success, NewPrice: result.NewPrice, DynamicsPushQueued: result.DynamicsPushQueued),
            ConfirmOutcome.NotFound => new ActionResult(ActionKind.NotFound, "There is no recommendation awaiting review for this product."),
            _ => new ActionResult(ActionKind.Stale, StaleMessage(result.Reason)),
        };
    }

    public async Task<ActionResult> OverrideAsync(Guid productId, decimal price, Guid recommendationId, CancellationToken ct = default)
    {
        if (await CurrentUserIdAsync() is not { } userId) return Denied;

        var result = await InScopeAsync(sp => sp.GetRequiredService<OverrideRecommendationUseCase>()
            .ExecuteAsync(new OverrideRecommendationCommand(productId, price, recommendationId, userId), ct));

        return result.Outcome switch
        {
            OverrideOutcome.Applied => new ActionResult(ActionKind.Success, NewPrice: result.NewPrice, DynamicsPushQueued: result.DynamicsPushQueued),
            OverrideOutcome.NotFound => new ActionResult(ActionKind.NotFound, "There is no recommendation awaiting review for this product."),
            OverrideOutcome.Conflict => new ActionResult(ActionKind.Stale, StaleMessage(result.Reason)),
            _ => new ActionResult(ActionKind.Invalid,
                result.LowerBound is { } lo && result.UpperBound is { } hi
                    ? $"The price does not meet the product's rules. Allowed range: {Ui.Price(lo)} to {Ui.Price(hi)}."
                    : "The price does not meet the product's rules.",
                LowerBound: result.LowerBound, UpperBound: result.UpperBound),
        };
    }

    public Task<IReadOnlyList<AuditLogItem>> GetAuditAsync(Guid productId, CancellationToken ct = default) =>
        InScopeAsync(sp => sp.GetRequiredService<IAuditLogRepository>().GetForProductAsync(productId, 200, ct));

    public Task<IReadOnlyList<PriceRecommendation>> GetRecommendationHistoryAsync(Guid productId, CancellationToken ct = default) =>
        InScopeAsync(async sp =>
        {
            var history = await sp.GetRequiredService<IPriceRecommendationRepository>().GetHistoryForProductAsync(productId, HistoryRows, ct);
            // The history table shows no explanation. Dropping the (large) SHAP document keeps the page's persisted
            // prerender state small, which has to travel back over the SignalR circuit (hub message limit).
            foreach (var recommendation in history) recommendation.ShapValuesJson = null;
            return history;
        });

    /// <summary>How many recommendations the history page shows (newest first).</summary>
    internal const int HistoryRows = 100;

    /// <summary>How many pushes the history page shows (newest first).</summary>
    internal const int PushRows = 50;

    public Task<SyncStatusView> GetSyncStatusAsync(CancellationToken ct = default) =>
        InScopeAsync(async sp => new SyncStatusView(
            sp.GetRequiredService<ErpOptions>().IsMock,
            await sp.GetRequiredService<DynamicsSyncStatusQuery>().GetAsync(ct),
            sp.GetRequiredService<ErpOptions>().SystemName));

    public Task<IReadOnlyList<ProductRuleChangeItem>> GetRuleChangesAsync(Guid productId, CancellationToken ct = default) =>
        InScopeAsync(sp => sp.GetRequiredService<IProductRepository>().GetRuleChangesAsync(productId, PushRows, ct));

    public Task<IReadOnlyList<PricePush>> GetPushesAsync(Guid productId, CancellationToken ct = default) =>
        InScopeAsync(sp => sp.GetRequiredService<IPricePushRepository>().GetForProductAsync(productId, PushRows, ct));

    public async Task<int> RetryFailedPushesAsync(CancellationToken ct = default)
    {
        if (await CurrentUserIdAsync() is null) return 0;
        return await InScopeAsync(sp => sp.GetRequiredService<RetryFailedPushesUseCase>().ExecuteAsync(ct));
    }

    private static readonly ActionResult Denied = new(ActionKind.NotFound, "You need to sign in.");

    internal static string StaleMessage(string? reason) => reason switch
    {
        ConfirmRecommendationUseCase.ConcurrentRulesChangeReason =>
            "An administrator changed this product's rules while the decision was being saved. Nothing was changed: reload the data and decide again.",
        ConfirmRecommendationUseCase.ConcurrentPriceChangeReason =>
            "The product's price changed while the decision was being saved (for example, by an ERP price import). Nothing was changed: reload the data and decide again.",
        ConfirmRecommendationUseCase.PriceChangedReason =>
            "The product's price changed after the recommendation was calculated, and the recommended price no longer fits the rules around the new price. Wait for the next recalculation.",
        ConfirmRecommendationUseCase.RulesConflictReason =>
            "The product's rules contradict each other (margin, maximum change, price range). Fix the product's settings.",
        ConfirmRecommendationUseCase.GuardrailsReason =>
            "The recommended price no longer meets the product's rules (the product data changed). Wait for the next recalculation.",
        _ => "The recommendation was replaced by a new recalculation. Reload the page and try again.",
    };

    private async Task<Guid?> CurrentUserIdAsync()
    {
        var state = await auth.GetAuthenticationStateAsync();
        return Guid.TryParse(state.User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;
    }

    private async Task<T> InScopeAsync<T>(Func<IServiceProvider, Task<T>> action)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await action(scope.ServiceProvider);
    }
}
