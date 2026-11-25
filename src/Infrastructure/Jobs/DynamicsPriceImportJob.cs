using Hangfire;
using Microsoft.Extensions.Logging;
using PricePred.Application.Dynamics;
using PricePred.Domain.Entities;

namespace PricePred.Infrastructure.Jobs;

/// <summary>Reads current prices from the ERP on a schedule (Erp:ImportCron). Failures are recorded, never thrown.</summary>
[DisableConcurrentExecution(timeoutInSeconds: 30 * 60)]
[AutomaticRetry(Attempts = 0)]   // the next scheduled run is the retry
public sealed class DynamicsPriceImportJob(ImportDynamicsPricesUseCase useCase, ILogger<DynamicsPriceImportJob> logger)
{
    public const string RecurringJobId = "dynamics-price-import";

    public async Task RunAsync(CancellationToken ct = default) => Log(logger, await useCase.ExecuteAsync(ct));

    internal static void Log(ILogger logger, DynamicsSyncRun run)
    {
        if (run.Succeeded)
        {
            logger.LogInformation(
                "ERP price import: {Received}/{Requested} prices read, {Updated} changed, {Adjusted} corrected by the guardrails, {Skipped} skipped (newer local price), {Missing} without a price",
                run.Received, run.Requested, run.Updated, run.Adjusted, run.Skipped, run.Missing);
        }
        else
        {
            logger.LogWarning(
                "ERP price import failed; affected products keep their last known prices ({Updated} changed, {Adjusted} corrected before the failure): {Error}",
                run.Updated, run.Adjusted, run.Error);
        }

        if (run.Adjusted > 0)
        {
            logger.LogWarning(
                "ERP price import: {Adjusted} ERP prices broke the products' pricing rules; the guardrails' corrections were applied and queued for delivery back to the ERP: {Details}",
                run.Adjusted, run.AdjustmentDetails);
        }
    }
}
