using Hangfire;
using Microsoft.Extensions.Logging;
using PricePred.Application.Dynamics;

namespace PricePred.Infrastructure.Jobs;

/// <summary>
/// Delivers queued prices to Dynamics 365. Runs every minute and right after each decision (<see cref="HangfirePricePushTrigger"/>).
/// One run at a time, across all app instances: that is what keeps pushes for a product in decision order.
/// </summary>
[DisableConcurrentExecution(timeoutInSeconds: 10 * 60)]
[AutomaticRetry(Attempts = 0)]   // the next scheduled run is the retry; each push has its own backoff
public sealed class DynamicsPushJob(PushPendingPricesUseCase useCase, ILogger<DynamicsPushJob> logger)
{
    public const string RecurringJobId = "dynamics-price-push";

    public async Task RunAsync(CancellationToken ct = default)
    {
        var result = await useCase.ExecuteAsync(ct);
        if (result.Attempted == 0) return;   // the common case: nothing queued, nothing worth a log line

        logger.LogInformation(
            "Dynamics 365 price push: {Delivered} delivered, {Retrying} to retry, {Failed} failed permanently, {Superseded} superseded{Stopped}",
            result.Delivered, result.Retrying, result.Failed, result.Superseded,
            result.StoppedEarly ? "; stopped early because Dynamics 365 kept failing" : string.Empty);
        foreach (var failure in result.Failures.Take(20))
        {
            logger.LogWarning("Price push {PushId} for product {ProductId} (Dynamics id {ExternalId}) failed, {Next}: {Error}",
                failure.PushId, failure.ProductId, failure.ExternalProductId, failure.WillRetry ? "will retry" : "needs attention", failure.Error);
        }
    }
}
