using PricePred.Application.Common.Interfaces;
using PricePred.Application.Common.Models;

namespace PricePred.Application.Competitors;

/// <param name="Source">Which source supplied the prices.</param>
/// <param name="Received">Observations the source returned.</param>
/// <param name="Saved">Observations stored.</param>
/// <param name="Rejected">Observations dropped as implausible: unknown product, bad name, or too far from our price.</param>
public sealed record CompetitorCollectionResult(string Source, int Products, int Received, int Saved, int Rejected);

/// <summary>
/// Collects competitor prices for the active catalog and stores them in CompetitorPrices, where the next recalculation reads them
/// (ProductSignalsProvider: the mean of each competitor's latest price). A source's mistakes must not reach the model, so each
/// observation is checked first: a price far from ours is much more likely a wrong product match than a real competitor.
/// </summary>
public sealed class CollectCompetitorPricesUseCase(
    IProductRepository products, ICompetitorPriceRepository prices, ICompetitorPriceSource source, TimeProvider time)
{
    /// <summary>The same window ProductSignalsProvider looks back over.</summary>
    public const int LookbackDays = 180;

    /// <summary>Observations further than this from our current price (as a fraction of it) are dropped.</summary>
    public const decimal MaxDeviation = 0.5m;

    /// <summary>The CompetitorName column's length.</summary>
    public const int MaxNameLength = 200;

    public async Task<CompetitorCollectionResult> ExecuteAsync(CancellationToken ct = default)
    {
        var active = await products.GetActiveProductsAsync(ct);
        if (active.Count == 0) return new CompetitorCollectionResult(source.Name, 0, 0, 0, 0);

        var since = time.GetUtcNow().UtcDateTime.AddDays(-LookbackDays);
        var latest = await prices.GetLatestAsync(active.Select(p => p.Id).ToArray(), since, ct);
        var fetched = await source.FetchAsync(active, latest, ct);

        var byId = active.ToDictionary(p => p.Id);
        var valid = fetched
            .Where(o => byId.TryGetValue(o.ProductId, out var product) && IsPlausible(o, product.CurrentPrice))
            .Select(o => o with { Price = Math.Round(o.Price, 2, MidpointRounding.AwayFromZero), CompetitorName = o.CompetitorName.Trim() })
            .GroupBy(o => (o.ProductId, o.CompetitorName))     // one price per competitor and product per run
            .Select(g => g.Last())
            .ToList();

        if (valid.Count > 0) await prices.AddRangeAsync(valid, ct);
        return new CompetitorCollectionResult(source.Name, active.Count, fetched.Count, valid.Count, fetched.Count - valid.Count);
    }

    private static bool IsPlausible(CompetitorObservation o, decimal ourPrice) =>
        o.Price > 0m
        && !string.IsNullOrWhiteSpace(o.CompetitorName) && o.CompetitorName.Trim().Length <= MaxNameLength
        && ourPrice > 0m && Math.Abs(o.Price - ourPrice) / ourPrice <= MaxDeviation
        && o.ObservedAt.Kind == DateTimeKind.Utc;
}
