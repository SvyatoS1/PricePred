using PricePred.Application.Common.Exceptions;
using PricePred.Application.Common.Interfaces;
using PricePred.Domain.Enums;

namespace PricePred.Application.Dynamics;

/// <param name="Superseded">Not sent, or sent while a newer decision replaced it, so the outcome was not recorded.</param>
/// <param name="StoppedEarly">
/// Dynamics 365 failed several times in a row, or the run reached its time limit; the remaining due pushes wait for the next run.
/// </param>
public sealed record PushRunResult(
    int Attempted, int Delivered, int Retrying, int Failed, int Superseded, bool StoppedEarly, IReadOnlyList<PushFailure> Failures);

public sealed record PushFailure(Guid PushId, Guid ProductId, string ExternalProductId, bool WillRetry, string Error);

/// <summary>
/// Delivers queued prices to Dynamics 365. Never throws because of Dynamics: a temporary failure leaves the push Pending
/// with an exponential backoff, a permanent one parks it as Failed, and the confirmed price stays applied here either way.
/// <para>
/// Safe when runs overlap (the scheduler's lock is a best effort: a long run can lose it): each push is claimed right before
/// it is sent (<see cref="IPricePushRepository.TryClaimAsync"/>), so it is sent by one run only, a push superseded since the
/// run listed it is skipped, and a newer price for the product is held back until the claimed older one has been sent.
/// </para>
/// </summary>
public sealed class PushPendingPricesUseCase(
    IPricePushRepository pushes, IDynamicsClient dynamics, TimeProvider time, DynamicsSyncOptions options)
{
    internal const int MaxErrorLength = 1000;

    public async Task<PushRunResult> ExecuteAsync(CancellationToken ct = default)
    {
        var started = Now();
        var due = await pushes.GetDueAsync(started, options.PushBatchSize, ct);
        int attempted = 0, delivered = 0, retrying = 0, failed = 0, superseded = 0, failuresInARow = 0;
        var stoppedEarly = false;
        var failures = new List<PushFailure>();

        foreach (var listed in due)
        {
            if (failuresInARow >= options.MaxConsecutiveFailures || Now() - started >= options.MaxRunDuration)
            {
                stoppedEarly = true;   // Dynamics is evidently down, or this run has gone on long enough: the rest waits
                break;
            }

            // Claim, then send exactly what was claimed: the listing may be stale by now.
            var now = Now();
            var push = await pushes.TryClaimAsync(listed.Id, now, now + options.PushClaimDuration, ct);
            if (push is null)
            {
                superseded++;   // superseded since it was listed, or another run is sending it
                continue;
            }

            attempted++;
            PushAttemptResult outcome;
            try
            {
                await dynamics.PushRecommendedPriceAsync(push.ExternalProductId, push.Price);
                outcome = new PushAttemptResult(push.Id, PricePushStatus.Succeeded, Now(), null, null);
                failuresInARow = 0;
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
            {
                var at = Now();
                var transient = IsTransient(ex);
                var error = Describe(ex);
                outcome = transient
                    ? new PushAttemptResult(push.Id, PricePushStatus.Pending, at, at + RetryDelay(push.Attempts + 1), error)
                    : new PushAttemptResult(push.Id, PricePushStatus.Failed, at, null, error);
                failuresInARow = transient ? failuresInARow + 1 : 0;
                failures.Add(new PushFailure(push.Id, push.ProductId, push.ExternalProductId, transient, error));
            }

            // Not cancellable: once Dynamics has answered, the outcome must be kept even if the host is shutting down,
            // otherwise a delivered price would be sent again after the restart.
            if (!await pushes.RecordAttemptAsync(outcome, CancellationToken.None))
            {
                superseded++;   // a newer decision replaced it while it was being sent; that newer push follows after the claim
                continue;
            }

            switch (outcome.NewStatus)
            {
                case PricePushStatus.Succeeded: delivered++; break;
                case PricePushStatus.Pending: retrying++; break;
                default: failed++; break;
            }
        }

        return new PushRunResult(attempted, delivered, retrying, failed, superseded, stoppedEarly, failures);
    }

    /// <summary>1, 2, 4, 8 ... minutes after the n-th failed attempt, capped at <see cref="DynamicsSyncOptions.MaxRetryDelay"/>.</summary>
    internal TimeSpan RetryDelay(int failedAttempts)
    {
        var minutes = Math.Pow(2, Math.Clamp(failedAttempts, 1, 30) - 1);
        return TimeSpan.FromMinutes(Math.Min(minutes, options.MaxRetryDelay.TotalMinutes));
    }

    /// <summary>
    /// Only errors Dynamics itself reports as final are permanent (and invalid input, which no retry fixes). Anything else,
    /// network errors and timeouts included, is worth another try.
    /// </summary>
    internal static bool IsTransient(Exception ex) => ex switch
    {
        DynamicsSyncException sync => sync.IsTransient,
        ArgumentException => false,
        _ => true,
    };

    internal static string Describe(Exception ex)
    {
        var text = ex is DynamicsSyncException ? ex.Message : $"{ex.GetType().Name}: {ex.Message}";
        return text.Length <= MaxErrorLength ? text : text[..MaxErrorLength];
    }

    private DateTime Now() => time.GetUtcNow().UtcDateTime;
}
