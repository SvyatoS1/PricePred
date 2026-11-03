using Hangfire;
using Microsoft.Extensions.Logging;
using PricePred.Application.Common.Interfaces;
using PricePred.Application.Dynamics;
using PricePred.Application.Pricing;

namespace PricePred.Infrastructure.Jobs;

/// <summary>
/// Hangfire entry point for the nightly recalculation (registered as <see cref="RecurringJobId"/> at startup).
/// Thin by design: the logic lives in <see cref="RecalculateAllPricesUseCase"/>; this class first refreshes prices from
/// Dynamics 365, then adds logging, the "everything failed" alarm, and the dashboard notification.
/// </summary>
[DisableConcurrentExecution(timeoutInSeconds: 60 * 60)]
[AutomaticRetry(Attempts = 1)]
public sealed class PriceRecalculationJob(
    RecalculateAllPricesUseCase useCase, ImportDynamicsPricesUseCase priceImport, IRecalculationNotifier notifier,
    ILogger<PriceRecalculationJob> logger)
{
    public const string RecurringJobId = "daily-price-recalculation";

    public async Task RunAsync(CancellationToken ct = default)
    {
        await ImportPricesAsync(ct);
        var result = await useCase.ExecuteAsync(ct);

        logger.LogInformation(
            "Price recalculation finished in {Duration}: {Generated}/{Total} generated, {FellBack} kept last known good, {Failed} failed",
            result.Duration, result.Generated, result.Total, result.FellBack, result.Failed);
        foreach (var failure in result.Failures.Take(20))
            logger.LogWarning("Product {ProductId} failed ({Fallback}): {Error}", failure.ProductId,
                failure.FellBackToLastKnownGood ? "kept last known good" : "no previous recommendation", failure.Error);

        if (result.IsTotalFailure)
        {
            // Surface systemic faults (e.g. model file missing) as a failed job instead of a silent "success".
            throw new InvalidOperationException(
                $"Price recalculation produced nothing for {result.Total} products. First error: {result.Failures.FirstOrDefault()?.Error}");
        }

        try
        {
            await notifier.NotifyCompletedAsync(result.Generated, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Recommendations are already saved; a failed push must not fail (and retry) the whole job.
            logger.LogWarning(ex, "Could not notify dashboards about the completed recalculation");
        }
    }

    /// <summary>
    /// Recommendations should start from today's prices. If Dynamics 365 cannot be read, the recalculation still runs on the
    /// last known prices: a stale price is a weaker input, a skipped night is no recommendations at all.
    /// </summary>
    private async Task ImportPricesAsync(CancellationToken ct)
    {
        try
        {
            DynamicsPriceImportJob.Log(logger, await priceImport.ExecuteAsync(ct));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Dynamics 365 price import before the recalculation failed; recalculating with the last known prices");
        }
    }
}
