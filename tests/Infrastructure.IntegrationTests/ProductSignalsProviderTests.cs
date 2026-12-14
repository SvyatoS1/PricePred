using PricePred.Application.Pricing;
using PricePred.Domain.Entities;
using PricePred.Infrastructure.Persistence;

namespace PricePred.Infrastructure.IntegrationTests;

[Collection(DatabaseCollection.Name)]
public class ProductSignalsProviderTests(DatabaseFixture db)
{
    private static readonly DateOnly AsOf = new(2026, 6, 15); // trailing window = 2026-03-01 .. 2026-05-31

    private static DateTime Utc(int y, int m, int d) => new(y, m, d, 0, 0, 0, DateTimeKind.Utc);

    private async Task<Product> AddProductAsync()
    {
        await using var ctx = db.AppContext();
        var product = new Product
        {
            Id = Guid.NewGuid(), Name = "p", Category = "toys", Cost = 70m, MinPrice = 80m, MaxPrice = 120m,
            CurrentPrice = 100m, MinMarginThreshold = 0.15m, MaxPriceChangePercent = 0.10m,
        };
        ctx.Products.Add(product);
        await ctx.SaveChangesAsync();
        return product;
    }

    private async Task<(float Stock, decimal? Competitor)> SignalsForAsync(Product product)
    {
        var s = await FullSignalsForAsync(product);
        return (s.StockLevel, s.CompetitorPrice);
    }

    private async Task<PricePred.Application.Common.Models.ProductSignals> FullSignalsForAsync(Product product)
    {
        await using var ctx = db.AppContext();
        return (await new ProductSignalsProvider(ctx).GetSignalsAsync(new[] { product }, AsOf))[product.Id];
    }

    [RequiresDockerFact]
    public async Task HistoryFeatures_AreTheUnitWeightedPriceAndMeanDemandOfTheTrailingThreeMonths()
    {
        var product = await AddProductAsync();
        await using (var ctx = db.AppContext())
        {
            ctx.SalesRecords.AddRange(
                new SalesRecord { ProductId = product.Id, SaleDate = Utc(2025, 12, 1), Quantity = 500, Price = 1m },    // before the window
                new SalesRecord { ProductId = product.Id, SaleDate = Utc(2026, 3, 1), Quantity = 2, Price = 10m },
                new SalesRecord { ProductId = product.Id, SaleDate = Utc(2026, 4, 1), Quantity = 4, Price = 10m },
                new SalesRecord { ProductId = product.Id, SaleDate = Utc(2026, 5, 1), Quantity = 6, Price = 20m },
                new SalesRecord { ProductId = product.Id, SaleDate = Utc(2026, 6, 5), Quantity = 900, Price = 999m }); // current month
            await ctx.SaveChangesAsync();
        }

        var s = await FullSignalsForAsync(product);

        Assert.Equal(15m, s.HistoricalAvgPrice);       // (10*2 + 10*4 + 20*6) / 12, weighted by units sold
        Assert.Equal(4f, s.HistoricalAvgDemand);       // (2 + 4 + 6) / 3
    }

    [RequiresDockerFact]
    public async Task HistoryFeatures_NoHistoryAtAll_UseTheDefaults()
    {
        var s = await FullSignalsForAsync(await AddProductAsync());

        Assert.Null(s.HistoricalAvgPrice);              // the generator then falls back to the product's own price
        Assert.Equal(1f, s.HistoricalAvgDemand);
    }

    [RequiresDockerFact]
    public async Task HistoryFeatures_OlderHistoryButNothingInTheWindow_ZeroDemandAndNoPrice()
    {
        var product = await AddProductAsync();
        await using (var ctx = db.AppContext())
        {
            ctx.SalesRecords.Add(new SalesRecord { ProductId = product.Id, SaleDate = Utc(2025, 1, 1), Quantity = 8, Price = 100m });
            await ctx.SaveChangesAsync();
        }

        var s = await FullSignalsForAsync(product);

        Assert.Equal(0f, s.HistoricalAvgDemand);       // a real zero, not "no history"
        Assert.Null(s.HistoricalAvgPrice);
    }

    [RequiresDockerFact]
    public async Task NoHistory_UsesTrainingDefaults()
    {
        var product = await AddProductAsync();

        var (stock, competitor) = await SignalsForAsync(product);

        Assert.Null(competitor);
        Assert.Equal(StockProxy.Estimate(null), stock);
    }

