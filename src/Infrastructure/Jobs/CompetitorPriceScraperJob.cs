using Hangfire;
using Microsoft.Extensions.Logging;
using PricePred.Application.Competitors;

namespace PricePred.Infrastructure.Jobs;

/// <summary>Collects competitor prices on a schedule (CompetitorPrices:Cron, every 12 hours by default).</summary>
[DisableConcurrentExecution(timeoutInSeconds: 60 * 60)]
[AutomaticRetry(Attempts = 0)]   // the next scheduled run is the retry; a shop that refused should not be asked again at once
public sealed class CompetitorPriceScraperJob(CollectCompetitorPricesUseCase useCase, ILogger<CompetitorPriceScraperJob> logger)
{
    public const string RecurringJobId = "competitor-price-scraper";

    public async Task RunAsync(CancellationToken ct = default)
    {
        var r = await useCase.ExecuteAsync(ct);
        logger.LogInformation(
            "Competitor prices ({Source}): {Saved} saved for {Products} active products; {Rejected} of {Received} rejected as implausible",
            r.Source, r.Saved, r.Products, r.Rejected, r.Received);
    }
}
