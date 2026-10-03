using Microsoft.EntityFrameworkCore;
using PricePred.Application.Common.Interfaces;
using PricePred.Application.Common.Models;
using PricePred.Application.Pricing;
using PricePred.Domain.Entities;

namespace PricePred.Infrastructure.Persistence;

/// <summary>
/// Computes the market/stock inputs for the whole catalog with two set-based queries (no per-product round-trips):
///  - competitor price: mean of each competitor's most recent observation inside the lookback window;
///  - stock level: <see cref="StockProxy"/> over the trailing three full calendar months of sales,
///    exactly the window the model was trained with (previous 3 months, current month excluded).
/// </summary>
internal sealed class ProductSignalsProvider(AppDbContext db) : IProductSignalsProvider
{
    public const int CompetitorLookbackDays = 180;
    private const int TrailingMonths = 3;

    public async Task<IReadOnlyDictionary<Guid, ProductSignals>> GetSignalsAsync(
        IReadOnlyCollection<Product> products, DateOnly asOf, CancellationToken ct = default)
    {
        var ids = products.Select(p => p.Id).ToArray();
        var monthStart = new DateTime(asOf.Year, asOf.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        var windowStart = monthStart.AddMonths(-TrailingMonths);
        var competitorFrom = asOf.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc).AddDays(-CompetitorLookbackDays);
        var competitorTo = asOf.ToDateTime(TimeOnly.MaxValue, DateTimeKind.Utc);

        var competitor = await db.Database.SqlQuery<CompetitorMeanRow>($"""
            SELECT "ProductId", AVG("Price") AS "MeanPrice" FROM (
                SELECT DISTINCT ON ("ProductId", "CompetitorName") "ProductId", "CompetitorName", "Price"
                FROM "CompetitorPrices"
                WHERE "ProductId" = ANY({ids}) AND "ObservedAt" >= {competitorFrom} AND "ObservedAt" <= {competitorTo}
                ORDER BY "ProductId", "CompetitorName", "ObservedAt" DESC) latest
            GROUP BY "ProductId"
            """).ToDictionaryAsync(r => r.ProductId, r => r.MeanPrice, ct);

        // Only the trailing window is aggregated: chunk exclusion keeps this independent of how much history exists.
        var window = await db.Database.SqlQuery<SalesWindowRow>($"""
            SELECT "ProductId", SUM("Quantity")::bigint AS "WindowUnits", SUM("Quantity" * "Price") AS "WindowRevenue",
                   MIN("SaleDate") AS "FirstSale"
            FROM "SalesRecords"
            WHERE "ProductId" = ANY({ids}) AND "SaleDate" >= {windowStart} AND "SaleDate" < {monthStart}
            GROUP BY "ProductId"
            """).ToDictionaryAsync(r => r.ProductId, ct);

        // "Has any sale before the window" is a per-product index probe that stops at the first hit,
        // instead of aggregating the whole history.
        var hasEarlierSales = (await db.Database.SqlQuery<ProductIdRow>($"""
            SELECT u.id AS "ProductId"
            FROM unnest({ids}) AS u(id)
            WHERE EXISTS (SELECT 1 FROM "SalesRecords" s WHERE s."ProductId" = u.id AND s."SaleDate" < {windowStart})
            """).ToListAsync(ct)).Select(r => r.ProductId).ToHashSet();

        var result = new Dictionary<Guid, ProductSignals>(products.Count);
        foreach (var product in products)
        {
            decimal? competitorPrice = competitor.TryGetValue(product.Id, out var mean) ? mean : null;
            window.TryGetValue(product.Id, out var row);
            var trailingMonthly = TrailingMonthlyDemand(row, hasEarlierSales.Contains(product.Id), monthStart);

            // One window feeds three model inputs: the stock proxy and historical_avg_demand (both from the run-rate),
            // and historical_avg_price (unit-weighted; unknown when nothing was sold in the window).
            decimal? historicalAvgPrice = row is { WindowUnits: > 0 } ? row.WindowRevenue / row.WindowUnits : null;
            result[product.Id] = new ProductSignals(
                competitorPrice, StockProxy.Estimate(trailingMonthly), historicalAvgPrice,
                (float)(trailingMonthly ?? ProductSignals.NoHistoryDemand));
        }
        return result;
    }

    /// <summary>
    /// Run-rate over the months actually available (1 to 3), like pandas rolling(min_periods=1) in training.
    /// null = the product has no sales history at all (training then assumed one unit per month).
    /// </summary>
    private static double? TrailingMonthlyDemand(SalesWindowRow? window, bool hasEarlierSales, DateTime monthStart)
    {
        if (hasEarlierSales) return (window?.WindowUnits ?? 0) / (double)TrailingMonths; // a full 3 months of history exists
        if (window is null) return null;

        var firstMonth = new DateTime(window.FirstSale.Year, window.FirstSale.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        var monthsOfHistory = (monthStart.Year - firstMonth.Year) * 12 + monthStart.Month - firstMonth.Month;
        return (double)window.WindowUnits / Math.Clamp(monthsOfHistory, 1, TrailingMonths);
    }

    // Shapes for SqlQuery<T>: property names must match the column aliases above.
    internal sealed class CompetitorMeanRow
    {
        public Guid ProductId { get; set; }
        public decimal MeanPrice { get; set; }
    }

    internal sealed class SalesWindowRow
    {
        public Guid ProductId { get; set; }
        public long WindowUnits { get; set; }
        public decimal WindowRevenue { get; set; }
        public DateTime FirstSale { get; set; }
    }

    internal sealed class ProductIdRow
    {
        public Guid ProductId { get; set; }
    }
}
