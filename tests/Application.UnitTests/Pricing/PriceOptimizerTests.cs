using NSubstitute;
using PricePred.Application.Common.Interfaces;
using PricePred.Application.Pricing;
using PricePred.Domain.Entities;
using PricePred.Domain.Enums;

namespace PricePred.Application.UnitTests.Pricing;

public class PriceOptimizerTests
{
    private const decimal NoVolumeLimit = 1m;
    private static readonly float[] BaseFeatures = { 0f, 9.5f, 1.1f, 40f, 3f };

    /// <summary>Wide rules by default (no margin floor, +/-50% band) so tests control the corridor explicitly.</summary>
    private static Product Product(decimal current = 10m, decimal min = 5m, decimal max = 20m, decimal cost = 5m,
        decimal maxChange = 0.5m, decimal minMargin = 0m) => new()
    {
        Id = Guid.NewGuid(), Cost = cost, MinPrice = min, MaxPrice = max, CurrentPrice = current,
        MinMarginThreshold = minMargin, MaxPriceChangePercent = maxChange,
    };

    private static IDemandForecastService Forecast(float demand = 100f)
    {
        var service = Substitute.For<IDemandForecastService>();
        service.PredictDemand(Arg.Any<float[]>()).Returns(demand);
        return service;
    }

    private static PriceRecommendation Optimize(Product product, double elasticity, decimal limit = NoVolumeLimit, decimal step = 1m, float demand = 100f) =>
        new PriceOptimizer(step, limit).OptimizePrice(product, BaseFeatures, Forecast(demand), elasticity);

    // ---- the search: profit along the measured elasticity ----

    [Fact]
    public void OptimizePrice_PicksTheProfitMaximizingGridPoint()
    {
        // constant elasticity: the best price is cost * e / (e + 1) = 6 * 2 = 12
        var rec = Optimize(Product(current: 10m, cost: 6m), elasticity: -2);

        Assert.Equal(12m, rec.RecommendedPrice);
    }

    [Fact]
    public void OptimizePrice_DemandFollowsTheElasticityFromTheForecastAtTheCurrentPrice()
    {
        var rec = Optimize(Product(current: 10m, cost: 6m), elasticity: -2, demand: 100f);

        Assert.Equal(100f * MathF.Pow(10f / 12f, 2f), rec.PredictedDemand, precision: 3); // the demand belongs to the recommended price
    }

    [Theory]
    [InlineData(0.5f)]
    [InlineData(1000f)]
    [InlineData(0f)]
    public void OptimizePrice_TheForecastScalesVolume_ButDoesNotDecideThePrice(float forecast)
    {
        var rec = Optimize(Product(current: 10m, cost: 6m), elasticity: -2, demand: forecast);

        Assert.Equal(12m, rec.RecommendedPrice);
    }

    [Fact]
    public void OptimizePrice_ZeroForecast_ExpectsZeroDemand()
    {
        Assert.Equal(0f, Optimize(Product(), elasticity: -2, demand: 0f).PredictedDemand);
    }

    [Fact]
    public void OptimizePrice_AsksTheForestOnce_AtTheCurrentPrice_WithoutTouchingTheInput()
    {
        var seen = new List<float[]>();
        var service = Substitute.For<IDemandForecastService>();
        service.PredictDemand(Arg.Any<float[]>()).Returns(call => { seen.Add((float[])call.Arg<float[]>().Clone()); return 50f; });
        var baseline = (float[])BaseFeatures.Clone();

        new PriceOptimizer(1m).OptimizePrice(Product(current: 12m), BaseFeatures, service, -2);

        Assert.Equal(baseline, BaseFeatures);
        var call = Assert.Single(seen);
        Assert.Equal(12f, call[FeatureVector.PriceIndex]);
        Assert.Equal(baseline.Skip(1), call.Skip(1));
    }

    [Fact]
    public void OptimizePrice_RecordsTheMeasuredElasticity()
    {
        Assert.Equal(-1.46m, Optimize(Product(), elasticity: -1.46).ElasticityCoefficient);
    }

    [Fact]
    public void OptimizePrice_CurrentPriceOffTheStepGrid_IsStillACandidate()
    {
        // the best price is exactly the current 10.00, and 5.00 + k * 0.7 never lands on it
        var rec = Optimize(Product(current: 10m, cost: 5m), elasticity: -2, step: 0.7m);

        Assert.Equal(10m, rec.RecommendedPrice);
        Assert.Null(rec.ConstraintBound);
    }

    // ---- the corridor ----

