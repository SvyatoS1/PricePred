using NSubstitute;
using PricePred.Application.Common.Interfaces;
using PricePred.Application.Pricing;
using PricePred.Domain.Entities;
using PricePred.Domain.Enums;

namespace PricePred.Application.UnitTests.Pricing;

public class PriceOptimizerTests
{
    private static readonly float[] BaseFeatures = { 0f, 9.5f, 1.1f, 40f, 3f };

    /// <summary>Wide rules by default (no margin floor, +/-50% band) so tests control the corridor explicitly.</summary>
    private static Product Product(decimal current = 10m, decimal min = 5m, decimal max = 20m, decimal cost = 5m,
        decimal maxChange = 0.5m, decimal minMargin = 0m) => new()
    {
        Id = Guid.NewGuid(), Cost = cost, MinPrice = min, MaxPrice = max, CurrentPrice = current,
        MinMarginThreshold = minMargin, MaxPriceChangePercent = maxChange,
    };

    /// <summary>Linear demand d(p) = 200 - 10p; profit (p-5)(200-10p) peaks at 12.5.</summary>
    private static IDemandForecastService LinearDemand(List<float>? seenPrices = null)
    {
        var service = Substitute.For<IDemandForecastService>();
        service.PredictDemand(Arg.Any<float[]>()).Returns(call =>
        {
            var price = call.Arg<float[]>()[0];
            if (seenPrices is not null) lock (seenPrices) seenPrices.Add(price);
            return 200f - 10f * price;
        });
        return service;
    }

    private static List<(decimal Price, float Demand)> Curve(params (decimal, float)[] points) => points.ToList();

    // ---- CalculateElasticity: known input/output pairs ----

    [Fact]
    public void CalculateElasticity_StandardCase_ReturnsPercentDemandChangeOverPercentPriceChange()
    {
        var e = new PriceOptimizer(1m).CalculateElasticity(Curve((10m, 100f), (11m, 90f)), currentPrice: 10m);

        Assert.Equal(-1.0m, e); // -10% demand for +10% price
    }

    [Fact]
    public void CalculateElasticity_ElasticDemand_ReturnsMagnitudeAboveOne()
    {
        var e = new PriceOptimizer(1m).CalculateElasticity(Curve((10m, 100f), (11m, 70f)), currentPrice: 10m);

        Assert.Equal(-3.0m, e, precision: 6);
    }

    [Fact]
    public void CalculateElasticity_UsesTheActualGapToTheNextPoint_NotTheNominalStep()
    {
        // grid points need not be a full step apart (the corridor's upper bound is appended): 10 -> 10.5 is +5%
        var e = new PriceOptimizer(1m).CalculateElasticity(Curve((10m, 100f), (10.5m, 95f)), currentPrice: 10m);

        Assert.Equal(-1.0m, e, precision: 6);
    }

    [Fact]
    public void CalculateElasticity_CurrentPriceBetweenGridPoints_UsesNearestPoint()
    {
        var e = new PriceOptimizer(1m).CalculateElasticity(Curve((10m, 100f), (11m, 90f), (12m, 50f)), currentPrice: 10.4m);

        Assert.Equal(-1.0m, e);
    }

    [Fact]
    public void CalculateElasticity_CurrentPriceAtLastGridPoint_ReturnsZero()
    {
        Assert.Equal(0m, new PriceOptimizer(1m).CalculateElasticity(Curve((10m, 100f), (11m, 90f)), currentPrice: 11m));
    }

    [Fact]
    public void CalculateElasticity_BaseDemandZero_ReturnsZeroInsteadOfDividingByZero()
    {
        Assert.Equal(0m, new PriceOptimizer(1m).CalculateElasticity(Curve((10m, 0f), (11m, 5f)), currentPrice: 10m));
    }

    [Fact]
    public void CalculateElasticity_EmptyCurve_ReturnsZero()
    {
        Assert.Equal(0m, new PriceOptimizer(1m).CalculateElasticity(Curve(), currentPrice: 10m));
    }

    // ---- OptimizePrice: search happens INSIDE the feasible bounds ----

    [Fact]
    public void OptimizePrice_LinearDemand_PicksProfitMaximizingGridPoint()
    {
        // bounds [5, 15]; profit(12) = profit(13) = 560 -> first wins
        var rec = new PriceOptimizer(1m).OptimizePrice(Product(), BaseFeatures, LinearDemand());

        Assert.Equal(12m, rec.RecommendedPrice);
        Assert.Equal(80f, rec.PredictedDemand);
    }

