using PricePred.Application.Common.Interfaces;
using PricePred.Application.Dynamics;
using PricePred.Application.Pricing;
using PricePred.Application.Recommendations;
using PricePred.Domain.Entities;

namespace PricePred.Web.Dashboard;

/// <summary>A product together with the price range its rules allow right now.</summary>
public sealed record ProductView(Product Product, FeasibleBounds Bounds);

/// <summary>A recommendation together with its parsed explanation (SHAP bars + constraint diagnostics).</summary>
public sealed record RecommendationView(PriceRecommendation Recommendation, ExplanationView Explanation);

public enum ActionKind
{
    Success,
    NotFound,

    /// <summary>The recommendation on screen is no longer the current one; the user must refresh.</summary>
    Stale,

    /// <summary>The price breaks the product's rules.</summary>
    Invalid,
}

/// <param name="DynamicsPushQueued">The applied price was queued for delivery to the ERP.</param>
public sealed record ActionResult(
    ActionKind Kind, string? Message = null, decimal? NewPrice = null, decimal? LowerBound = null, decimal? UpperBound = null,
    bool DynamicsPushQueued = false)
{
    public bool Succeeded => Kind == ActionKind.Success;
}

/// <param name="IsMock">The integration runs against the built-in imitation of an ERP, not a real system.</param>
/// <param name="SystemName">Product name of the connected system, as shown to the user.</param>
public sealed record SyncStatusView(bool IsMock, DynamicsSyncStatus Status, string SystemName = "ERP");

/// <summary>
/// Everything the manager dashboard needs, in one small surface (easy to fake in component tests). Each call runs in its own
/// DI scope: a Blazor circuit is long-lived and DbContext is not thread-safe, so sharing one across UI events would break.
/// </summary>
public interface IDashboardService
{
    Task<PagedResult<PendingRecommendationItem>> GetPendingAsync(PendingQuery query, CancellationToken ct = default);

    Task<IReadOnlyList<string>> GetCategoriesAsync(CancellationToken ct = default);

    Task<ProductView?> GetProductAsync(Guid productId, CancellationToken ct = default);

    /// <summary>The product's current (awaiting review) recommendation, or null.</summary>
    Task<RecommendationView?> GetCurrentRecommendationAsync(Guid productId, CancellationToken ct = default);

    /// <param name="recommendationId">The recommendation the user is looking at: a concurrency check, never what gets confirmed.</param>
    Task<ActionResult> ConfirmAsync(Guid productId, Guid recommendationId, CancellationToken ct = default);

    Task<ActionResult> OverrideAsync(Guid productId, decimal price, Guid recommendationId, CancellationToken ct = default);

    Task<IReadOnlyList<AuditLogItem>> GetAuditAsync(Guid productId, CancellationToken ct = default);

    Task<IReadOnlyList<PriceRecommendation>> GetRecommendationHistoryAsync(Guid productId, CancellationToken ct = default);

    /// <summary>When prices were last read from the ERP, and what is still on its way there.</summary>
    Task<SyncStatusView> GetSyncStatusAsync(CancellationToken ct = default);

    /// <summary>Who changed the product's pricing rules, newest first.</summary>
    Task<IReadOnlyList<ProductRuleChangeItem>> GetRuleChangesAsync(Guid productId, CancellationToken ct = default);

    /// <summary>The product's decided prices sent (or to be sent) to the ERP, newest first.</summary>
    Task<IReadOnlyList<PricePush>> GetPushesAsync(Guid productId, CancellationToken ct = default);

    /// <summary>Puts permanently failed pushes back in the queue; returns how many.</summary>
    Task<int> RetryFailedPushesAsync(CancellationToken ct = default);
}