    [Fact]
    public void OptimizePrice_InsensitiveDemand_StopsAtTheChangeCap_AndSaysSo()
    {
        var rec = Optimize(Product(current: 10m, maxChange: 0.1m), elasticity: -0.5);

        Assert.Equal(11m, rec.RecommendedPrice);
        Assert.True(rec.IsConstraintBinding);
        Assert.Equal(PriceBound.Upper, rec.ConstraintBound);
    }

    [Fact]
    public void OptimizePrice_UpperBoundIsAlwaysOnTheGrid_EvenWhenNotAMultipleOfTheStep()
    {
        var rec = Optimize(Product(current: 10m, maxChange: 0.1m), elasticity: -0.5, step: 0.7m);

        Assert.Equal(11m, rec.RecommendedPrice);    // 9 + k * 0.7 never lands on it
    }

    [Fact]
    public void OptimizePrice_VerySensitiveDemand_StopsAtTheLowerEdge_AndSaysSo()
    {
        // the best price is 5 * 5/4 = 6.25, below the band [9, 11]
        var rec = Optimize(Product(current: 10m, cost: 5m, maxChange: 0.1m), elasticity: -5);

        Assert.Equal(9m, rec.RecommendedPrice);
        Assert.Equal(PriceBound.Lower, rec.ConstraintBound);
    }

    [Fact]
    public void OptimizePrice_ProductCorridorIsTheBindingRule_AlsoCountsAsBinding()
    {
        var rec = Optimize(Product(current: 10m, max: 12m, maxChange: 0.5m), elasticity: -0.5);

        Assert.Equal(12m, rec.RecommendedPrice); // the change cap alone would allow 15
        Assert.Equal(PriceBound.Upper, rec.ConstraintBound);
    }

    [Fact]
    public void OptimizePrice_InfeasibleRules_TakesTheFallbackAndFlagsTheConflict()
    {
        // margin floor 95 / 0.85 = 111.77 cannot be met within +10% of 100
        var rec = Optimize(Product(current: 100m, min: 80m, max: 130m, cost: 95m, maxChange: 0.1m, minMargin: 0.15m), elasticity: -1);

        Assert.Equal(111.77m, rec.RecommendedPrice);
        Assert.Equal(PriceBound.Lower, rec.ConstraintBound);
    }

    // ---- the volume limit ----

    [Fact]
    public void OptimizePrice_VolumeLimit_StopsTheRaiseWhereExpectedUnitsWouldFallTooFar()
    {
        // e = -1: 100 * 0.95^(1/-1) = 105.263..., rounded down to the cent; the corridor alone would allow 110
        var rec = Optimize(Product(current: 100m, min: 50m, max: 200m, cost: 50m, maxChange: 0.1m), elasticity: -1, limit: 0.05m);

        Assert.Equal(105.26m, rec.RecommendedPrice);
        Assert.Equal(PriceBound.VolumeCap, rec.ConstraintBound);
        Assert.True(rec.IsConstraintBinding);
    }

    [Theory]
    [InlineData(-0.66)]
    [InlineData(-1.0)]
    [InlineData(-1.46)]
    [InlineData(-2.9)]
    public void OptimizePrice_ExpectedUnitsNeverFallByMoreThanTheLimit(double elasticity)
    {
        var rec = Optimize(Product(current: 100m, min: 50m, max: 200m, cost: 80m, maxChange: 0.1m), elasticity, limit: 0.05m, demand: 100f);

        Assert.True(rec.RecommendedPrice > 100m);
        Assert.InRange(rec.PredictedDemand, 95f, 100f);
    }

    [Fact]
    public void OptimizePrice_MoreSensitiveCategory_GetsASmallerRaise()
    {
        Product Same() => Product(current: 100m, min: 50m, max: 200m, cost: 80m, maxChange: 0.1m);

        var sensitive = Optimize(Same(), elasticity: -1.46, limit: 0.05m);
        var calmer = Optimize(Same(), elasticity: -0.72, limit: 0.05m);

        Assert.Equal(103.57m, sensitive.RecommendedPrice);
        Assert.Equal(107.38m, calmer.RecommendedPrice);
    }

    [Fact]
    public void OptimizePrice_LimitWiderThanTheCorridor_TheCorridorIsWhatBinds()
    {
        // e = -0.39 would allow +14%
        var rec = Optimize(Product(current: 100m, min: 50m, max: 200m, cost: 50m, maxChange: 0.1m), elasticity: -0.39, limit: 0.05m);

        Assert.Equal(110m, rec.RecommendedPrice);
        Assert.Equal(PriceBound.Upper, rec.ConstraintBound);
    }