    [RequiresDockerFact]
    public async Task CompetitorPrice_IsMeanOfEachCompetitorsLatestObservation()
    {
        var product = await AddProductAsync();
        await using (var ctx = db.AppContext())
        {
            ctx.CompetitorPrices.AddRange(
                new CompetitorPrice { ProductId = product.Id, CompetitorName = "A", ObservedAt = Utc(2026, 5, 1), Price = 90m },
                new CompetitorPrice { ProductId = product.Id, CompetitorName = "A", ObservedAt = Utc(2026, 6, 10), Price = 100m }, // latest of A
                new CompetitorPrice { ProductId = product.Id, CompetitorName = "B", ObservedAt = Utc(2026, 6, 1), Price = 110m },  // latest of B
                new CompetitorPrice { ProductId = product.Id, CompetitorName = "C", ObservedAt = Utc(2024, 1, 1), Price = 500m },  // outside lookback
                new CompetitorPrice { ProductId = product.Id, CompetitorName = "D", ObservedAt = Utc(2026, 7, 1), Price = 999m }); // after asOf
            await ctx.SaveChangesAsync();
        }

        var (_, competitor) = await SignalsForAsync(product);

        Assert.Equal(105m, competitor); // (100 + 110) / 2
    }

    [RequiresDockerFact]
    public async Task StockProxy_UsesTrailingThreeFullMonthsAndExcludesTheCurrentMonth()
    {
        var product = await AddProductAsync();
        await using (var ctx = db.AppContext())
        {
            ctx.SalesRecords.AddRange(
                new SalesRecord { ProductId = product.Id, SaleDate = Utc(2025, 12, 1), Quantity = 100, Price = 100m }, // older than the window
                new SalesRecord { ProductId = product.Id, SaleDate = Utc(2026, 3, 1), Quantity = 3, Price = 100m },
                new SalesRecord { ProductId = product.Id, SaleDate = Utc(2026, 4, 1), Quantity = 6, Price = 100m },
                new SalesRecord { ProductId = product.Id, SaleDate = Utc(2026, 5, 1), Quantity = 9, Price = 100m },
                new SalesRecord { ProductId = product.Id, SaleDate = Utc(2026, 6, 5), Quantity = 500, Price = 100m }); // current month: ignored
            await ctx.SaveChangesAsync();
        }

        var (stock, _) = await SignalsForAsync(product);

        Assert.Equal(StockProxy.Estimate((3 + 6 + 9) / 3.0), stock); // run-rate 6/month -> 14
    }

    [RequiresDockerFact]
    public async Task ShortHistory_AveragesOverMonthsAvailableLikeTraining()
    {
        var product = await AddProductAsync();
        await using (var ctx = db.AppContext())
        {
            ctx.SalesRecords.Add(new SalesRecord { ProductId = product.Id, SaleDate = Utc(2026, 5, 1), Quantity = 8, Price = 100m });
            await ctx.SaveChangesAsync();
        }

        var (stock, _) = await SignalsForAsync(product);

        Assert.Equal(StockProxy.Estimate(8.0), stock); // only one month of history -> divide by 1, not 3
    }

    [RequiresDockerFact]
    public async Task ProductWithSalesHistoryButNoRecentSales_HasZeroRunRate()
    {
        var product = await AddProductAsync();
        await using (var ctx = db.AppContext())
        {
            ctx.SalesRecords.Add(new SalesRecord { ProductId = product.Id, SaleDate = Utc(2025, 1, 1), Quantity = 8, Price = 100m });
            await ctx.SaveChangesAsync();
        }

        var (stock, _) = await SignalsForAsync(product);

        Assert.Equal(StockProxy.Estimate(0.0), stock);
    }

    [RequiresDockerFact]
    public async Task SignalsAreIsolatedPerProductInOneBulkCall()
    {
        var a = await AddProductAsync();
        var b = await AddProductAsync();
        await using (var ctx = db.AppContext())
        {
            ctx.CompetitorPrices.Add(new CompetitorPrice { ProductId = a.Id, CompetitorName = "A", ObservedAt = Utc(2026, 6, 1), Price = 42m });
            await ctx.SaveChangesAsync();
        }
        await using var read = db.AppContext();

        var map = await new ProductSignalsProvider(read).GetSignalsAsync(new[] { a, b }, AsOf);

        Assert.Equal(42m, map[a.Id].CompetitorPrice);
        Assert.Null(map[b.Id].CompetitorPrice);
    }

    // ---- past sales: the same definitions as add_lag_features in ml/training (AsOf is June 2026) ----

    private async Task<PricePred.Application.Common.Models.PastSales> PastSalesAsync(params (int Year, int Month, int Units)[] sales)
    {
        var product = await AddProductAsync();
        await using (var ctx = db.AppContext())
        {
            ctx.SalesRecords.AddRange(sales.Select(x => new SalesRecord
                { ProductId = product.Id, SaleDate = Utc(x.Year, x.Month, 3), Quantity = x.Units, Price = 10m }));
            await ctx.SaveChangesAsync();
        }
        return (await FullSignalsForAsync(product)).PastSales!;
    }

