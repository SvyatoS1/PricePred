using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using PricePred.Application.Common.Interfaces;
using PricePred.Application.Pricing;
using PricePred.Application.Recommendations;
using PricePred.Domain.Entities;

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
            ConfirmOutcome.Confirmed => new ActionResult(ActionKind.Success, NewPrice: result.NewPrice),
            ConfirmOutcome.NotFound => new ActionResult(ActionKind.NotFound, "Для цього товару немає рекомендації, що очікує перегляду."),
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
            OverrideOutcome.Applied => new ActionResult(ActionKind.Success, NewPrice: result.NewPrice),
            OverrideOutcome.NotFound => new ActionResult(ActionKind.NotFound, "Для цього товару немає рекомендації, що очікує перегляду."),
            OverrideOutcome.Conflict => new ActionResult(ActionKind.Stale, StaleMessage(result.Reason)),
            _ => new ActionResult(ActionKind.Invalid,
                result.LowerBound is { } lo && result.UpperBound is { } hi
                    ? $"Ціна не відповідає правилам товару. Дозволений діапазон: від {Uk.Price(lo)} до {Uk.Price(hi)}."
                    : "Ціна не відповідає правилам товару.",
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

    private static readonly ActionResult Denied = new(ActionKind.NotFound, "Потрібно увійти в систему.");

    private static string StaleMessage(string? reason) =>
        reason == ConfirmRecommendationUseCase.GuardrailsReason
            ? "Рекомендована ціна більше не відповідає правилам товару (дані товару змінилися). Дочекайтеся нового перерахунку."
            : "Рекомендацію замінено новим перерахунком. Оновіть сторінку та повторіть дію.";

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
