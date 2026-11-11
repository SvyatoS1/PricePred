using Microsoft.EntityFrameworkCore;
using PricePred.Application.Common.Interfaces;
using PricePred.Application.Common.Models;
using PricePred.Application.Pricing;
using PricePred.Domain.Entities;

namespace PricePred.Infrastructure.Persistence;

/// <summary>
/// Computes the market/stock/history inputs for the whole catalog with set-based queries (no per-product round-trips):
///  - competitor price: mean of each competitor's most recent observation inside the lookback window;
///  - stock level: <see cref="StockProxy"/> over the trailing three full calendar months of sales,
///    exactly the window the model was trained with (previous 3 months, current month excluded);
///  - past sales: units per calendar month over the previous six months, the units of the seven days before the month
///    starts, and each product's first sale. These must match add_lag_features and data_prep.recent_units in ml/training.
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

        // Bounded by the longest feature's window, so this also stays independent of how much history exists.
        // The recent days lie inside the previous month (7 < 28), so the same scan counts them.
        var pastFrom = monthStart.AddMonths(-FeatureVector.LongHistoryMonths);
        var recentFrom = monthStart.AddDays(-FeatureVector.RecentDays);
        var monthly = (await db.Database.SqlQuery<MonthlyUnitsRow>($"""
            SELECT "ProductId", date_trunc('month', "SaleDate", 'UTC') AS "Month", SUM("Quantity")::bigint AS "Units",
                   COALESCE(SUM("Quantity") FILTER (WHERE "SaleDate" >= {recentFrom}), 0)::bigint AS "RecentUnits"
            FROM "SalesRecords"
            WHERE "ProductId" = ANY({ids}) AND "SaleDate" >= {pastFrom} AND "SaleDate" < {monthStart}
            GROUP BY 1, 2
            """).ToListAsync(ct)).ToLookup(r => r.ProductId);

        // The earliest row per product is an index probe per product (not an aggregate over the whole history).
        var firstSale = await db.Database.SqlQuery<FirstSaleRow>($"""
            SELECT u.id AS "ProductId", f."SaleDate" AS "FirstSale"
            FROM unnest({ids}) AS u(id)
            CROSS JOIN LATERAL (SELECT s."SaleDate" FROM "SalesRecords" s WHERE s."ProductId" = u.id AND s."SaleDate" < {monthStart}
                                ORDER BY s."SaleDate" LIMIT 1) f
            """).ToDictionaryAsync(r => r.ProductId, r => r.FirstSale, ct);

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
                (float)(trailingMonthly ?? ProductSignals.NoHistoryDemand),
                PastSalesFrom(monthly[product.Id], firstSale.TryGetValue(product.Id, out var first) ? first : null, monthStart));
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

    /// <summary>
    /// Months before the first sale do not exist in training: they count as zero units for the lags, but are not part of the
    /// mean or the active share. A product that stopped selling keeps its existing months, now with real zeros.
    /// </summary>
    internal static PastSales PastSalesFrom(IEnumerable<MonthlyUnitsRow> months, DateTime? firstSale, DateTime monthStart)
    {
        if (firstSale is not { } first) return PastSales.None;

        var firstMonth = new DateTime(first.Year, first.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        var age = (monthStart.Year - firstMonth.Year) * 12 + monthStart.Month - firstMonth.Month;
        if (age <= 0) return PastSales.None;

        var rows = months.ToList();
        var units = rows.ToDictionary(m => (monthStart.Year - m.Month.Year) * 12 + monthStart.Month - m.Month.Month, m => m.Units);
        float Ago(int n) => units.GetValueOrDefault(n);

        var longWindow = Math.Min(age, FeatureVector.LongHistoryMonths);
        var activityWindow = Math.Min(age, FeatureVector.ActivityMonths);
        return new PastSales(
            Ago(1), Ago(2), Ago(3),
            Enumerable.Range(1, longWindow).Sum(Ago) / longWindow,
            age,
            Enumerable.Range(1, activityWindow).Count(n => Ago(n) > 0) / (float)activityWindow,
            rows.Sum(m => m.RecentUnits));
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

    internal sealed class MonthlyUnitsRow
    {
        public Guid ProductId { get; set; }
        public DateTime Month { get; set; }
        public long Units { get; set; }
        public long RecentUnits { get; set; }
    }

    internal sealed class FirstSaleRow
    {
        public Guid ProductId { get; set; }
        public DateTime FirstSale { get; set; }
    }

    internal sealed class ProductIdRow
    {
        public Guid ProductId { get; set; }
    }
}
