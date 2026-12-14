using PricePred.Application.Common.Models;
using PricePred.Application.Pricing;

namespace PricePred.Application.UnitTests.Pricing;

public class FeatureVectorBuilderTests
{
    private static readonly DateOnly Mar = new(2018, 3, 14);

    private static FeatureVectorBuilder Builder() => new(
        seasonalityByMonth: Enumerable.Range(1, 12).ToDictionary(m => m, m => 0.5f + m / 10f),
        categoryEncoding: new Dictionary<string, int> { ["health_beauty"] = 3, ["toys"] = 7, ["unknown"] = 9 });

    private static float[] Build(FeatureVectorBuilder b, string category = "toys", DateOnly? date = null, float stock = 42f) =>
        b.Build(99.9m, 95.5m, date ?? Mar, stock, category, historicalAvgPrice: 97.25m, historicalAvgDemand: 6.5f,
           pastSales: new PastSales(11f, 12f, 13f, 14.5f, 15f, 0.5f, 4f));

    [Fact]
    public void Build_ProducesFeaturesInContractOrder()
    {
        // order: price, competitor_price, seasonality, stock_level, category_encoded, historical_avg_price, historical_avg_demand,
        //        demand_lag1, demand_lag2, demand_lag3, demand_mean6, months_since_first_sale, active_share3, demand_last_7_days
        var v = Build(Builder());

        Assert.Equal(new[] { 99.9f, 95.5f, 0.8f, 42f, 7f, 97.25f, 6.5f, 11f, 12f, 13f, 14.5f, 15f, 0.5f, 4f }, v);
    }

    [Fact]
    public void Build_VectorLengthMatchesFeatureContract()
    {
        Assert.Equal(FeatureVector.Length, Build(Builder()).Length);
        Assert.Equal(14, FeatureVector.Length);
    }

    [Fact]
    public void FeatureNames_AreInContractOrderAndIndexConstantsPointAtThem()
    {
        Assert.Equal("price", FeatureVector.Names[FeatureVector.PriceIndex]);
        Assert.Equal("competitor_price", FeatureVector.Names[FeatureVector.CompetitorPriceIndex]);
        Assert.Equal("seasonality", FeatureVector.Names[FeatureVector.SeasonalityIndex]);
        Assert.Equal("stock_level", FeatureVector.Names[FeatureVector.StockLevelIndex]);
        Assert.Equal("category_encoded", FeatureVector.Names[FeatureVector.CategoryIndex]);
        Assert.Equal("historical_avg_price", FeatureVector.Names[FeatureVector.HistoricalAvgPriceIndex]);
        Assert.Equal("historical_avg_demand", FeatureVector.Names[FeatureVector.HistoricalAvgDemandIndex]);
    }

    [Fact]
    public void Build_UnknownCategory_FallsBackToUnknownCode()
    {
        Assert.Equal(9f, Build(Builder(), category: "never_seen")[FeatureVector.CategoryIndex]);
    }

    [Fact]
    public void Build_UnknownCategoryAndNoUnknownEntry_Throws()
    {
        var builder = new FeatureVectorBuilder(
            new Dictionary<int, float> { [1] = 1f }, new Dictionary<string, int> { ["toys"] = 1 });

        Assert.Throws<ArgumentException>(() => Build(builder, category: "never_seen"));
    }

    [Fact]
    public void Build_MonthMissingFromSeasonality_UsesNeutralIndex()
    {
        var builder = new FeatureVectorBuilder(
            new Dictionary<int, float> { [1] = 2f }, new Dictionary<string, int> { ["unknown"] = 0 });

        Assert.Equal(1f, Build(builder, category: "x", date: new DateOnly(2018, 6, 1))[FeatureVector.SeasonalityIndex]);
    }

    [Theory]
    [InlineData(0, 10, 1, 10, 1)]    // price
    [InlineData(-1, 10, 1, 10, 1)]
    [InlineData(10, 0, 1, 10, 1)]    // competitor price
    [InlineData(10, 10, -1, 10, 1)]  // stock
    [InlineData(10, 10, 1, 0, 1)]    // historical average price
    [InlineData(10, 10, 1, 10, -1)]  // historical average demand
    public void Build_InvalidInputs_Throw(double price, double competitor, float stock, double histPrice, float histDemand)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Builder().Build(
            (decimal)price, (decimal)competitor, Mar, stock, "toys", (decimal)histPrice, histDemand, PastSales.None));
    }

    [Fact]
    public void Build_ZeroHistoricalDemandIsValid_ARealZeroIsRealHistory()
    {
        var v = Builder().Build(10m, 10m, Mar, 1f, "toys", 10m, 0f, PastSales.None);

        Assert.Equal(0f, v[FeatureVector.HistoricalAvgDemandIndex]);
    }

    [Fact]
    public void Build_ReturnsFreshArrayEachCall()
    {
        var builder = Builder();

        Assert.NotSame(Build(builder), Build(builder));
    }
}