    [Fact]
    public void OptimizePrice_EvaluatesExactlyThePointsInsideTheFeasibleBounds()
    {
        var seen = new List<float>();

        new PriceOptimizer(1m).OptimizePrice(Product(), BaseFeatures, LinearDemand(seen));

        Assert.Equal(Enumerable.Range(5, 11).Select(p => (float)p), seen.Order()); // 5..15, NOT 5..20
    }

    [Fact]
    public void OptimizePrice_NeverEvaluatesOutsideTheBounds_EvenWhenTheCorridorIsWider()
    {
        var seen = new List<float>();
        var product = Product(current: 100m, min: 50m, max: 200m, cost: 40m, maxChange: 0.1m);

        new PriceOptimizer(1m).OptimizePrice(product, BaseFeatures, LinearDemand(seen));

        Assert.All(seen, p => Assert.InRange(p, 90f, 110f));
    }

    [Fact]
    public void OptimizePrice_UpperBoundIsAlwaysOnTheGrid_EvenWhenNotAMultipleOfTheStep()
    {
        var seen = new List<float>();

        new PriceOptimizer(0.7m).OptimizePrice(Product(current: 10m, maxChange: 0.1m, minMargin: 0m), BaseFeatures, LinearDemand(seen));

        Assert.Contains(9f, seen);   // lower bound
        Assert.Contains(11f, seen);  // upper bound, 9 + k*0.7 never lands on it
        Assert.Contains(10f, seen);  // current price
    }

    [Fact]
    public void OptimizePrice_InteriorOptimum_IsNotConstraintBinding()
    {
        var rec = new PriceOptimizer(1m).OptimizePrice(Product(), BaseFeatures, LinearDemand());

        Assert.False(rec.IsConstraintBinding);
        Assert.Null(rec.ConstraintBound);
    }

    [Fact]
    public void OptimizePrice_ModelWantsMoreThanTheChangeCapAllows_FlagsUpperBoundBinding()
    {
        // unconstrained optimum 12.5, but +10% from 10 caps the search at 11
        var rec = new PriceOptimizer(1m).OptimizePrice(Product(current: 10m, maxChange: 0.1m), BaseFeatures, LinearDemand());

        Assert.Equal(11m, rec.RecommendedPrice);
        Assert.True(rec.IsConstraintBinding);
        Assert.Equal(PriceBound.Upper, rec.ConstraintBound);
    }

    [Fact]
    public void OptimizePrice_ModelWantsLessThanTheFloorAllows_FlagsLowerBoundBinding()
    {
        // d = 1e4 / p^3 -> profit (p-5)*d peaks at 7.5, below the band [9, 11]
        var service = Substitute.For<IDemandForecastService>();
        service.PredictDemand(Arg.Any<float[]>()).Returns(call => 10_000f / MathF.Pow(call.Arg<float[]>()[0], 3));

        var rec = new PriceOptimizer(1m).OptimizePrice(Product(current: 10m, maxChange: 0.1m), BaseFeatures, service);

        Assert.Equal(9m, rec.RecommendedPrice);
        Assert.Equal(PriceBound.Lower, rec.ConstraintBound);
        Assert.True(rec.IsConstraintBinding);
    }

    [Fact]
    public void OptimizePrice_ProductCorridorIsTheBindingRule_AlsoCountsAsBinding()
    {
        var rec = new PriceOptimizer(1m).OptimizePrice(Product(current: 10m, max: 12m, maxChange: 0.5m), BaseFeatures, LinearDemand());

        Assert.Equal(12m, rec.RecommendedPrice); // optimum 12.5 > MaxPrice 12 (the change cap would allow 15)
        Assert.Equal(PriceBound.Upper, rec.ConstraintBound);
    }

    [Fact]
    public void OptimizePrice_InfeasibleRules_EvaluatesOnlyTheFallbackAndFlagsConflictAsBinding()
    {
        var seen = new List<float>();
        // margin floor 95 / 0.85 = 111.77 cannot be met within +10% of 100
        var product = Product(current: 100m, min: 80m, max: 130m, cost: 95m, maxChange: 0.1m, minMargin: 0.15m);

        var rec = new PriceOptimizer(1m).OptimizePrice(product, BaseFeatures, LinearDemand(seen));

        Assert.Equal(111.77m, rec.RecommendedPrice);
        Assert.True(rec.IsConstraintBinding);
        Assert.Equal(PriceBound.Lower, rec.ConstraintBound);
        Assert.All(seen, p => Assert.Equal(111.77f, p));
    }

