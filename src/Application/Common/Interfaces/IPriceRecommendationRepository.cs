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
    /// to the product and appends the audit row. The status change is conditional (the recommendation must still be
    /// awaiting review), so a concurrent recalculation that superseded it makes this return false instead of acting on a stale row.
    /// </summary>
    Task<bool> TryDecideAsync(DecisionRecord decision, CancellationToken ct = default);
}

/// <param name="Source">Where the price came from (Model, GuardrailSystem, or Manager for a manual price); <paramref name="UserId"/> is who decided.</param>
/// <param name="Outcome">Confirmed (the recommended price) or ManuallyAdjusted (the manager's own price).</param>
public sealed record DecisionRecord(
    Guid ProductId, Guid RecommendationId, Guid UserId, decimal NewPrice, AuditSource Source, string? ModelVersion,
    DateTime DecidedAt, RecommendationStatus Outcome = RecommendationStatus.Confirmed);
