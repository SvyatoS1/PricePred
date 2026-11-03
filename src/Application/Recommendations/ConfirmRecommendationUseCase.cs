using PricePred.Application.Common.Interfaces;
using PricePred.Domain.Entities;
using PricePred.Domain.Enums;

namespace PricePred.Application.Recommendations;

/// <param name="RecommendationId">
/// Optimistic-concurrency check only: "the recommendation I believe is on screen". It never selects what is confirmed.
/// </param>
public sealed record ConfirmRecommendationCommand(Guid ProductId, Guid? RecommendationId, Guid UserId);

public enum ConfirmOutcome
{
    Confirmed,
    NotFound,
    Conflict,
}

/// <param name="DynamicsPushQueued">The new price was queued for delivery to Dynamics 365 (linked product, price changed).</param>
public sealed record ConfirmRecommendationResult(
    ConfirmOutcome Outcome, string? Reason = null, Guid? RecommendationId = null, decimal? NewPrice = null, DateTime? DecidedAt = null,
    bool DynamicsPushQueued = false)
{
    public static ConfirmRecommendationResult NotFound(string reason) => new(ConfirmOutcome.NotFound, reason);
    public static ConfirmRecommendationResult Conflict(string reason) => new(ConfirmOutcome.Conflict, reason);
}

/// <summary>
/// Confirms a product's CURRENT recommendation. Invariant: the server confirms whatever is currently awaiting review
/// for the product, never an old recommendation just because the client holds its id.
/// </summary>
public sealed class ConfirmRecommendationUseCase(
    IProductRepository products, IPriceRecommendationRepository recommendations, IPriceGuardrailService guardrails, TimeProvider time,
    IPricePushTrigger pushTrigger)
{
    public const string SupersededReason = "Recommendation was superseded by a newer run. Refresh and retry.";
    public const string GuardrailsReason = "The recommended price no longer satisfies the product's pricing rules (product data changed). Recalculate and retry.";
    public const string PriceChangedReason = "The product's price changed after this recommendation was calculated, and the recommended price no longer fits the rules around the new price. Wait for the next recalculation.";
    public const string NoRecommendationReason = "No pending recommendation exists for this product.";
    public const string RulesConflictReason = "The product's pricing rules contradict each other (margin, max change, price range); fix the product settings.";
    public const string ConcurrentRulesChangeReason = "An administrator changed the product's pricing rules while the decision was being saved. Nothing was changed; refresh and decide again.";
    public const string ConcurrentPriceChangeReason = "The product's price changed while the decision was being saved (for example by a Dynamics 365 price import). Nothing was changed; refresh and decide again.";

    public async Task<ConfirmRecommendationResult> ExecuteAsync(ConfirmRecommendationCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        var product = await products.GetByIdAsync(command.ProductId, ct);
        var current = product is null || !product.IsActive ? null : await recommendations.GetPendingForProductAsync(command.ProductId);
        if (product is null || current is null)
            return ConfirmRecommendationResult.NotFound(NoRecommendationReason);

        if (command.RecommendationId is { } shown && shown != current.Id)
            return ConfirmRecommendationResult.Conflict(SupersededReason);

        // Guardrails run on every price, whatever its origin: the product may have changed since the recommendation was made.
        var validated = guardrails.Validate(product, current.RecommendedPrice, product.CurrentPrice);
        if (validated.HasConflict) return ConfirmRecommendationResult.Conflict(RulesConflictReason);   // not "data changed": the rules themselves are inconsistent
        if (validated.IsAdjusted)
        {
            // BasePrice is the price the recommendation was calculated from. It does not block a decision by itself (the rules
            // are always validated against the FRESH current price), but when it explains why the rules now fail, say so.
            return ConfirmRecommendationResult.Conflict(PriceMoved(current, product.CurrentPrice) ? PriceChangedReason : GuardrailsReason);
        }

        var decidedAt = time.GetUtcNow().UtcDateTime;
        var source = current.Status == RecommendationStatus.SystemAdjusted ? AuditSource.GuardrailSystem : AuditSource.Model;
        var pushTo = PushTarget(product, validated.Price);
        // validated.Price is the recommended price rounded to the cent: exactly what is persisted and audited.
        var result = await recommendations.TryDecideAsync(new DecisionRecord(
            product.Id, current.Id, command.UserId, validated.Price, source, current.ModelVersion, decidedAt,
            ExpectedCurrentPrice: product.CurrentPrice, PushToExternalId: pushTo, ExpectedRulesVersion: product.RulesVersion), ct);

        switch (result)
        {
            case DecisionResult.Applied:
                if (pushTo is not null) pushTrigger.RequestDelivery();
                return new ConfirmRecommendationResult(ConfirmOutcome.Confirmed, null, current.Id, validated.Price, decidedAt, pushTo is not null);
            case DecisionResult.PriceChanged:
                return ConfirmRecommendationResult.Conflict(ConcurrentPriceChangeReason);
            case DecisionResult.RulesChanged:
                return ConfirmRecommendationResult.Conflict(ConcurrentRulesChangeReason);
            default:
                // a recalculation (or another manager) got there first between our read and the conditional update
                return ConfirmRecommendationResult.Conflict(SupersededReason);
        }
    }

    /// <summary>True when the product's price is no longer the one the recommendation was calculated from.</summary>
    internal static bool PriceMoved(PriceRecommendation recommendation, decimal currentPrice) =>
        recommendation.BasePrice is { } basePrice && basePrice != currentPrice;

    /// <summary>
    /// The Dynamics 365 product to send the decided price to: only linked products, and only when the price actually changes
    /// (keeping the current price leaves Dynamics as it is).
    /// </summary>
    internal static string? PushTarget(Product product, decimal decidedPrice) =>
        !string.IsNullOrWhiteSpace(product.ExternalId) && decidedPrice != product.CurrentPrice ? product.ExternalId : null;
}
