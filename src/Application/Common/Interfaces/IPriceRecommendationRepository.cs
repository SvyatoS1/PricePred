using PricePred.Domain.Entities;
using PricePred.Domain.Enums;

namespace PricePred.Application.Common.Interfaces;

public interface IPriceRecommendationRepository
{
    Task SaveAsync(PriceRecommendation recommendation);

    /// <summary>
    /// Persists a batch. For each product, any recommendation still awaiting review is marked
    /// <see cref="RecommendationStatus.Superseded"/> (and kept) before the new one is inserted, in one transaction.
    /// Nothing is ever deleted: the full history stays queryable.
    /// </summary>
    Task SaveRangeAsync(IReadOnlyCollection<PriceRecommendation> recommendations, CancellationToken ct = default);

    /// <summary>The product's current recommendation: PendingReview or SystemAdjusted, never Superseded or decided.</summary>
    Task<PriceRecommendation?> GetPendingForProductAsync(Guid productId);

    /// <summary>
    /// The product's recommendations, newest first, including Superseded and decided ones. Bounded: the nightly job adds
    /// one row per product per day, so an unbounded read would grow forever. <paramref name="take"/> is clamped to 1..500.
    /// </summary>
    Task<IReadOnlyList<PriceRecommendation>> GetHistoryForProductAsync(Guid productId, int take = 100, CancellationToken ct = default);

    /// <summary>Most recent non-superseded recommendation per product: the "last known good" fallback.</summary>
    Task<IReadOnlyDictionary<Guid, PriceRecommendation>> GetLatestForProductsAsync(
        IReadOnlyCollection<Guid> productIds, CancellationToken ct = default);

    /// <summary>
    /// Atomically records a manager's decision: marks the recommendation Confirmed or ManuallyAdjusted, applies the price
    /// to the product, appends the audit row and, when asked, queues the price for Dynamics 365 (superseding any older
    /// undelivered push for the product). Nothing is written unless everything is: the recommendation must still be
    /// awaiting review (a concurrent recalculation may have superseded it) and the product must still have the price the
    /// guardrails were checked against (a Dynamics 365 price import may have changed it).
    /// </summary>
    Task<DecisionResult> TryDecideAsync(DecisionRecord decision, CancellationToken ct = default);
}

public enum DecisionResult
{
    Applied,

    /// <summary>The recommendation was superseded or decided meanwhile; nothing changed.</summary>
    NotAwaitingReview,

    /// <summary>The product's price is no longer <see cref="DecisionRecord.ExpectedCurrentPrice"/>; nothing changed.</summary>
    PriceChanged,

    /// <summary>An administrator changed the product's rules after the guardrail check (<see cref="DecisionRecord.ExpectedRulesVersion"/>); nothing changed.</summary>
    RulesChanged,
}

/// <param name="Source">Where the price came from (Model, GuardrailSystem, or Manager for a manual price); <paramref name="UserId"/> is who decided.</param>
/// <param name="Outcome">Confirmed (the recommended price) or ManuallyAdjusted (the manager's own price).</param>
/// <param name="ExpectedCurrentPrice">
/// The product price the guardrails were validated against. When set, the decision is applied only if the product still has
/// exactly this price, so a price changed in between can never let a decision slip past the guardrails.
/// </param>
/// <param name="PushToExternalId">When set, the new price is queued for delivery to this Dynamics 365 product.</param>
/// <param name="ExpectedRulesVersion">The version of the rules the guardrails were validated against; same guarantee as for the price.</param>
public sealed record DecisionRecord(
    Guid ProductId, Guid RecommendationId, Guid UserId, decimal NewPrice, AuditSource Source, string? ModelVersion,
    DateTime DecidedAt, RecommendationStatus Outcome = RecommendationStatus.Confirmed,
    decimal? ExpectedCurrentPrice = null, string? PushToExternalId = null, int? ExpectedRulesVersion = null);