    [RequiresDockerFact]
    public async Task PastSales_KnownValues_LongHistoryWithAGap()
    {
        // units per month going back from May: 7, 0 (April), 5, 1, 1, 1, and 100 in Nov 2025, just outside six months
        var past = await PastSalesAsync((2025, 11, 100), (2025, 12, 1), (2026, 1, 1), (2026, 2, 1), (2026, 3, 5), (2026, 5, 7));

        Assert.Equal(7f, past.Lag1);
        Assert.Equal(0f, past.Lag2);
        Assert.Equal(5f, past.Lag3);
        Assert.Equal((7f + 0f + 5f + 1f + 1f + 1f) / 6f, past.Mean6);
        Assert.Equal(7f, past.MonthsSinceFirstSale);
        Assert.Equal(2f / 3f, past.ActiveShare3);
    }

    [RequiresDockerFact]
    public async Task PastSales_ShortHistory_CountsOnlyMonthsSinceTheFirstSale()
    {
        var past = await PastSalesAsync((2026, 4, 6), (2026, 5, 2));

        Assert.Equal(2f, past.Lag1);
        Assert.Equal(6f, past.Lag2);
        Assert.Equal(0f, past.Lag3);            // before the first sale
        Assert.Equal(4f, past.Mean6);           // (2 + 6) / 2 months, not / 6
        Assert.Equal(2f, past.MonthsSinceFirstSale);
        Assert.Equal(1f, past.ActiveShare3);
    }

    [RequiresDockerFact]
    public async Task PastSales_SeveralRecordsInAMonth_AreSummed_AndTheCurrentMonthIsIgnored()
    {
        var past = await PastSalesAsync((2026, 5, 2), (2026, 5, 3), (2026, 6, 900));

        Assert.Equal(5f, past.Lag1);
        Assert.Equal(1f, past.MonthsSinceFirstSale);
    }

    [RequiresDockerFact]
    public async Task PastSales_UnitsLast7Days_AreTheSevenDaysBeforeTheMonthStarts()
    {
        // AsOf is June 2026: the window is [May 25, June 1). May 24 23:59 is outside, June's own sales never count.
        var product = await AddProductAsync();
        await using (var ctx = db.AppContext())
        {
            ctx.SalesRecords.AddRange(
                new SalesRecord { ProductId = product.Id, SaleDate = new DateTime(2026, 5, 24, 23, 59, 0, DateTimeKind.Utc), Quantity = 100, Price = 10m },
                new SalesRecord { ProductId = product.Id, SaleDate = Utc(2026, 5, 25), Quantity = 2, Price = 10m },
                new SalesRecord { ProductId = product.Id, SaleDate = new DateTime(2026, 5, 31, 23, 59, 0, DateTimeKind.Utc), Quantity = 3, Price = 10m },
                new SalesRecord { ProductId = product.Id, SaleDate = Utc(2026, 6, 1), Quantity = 900, Price = 10m });
            await ctx.SaveChangesAsync();
        }

        var past = (await FullSignalsForAsync(product)).PastSales!;

        Assert.Equal(5f, past.UnitsLast7Days);
        Assert.Equal(105f, past.Lag1);   // the whole of May
    }

    [RequiresDockerFact]
    public async Task PastSales_FirstSaleInTheCurrentMonth_MeansNoHistoryYet()
    {
        Assert.Equal(PricePred.Application.Common.Models.PastSales.None, await PastSalesAsync((2026, 6, 4)));
    }

    [RequiresDockerFact]
    public async Task PastSales_NoSalesAtAll_MeansNoHistory()
    {
        Assert.Equal(PricePred.Application.Common.Models.PastSales.None, (await FullSignalsForAsync(await AddProductAsync())).PastSales);
    }

    [RequiresDockerFact]
    public async Task PastSales_StoppedSellingLongAgo_RealZerosWithItsFullAge()
    {
        var past = await PastSalesAsync((2024, 6, 50));

        Assert.Equal(0f, past.Lag1);
        Assert.Equal(0f, past.Mean6);
        Assert.Equal(24f, past.MonthsSinceFirstSale);
        Assert.Equal(0f, past.ActiveShare3);
    }

    [RequiresDockerFact]
    public async Task VolumeCapBound_FitsTheColumnAndSurvivesARoundTrip()
    {
        var product = await AddProductAsync();
        var id = Guid.NewGuid();
        await using (var ctx = db.AppContext())
        {
            ctx.PriceRecommendations.Add(new PriceRecommendation
            {
                Id = id, ProductId = product.Id, BasePrice = 100m, RecommendedPrice = 103m, PredictedDemand = 5f,
                ElasticityCoefficient = -1.46m, Status = PricePred.Domain.Enums.RecommendationStatus.PendingReview,
                ConstraintBound = PricePred.Domain.Enums.PriceBound.VolumeCap, CreatedAt = DateTime.UtcNow,
            });
            await ctx.SaveChangesAsync();
        }

        await using var read = db.AppContext();
        Assert.Equal(PricePred.Domain.Enums.PriceBound.VolumeCap, read.PriceRecommendations.Single(r => r.Id == id).ConstraintBound);
    }
}
