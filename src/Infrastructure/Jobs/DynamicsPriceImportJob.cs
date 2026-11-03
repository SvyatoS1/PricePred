using Hangfire;
using Microsoft.Extensions.Logging;
using PricePred.Application.Dynamics;
using PricePred.Domain.Entities;

namespace PricePred.Infrastructure.Jobs;

/// <summary>Reads current prices from Dynamics 365 on a schedule (Dynamics:ImportCron). Failures are recorded, never thrown.</summary>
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
                "Dynamics 365 price import: {Received}/{Requested} prices read, {Updated} changed, {Skipped} skipped (newer local price), {Missing} without a price",
                run.Received, run.Requested, run.Updated, run.Skipped, run.Missing);
        }
        else
        {
            logger.LogWarning(
                "Dynamics 365 price import failed; affected products keep their last known prices ({Updated} changed before the failure): {Error}",
                run.Updated, run.Error);
        }
    }
}