    [Fact]
    public void OptimizePrice_ProfitPeaksBelowTheLimit_NothingBinds()
    {
        // the best price is 6 * 2 = 12, the current price; the limit would allow 12.31
        var rec = Optimize(Product(current: 12m, cost: 6m), elasticity: -2, limit: 0.05m);

        Assert.Equal(12m, rec.RecommendedPrice);
        Assert.Null(rec.ConstraintBound);
        Assert.False(rec.IsConstraintBinding);
    }

    [Fact]
    public void OptimizePrice_ALowerPriceIsNotHeldBackByTheLimit()
    {
        var rec = Optimize(Product(current: 10m, cost: 5m, maxChange: 0.1m), elasticity: -5, limit: 0.05m);

        Assert.Equal(9m, rec.RecommendedPrice);
        Assert.Equal(PriceBound.Lower, rec.ConstraintBound);
    }

    [Fact]
    public void OptimizePrice_TheMarginFloorWinsOverTheLimit()
    {
        // the current 10 is under the margin floor 10 / 0.85 = 11.77: reaching it costs more volume than the limit allows
        var rec = Optimize(Product(current: 10m, min: 5m, max: 20m, cost: 10m, maxChange: 0.5m, minMargin: 0.15m), elasticity: -1, limit: 0.05m);

        Assert.Equal(11.77m, rec.RecommendedPrice);
        Assert.Equal(PriceBound.Lower, rec.ConstraintBound);
    }

    [Fact]
    public void OptimizePrice_LimitOfOne_SwitchesItOff()
    {
        var rec = Optimize(Product(current: 100m, min: 50m, max: 200m, cost: 50m, maxChange: 0.1m), elasticity: -1, limit: 1m);

        Assert.Equal(110m, rec.RecommendedPrice);
        Assert.Equal(PriceBound.Upper, rec.ConstraintBound);
    }

    // ---- the record, and invalid input ----

    [Fact]
    public void OptimizePrice_ReturnsPendingReviewRecommendationForProduct_FromTheCurrentPrice()
    {
        var product = Product(current: 10m);

        var rec = Optimize(product, elasticity: -2);

        Assert.Equal(product.Id, rec.ProductId);
        Assert.Equal(10m, rec.BasePrice);
        Assert.Equal(RecommendationStatus.PendingReview, rec.Status);
    }

    [Fact]
    public void OptimizePrice_ForecastServiceThrows_PropagatesSoCallerCanFallBack()
    {
        var service = Substitute.For<IDemandForecastService>();
        service.PredictDemand(Arg.Any<float[]>()).Returns(_ => throw new InvalidOperationException("onnx failure"));

        Assert.Throws<InvalidOperationException>(() => new PriceOptimizer(1m).OptimizePrice(Product(), BaseFeatures, service, -1));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(0.5)]
    public void OptimizePrice_NonNegativeElasticity_Throws(double elasticity)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Optimize(Product(), elasticity));
    }

    [Fact]
    public void OptimizePrice_EmptyFeatureVector_Throws()
    {
        Assert.Throws<ArgumentException>(() => new PriceOptimizer(1m).OptimizePrice(Product(), Array.Empty<float>(), Forecast(), -1));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Constructor_NonPositivePriceStep_Throws(double step)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new PriceOptimizer((decimal)step));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-0.05)]
    [InlineData(1.5)]
    public void Constructor_VolumeLimitOutsideZeroToOne_Throws(double limit)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new PriceOptimizer(1m, (decimal)limit));
    }

    [Fact]
    public void DemandAt_CurrentPrice_IsTheForecastItself()
    {
        Assert.Equal(42f, PriceOptimizer.DemandAt(42f, 10m, 10m, -1.5));
    }

    // ---- the table of measured values ----

    [Fact]
    public void CategoryElasticities_UnknownCategory_UsesTheOverallValue()
    {
        var table = new CategoryElasticities(-0.96, new Dictionary<string, double> { ["toys"] = -1.2 });

        Assert.Equal(-1.2, table.For("toys"));
        Assert.Equal(-0.96, table.For("never_seen"));
    }

    [Theory]
    [InlineData(0d)]
    [InlineData(0.3d)]
    [InlineData(double.NaN)]
    public void CategoryElasticities_ValueThatIsNotNegative_FailsAtLoad(double bad)
    {
        Assert.Throws<InvalidOperationException>(() => new CategoryElasticities(bad, new Dictionary<string, double>()));
        Assert.Throws<InvalidOperationException>(() => new CategoryElasticities(-1, new Dictionary<string, double> { ["toys"] = bad }));
    }
}
