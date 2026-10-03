using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using PricePred.Application.Common.Interfaces;
using PricePred.Domain.Entities;
using PricePred.Domain.Enums;

namespace PricePred.Infrastructure.Persistence.Repositories;

internal sealed class PriceRecommendationRepository(AppDbContext db) : IPriceRecommendationRepository
{
    /// <summary>Serializes supersede-and-insert so overlapping runs queue up instead of racing (see also UX_PriceRecommendations_AwaitingReview).</summary>
    private const long SaveLockKey = 7_240_001;

    /// <summary>Must mirror <see cref="RecommendationStatusExtensions.IsAwaitingReview"/> (EF cannot translate the extension).</summary>
    private static readonly Expression<Func<PriceRecommendation, bool>> AwaitingReview =
        r => r.Status == RecommendationStatus.PendingReview || r.Status == RecommendationStatus.SystemAdjusted;

    public Task SaveAsync(PriceRecommendation recommendation) =>
        SaveRangeAsync(new[] { recommendation });

    public async Task SaveRangeAsync(IReadOnlyCollection<PriceRecommendation> recommendations, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(recommendations);
        if (recommendations.Count == 0) return;

        var productIds = recommendations.Select(r => r.ProductId).Distinct().ToArray();
        var now = DateTime.UtcNow;

        // Supersede + insert atomically: a failure must not leave a product without a current recommendation.
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        try
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({SaveLockKey})", ct);

            // History is preserved: the old recommendation is marked Superseded, never deleted.
            await db.PriceRecommendations
                .Where(AwaitingReview)
                .Where(r => productIds.Contains(r.ProductId))
                .ExecuteUpdateAsync(s => s
                    .SetProperty(r => r.Status, RecommendationStatus.Superseded)
                    .SetProperty(r => r.DecidedAt, now), ct);

            db.PriceRecommendations.AddRange(recommendations);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        finally
        {
            // Detach only what this call added (also on failure) so the scoped context stays reusable
            // without touching entities other repositories may be tracking.
            foreach (var recommendation in recommendations) db.Entry(recommendation).State = EntityState.Detached;
        }
    }

    public Task<PriceRecommendation?> GetPendingForProductAsync(Guid productId) =>
        db.PriceRecommendations.AsNoTracking()
            .Where(r => r.ProductId == productId)
            .Where(AwaitingReview)
            .OrderByDescending(r => r.CreatedAt)
            .FirstOrDefaultAsync();

    public const int MaxHistoryTake = 500;

    public async Task<IReadOnlyList<PriceRecommendation>> GetHistoryForProductAsync(Guid productId, int take = 100, CancellationToken ct = default) =>
        await db.PriceRecommendations.AsNoTracking()
            .Where(r => r.ProductId == productId)
            .OrderByDescending(r => r.CreatedAt)
            .Take(Math.Clamp(take, 1, MaxHistoryTake))
            .ToListAsync(ct);

    public async Task<IReadOnlyDictionary<Guid, PriceRecommendation>> GetLatestForProductsAsync(
        IReadOnlyCollection<Guid> productIds, CancellationToken ct = default)
    {
        var ids = productIds.ToArray();
        var latest = await db.PriceRecommendations.AsNoTracking()
            .Where(r => ids.Contains(r.ProductId) && r.Status != RecommendationStatus.Superseded)
            .GroupBy(r => r.ProductId)
            .Select(g => g.OrderByDescending(r => r.CreatedAt).First())
            .ToListAsync(ct);
        return latest.ToDictionary(r => r.ProductId);
    }

    public async Task<bool> TryDecideAsync(DecisionRecord c, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(c);
        if (c.Outcome is not (RecommendationStatus.Confirmed or RecommendationStatus.ManuallyAdjusted))
            throw new ArgumentException("A decision must end in Confirmed or ManuallyAdjusted.", nameof(c));

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        // Conditional update = optimistic concurrency: it only succeeds while the row is still awaiting review.
        var updated = await db.PriceRecommendations
            .Where(r => r.Id == c.RecommendationId && r.ProductId == c.ProductId)
            .Where(AwaitingReview)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Status, c.Outcome)
                .SetProperty(r => r.DecidedPrice, (decimal?)c.NewPrice)
                .SetProperty(r => r.DecidedAt, c.DecidedAt)
                .SetProperty(r => r.DecidedByUserId, c.UserId), ct);
        if (updated == 0) return false; // superseded or already decided: nothing changed, the transaction is disposed

        var product = await db.Products.FirstAsync(p => p.Id == c.ProductId, ct);
        try
        {
            // The audit log records PRICE CHANGES. Deciding to keep the current price is still recorded on the
            // recommendation (status, decider, DecidedPrice), but it is not a price change and would only be noise here.
            if (product.CurrentPrice != c.NewPrice)
            {
                db.AuditLog.Add(new AuditLogEntry
                {
                    ProductId = product.Id, OldPrice = product.CurrentPrice, NewPrice = c.NewPrice,
                    Source = c.Source, ModelVersion = c.ModelVersion, Timestamp = c.DecidedAt, UserId = c.UserId,
                });
            }
            product.CurrentPrice = c.NewPrice;
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return true;
        }
        finally
        {
            db.ChangeTracker.Clear(); // this method owns every entity it touched (product + audit row)
        }
    }
}
