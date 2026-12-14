using Microsoft.EntityFrameworkCore;
using PricePred.Application.Common.Interfaces;
using PricePred.Domain.Entities;
using PricePred.Domain.Enums;

namespace PricePred.Infrastructure.Persistence.Repositories;

/// <summary>Pushes are created by <see cref="PriceRecommendationRepository.TryDecideAsync"/> only; the runtime role cannot delete them.</summary>
internal sealed class PricePushRepository(AppDbContext db) : IPricePushRepository
{
    public const int MaxTake = 200;

    public async Task<IReadOnlyList<PricePush>> GetDueAsync(DateTime now, int take, CancellationToken ct = default) =>
        await db.PricePushes.AsNoTracking()
            .Where(p => p.Status == PricePushStatus.Pending && p.NextAttemptAt <= now)
            .Where(p => p.ClaimedUntil == null || p.ClaimedUntil <= now)
            .OrderBy(p => p.NextAttemptAt).ThenBy(p => p.CreatedAt)
            .Take(Math.Max(1, take))
            .ToListAsync(ct);

    public async Task<PricePush?> TryClaimAsync(Guid pushId, DateTime now, DateTime claimedUntil, CancellationToken ct = default)
    {
        if (claimedUntil <= now) throw new ArgumentException("A claim must end in the future.", nameof(claimedUntil));

        // One conditional statement: two runs racing for the same push cannot both win, and a push superseded (or claimed by
        // another run) since it was listed is left alone. An expired claim (a run that died mid-send) can be taken over.
        var claimed = await db.PricePushes
            .Where(p => p.Id == pushId && p.Status == PricePushStatus.Pending && p.NextAttemptAt <= now)
            .Where(p => p.ClaimedUntil == null || p.ClaimedUntil <= now)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.ClaimedUntil, (DateTime?)claimedUntil), ct);
        return claimed == 1 ? await db.PricePushes.AsNoTracking().FirstAsync(p => p.Id == pushId, ct) : null;
    }

    public async Task<bool> RecordAttemptAsync(PushAttemptResult result, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (result.NewStatus == PricePushStatus.Superseded)
            throw new ArgumentException("Only a newer decision supersedes a push; an attempt ends Succeeded, Failed or Pending.", nameof(result));
        if (result.NewStatus == PricePushStatus.Pending && result.NextAttemptAt is null)
            throw new ArgumentException("A push that stays Pending needs the time of its next attempt.", nameof(result));

        var completedAt = result.NewStatus == PricePushStatus.Pending ? (DateTime?)null : result.AttemptedAt;
        var nextAttemptAt = result.NextAttemptAt ?? result.AttemptedAt;

        // Conditional on Pending: a decision that superseded this push while it was being sent wins.
        var updated = await db.PricePushes
            .Where(p => p.Id == result.PushId && p.Status == PricePushStatus.Pending)
            .ExecuteUpdateAsync(s => s
                .SetProperty(p => p.Status, result.NewStatus)
                .SetProperty(p => p.Attempts, p => p.Attempts + 1)
                .SetProperty(p => p.LastAttemptAt, (DateTime?)result.AttemptedAt)
                .SetProperty(p => p.NextAttemptAt, nextAttemptAt)
                .SetProperty(p => p.CompletedAt, completedAt)
                .SetProperty(p => p.ClaimedUntil, (DateTime?)null)
                .SetProperty(p => p.LastError, result.Error), ct);
        return updated == 1;
    }

    public async Task<IReadOnlyList<PricePush>> GetForProductAsync(Guid productId, int take = 50, CancellationToken ct = default) =>
        await db.PricePushes.AsNoTracking()
            .Where(p => p.ProductId == productId)
            .OrderByDescending(p => p.CreatedAt)
            .Take(Math.Clamp(take, 1, MaxTake))
            .ToListAsync(ct);

    public async Task<PricePushSummary> GetSummaryAsync(CancellationToken ct = default)
    {
        var unsettled = db.PricePushes.AsNoTracking()
            .Where(p => p.Status == PricePushStatus.Pending || p.Status == PricePushStatus.Failed);

        var byStatus = await unsettled
            .GroupBy(p => p.Status)
            .Select(g => new { Status = g.Key, Count = g.Count(), Oldest = g.Min(p => p.CreatedAt) })
            .ToListAsync(ct);
        if (byStatus.Count == 0) return PricePushSummary.Empty;

        var latestError = await unsettled
            .Where(p => p.LastError != null)
            .OrderByDescending(p => p.LastAttemptAt)
            .Select(p => p.LastError)
            .FirstOrDefaultAsync(ct);

        return new PricePushSummary(
            byStatus.Where(s => s.Status == PricePushStatus.Pending).Sum(s => s.Count),
            byStatus.Where(s => s.Status == PricePushStatus.Failed).Sum(s => s.Count),
            byStatus.Min(s => s.Oldest),
            latestError);
    }

    public Task<int> RetryFailedAsync(DateTime now, CancellationToken ct = default) =>
        // Attempts and LastError are kept: they are the history of what went wrong before.
        db.PricePushes
            .Where(p => p.Status == PricePushStatus.Failed)
            .ExecuteUpdateAsync(s => s
                .SetProperty(p => p.Status, PricePushStatus.Pending)
                .SetProperty(p => p.NextAttemptAt, now)
                .SetProperty(p => p.CompletedAt, (DateTime?)null), ct);
}
