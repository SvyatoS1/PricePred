using PricePred.Domain.Entities;
using PricePred.Domain.Enums;

namespace PricePred.Application.Common.Interfaces;

/// <summary>
/// The outbox of decided prices on their way to Dynamics 365. Pushes are created together with the decision
/// (<see cref="IPriceRecommendationRepository.TryDecideAsync"/>), never here, and are never deleted.
/// </summary>
public interface IPricePushRepository
{
    /// <summary>Pending pushes whose next attempt is due (NextAttemptAt &lt;= now) and that no run is sending, oldest first.</summary>
    Task<IReadOnlyList<PricePush>> GetDueAsync(DateTime now, int take, CancellationToken ct = default);

    /// <summary>
    /// Takes the push for sending until <paramref name="claimedUntil"/>, atomically, and only if it is still Pending, due and
    /// not taken by another run. Returns the push as it is now (send exactly this), or null when it may not be sent. Runs that
    /// overlap therefore never send the same push twice, and a push superseded after a run listed it is not sent at all.
    /// </summary>
    Task<PricePush?> TryClaimAsync(Guid pushId, DateTime now, DateTime claimedUntil, CancellationToken ct = default);

    /// <summary>
    /// Records the outcome of one delivery attempt and releases the claim. Conditional: only a push that is still Pending
    /// changes, because a newer decision may have superseded it while it was being sent. Returns false when it was no longer Pending.
    /// </summary>
    Task<bool> RecordAttemptAsync(PushAttemptResult result, CancellationToken ct = default);

    /// <summary>The product's pushes, newest first. <paramref name="take"/> is clamped to 1..200.</summary>
    Task<IReadOnlyList<PricePush>> GetForProductAsync(Guid productId, int take = 50, CancellationToken ct = default);

    Task<PricePushSummary> GetSummaryAsync(CancellationToken ct = default);

    /// <summary>Puts every Failed push back in the queue (Pending, due now, attempt counter kept). Returns how many.</summary>
    Task<int> RetryFailedAsync(DateTime now, CancellationToken ct = default);
}

/// <param name="NewStatus">Succeeded, Failed (permanent error) or Pending (temporary error: retried at <paramref name="NextAttemptAt"/>).</param>
public sealed record PushAttemptResult(Guid PushId, PricePushStatus NewStatus, DateTime AttemptedAt, DateTime? NextAttemptAt, string? Error);

/// <param name="OldestUnsettledSince">Creation time of the oldest push not yet delivered (Pending or Failed).</param>
/// <param name="LatestError">The most recent delivery error among undelivered pushes.</param>
public sealed record PricePushSummary(int Pending, int Failed, DateTime? OldestUnsettledSince, string? LatestError)
{
    public static readonly PricePushSummary Empty = new(0, 0, null, null);
}