    [Fact]
    public void OptimizePrice_ComputesElasticityAtTheCurrentPrice()
    {
        // d(10) = 100, next grid point 11 -> d = 90 -> -1.0
        var rec = new PriceOptimizer(1m).OptimizePrice(Product(current: 10m), BaseFeatures, LinearDemand());

        Assert.Equal(-1.0m, rec.ElasticityCoefficient, precision: 6);
    }

    [Fact]
    public void OptimizePrice_CurrentPriceOffTheStepGrid_IsStillMeasuredExactly()
    {
        // grid from lower 5.00 in steps of 0.7 never hits 10.00; the current price is added explicitly
        var seen = new List<float>();

        new PriceOptimizer(0.7m).OptimizePrice(Product(current: 10m), BaseFeatures, LinearDemand(seen));

        Assert.Contains(10f, seen);
    }

    [Fact]
    public void OptimizePrice_RecordsTheCurrentPriceItWasCalculatedFrom_AsTheBasePrice()
    {
        var rec = new PriceOptimizer(1m).OptimizePrice(Product(current: 10m), BaseFeatures, LinearDemand());

        Assert.Equal(10m, rec.BasePrice);
    }

    [Fact]
    public void OptimizePrice_ReturnsPendingReviewRecommendationForProduct()
    {
        var product = Product();
        var rec = new PriceOptimizer(1m).OptimizePrice(product, BaseFeatures, LinearDemand());

        Assert.Equal(product.Id, rec.ProductId);
        Assert.Equal(RecommendationStatus.PendingReview, rec.Status);
    }

    [Fact]
    public void OptimizePrice_ReplacesOnlyThePriceFeature_AndDoesNotMutateBaseFeatures()
    {
        var seen = new List<float[]>();
        var service = Substitute.For<IDemandForecastService>();
        service.PredictDemand(Arg.Any<float[]>()).Returns(call => { seen.Add((float[])call.Arg<float[]>().Clone()); return 50f; });
        var baseline = (float[])BaseFeatures.Clone();

        new PriceOptimizer(5m).OptimizePrice(Product(min: 5m, max: 15m, maxChange: 0.5m), BaseFeatures, service);

        Assert.Equal(baseline, BaseFeatures);
        Assert.Equal(new[] { 5f, 10f, 15f }, seen.Select(f => f[0]));
        Assert.All(seen, f => Assert.Equal(baseline.Skip(1), f.Skip(1)));
    }

    [Fact]
    public void OptimizePrice_ConstantDemand_PicksTheUpperBound()
    {
        var service = Substitute.For<IDemandForecastService>();
        service.PredictDemand(Arg.Any<float[]>()).Returns(30f);

        var rec = new PriceOptimizer(1m).OptimizePrice(Product(), BaseFeatures, service);

        Assert.Equal(15m, rec.RecommendedPrice);
        Assert.Equal(PriceBound.Upper, rec.ConstraintBound);
    }

    [Fact]
    public void OptimizePrice_ZeroDemandEverywhere_FallsBackToTheLowerBound()
    {
        var service = Substitute.For<IDemandForecastService>();
        service.PredictDemand(Arg.Any<float[]>()).Returns(0f);

        var rec = new PriceOptimizer(1m).OptimizePrice(Product(), BaseFeatures, service);

        Assert.Equal(5m, rec.RecommendedPrice);
        Assert.Equal(0m, rec.ElasticityCoefficient);
    }

    [Fact]
    public void OptimizePrice_ForecastServiceThrows_PropagatesSoCallerCanFallBack()
    {
        var service = Substitute.For<IDemandForecastService>();
        service.PredictDemand(Arg.Any<float[]>()).Returns(_ => throw new InvalidOperationException("onnx failure"));

        Assert.Throws<InvalidOperationException>(() => new PriceOptimizer(1m).OptimizePrice(Product(), BaseFeatures, service));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Constructor_NonPositivePriceStep_Throws(double step)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new PriceOptimizer((decimal)step));
    }

    [Fact]
    public void OptimizePrice_EmptyFeatureVector_Throws()
    {
        Assert.Throws<ArgumentException>(() => new PriceOptimizer(1m).OptimizePrice(Product(), Array.Empty<float>(), LinearDemand()));
    }
}
