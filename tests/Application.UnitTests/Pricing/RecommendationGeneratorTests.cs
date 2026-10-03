using System.Text.Json;
using NSubstitute;
using PricePred.Application.Common.Interfaces;
using PricePred.Application.Common.Models;
using PricePred.Application.Pricing;
using PricePred.Domain.Entities;
using PricePred.Domain.Enums;

namespace PricePred.Application.UnitTests.Pricing;

public class RecommendationGeneratorTests
{
    private const string Version = "rf-v1-test";
    private static readonly DateOnly AsOf = new(2026, 3, 10);

    private readonly IDemandForecastService _forecast = Substitute.For<IDemandForecastService>();
    private readonly IShapProvider _shap = Substitute.For<IShapProvider>();
    private readonly List<float[]> _seenFeatures = new();

    private static Product Product(decimal cost = 5m, decimal current = 10m, decimal min = 5m, decimal max = 20m,
        decimal maxChange = 0.10m) => new()
    {
        Id = Guid.NewGuid(), ExternalId = "ext-1", Category = "toys",
        Cost = cost, CurrentPrice = current, MinPrice = min, MaxPrice = max,
        MinMarginThreshold = 0.15m, MaxPriceChangePercent = maxChange,
    };

    private RecommendationGenerator Sut()
    {
        // d(p) = 200 - 10p : unconstrained optimum sits near 12.5
        _forecast.PredictDemand(Arg.Any<float[]>()).Returns(call =>
        {
            var f = call.Arg<float[]>();
            lock (_seenFeatures) _seenFeatures.Add((float[])f.Clone());
            return 200f - 10f * f[0];
        });
        var builder = new FeatureVectorBuilder(
            Enumerable.Range(1, 12).ToDictionary(m => m, _ => 1.25f),
            new Dictionary<string, int> { ["toys"] = 7, ["unknown"] = 0 });
        return new RecommendationGenerator(new PriceOptimizer(1m), builder, _forecast, new PriceGuardrailService(), _shap, Version);
    }

    private static JsonElement Explanation(PriceRecommendation rec) => JsonDocument.Parse(rec.ShapValuesJson!).RootElement;

    [Fact]
    public void Generate_OptimumInsideTheCorridor_IsPendingReviewWithModelMetadata()
    {
        _shap.GetShapJson("ext-1").Returns("""{"price":0.1}""");
        var product = Product(current: 12m, maxChange: 0.25m); // corridor [9, 15]; optimum 12 is interior

        var rec = Sut().Generate(product, new ProductSignals(11m, 30f), AsOf);

        Assert.Equal(RecommendationStatus.PendingReview, rec.Status);
        Assert.Equal(12m, rec.RecommendedPrice);
        Assert.Equal(product.Id, rec.ProductId);
        Assert.Equal(Version, rec.ModelVersion);
        Assert.False(rec.IsConstraintBinding);
        Assert.Equal(0.1, Explanation(rec).GetProperty("shap").GetProperty("price").GetDouble());
    }

    [Fact]
    public void Generate_ModelWantsMoreThanPolicyAllows_RecommendsTheUpperBoundAndExplainsWhy()
    {
        var product = Product(current: 10m); // unconstrained optimum 12.5, +10% cap -> 11

        var rec = Sut().Generate(product, new ProductSignals(10m, 30f), AsOf);

        Assert.Equal(11m, rec.RecommendedPrice);
        Assert.Equal(RecommendationStatus.PendingReview, rec.Status); // the search respected the rules: nothing for the guardrail to fix
        Assert.Null(rec.GuardrailReason);
        Assert.True(rec.IsConstraintBinding);
        Assert.Equal(PriceBound.Upper, rec.ConstraintBound);

        var constraint = Explanation(rec).GetProperty("constraint");
        Assert.True(constraint.GetProperty("isBinding").GetBoolean());
        Assert.Equal("upper", constraint.GetProperty("bound").GetString());
        Assert.Equal(11m, constraint.GetProperty("upperBound").GetDecimal());
    }

    [Fact]
    public void Generate_SearchesOnlyInsideTheFeasibleCorridor()
    {
        var sut = Sut();

        sut.Generate(Product(current: 10m), new ProductSignals(10m, 30f), AsOf);

        Assert.All(_seenFeatures, f => Assert.InRange(f[FeatureVector.PriceIndex], 9f, 11f)); // not 5..20
    }

    [Fact]
    public void Generate_BuildsFeaturesInContractOrderFromSignalsAndDate()
    {
        Sut().Generate(Product(current: 12m), new ProductSignals(11.5m, 33f), AsOf);

        var f = _seenFeatures[0];
        Assert.Equal(11.5f, f[FeatureVector.CompetitorPriceIndex]);
        Assert.Equal(1.25f, f[FeatureVector.SeasonalityIndex]);
        Assert.Equal(33f, f[FeatureVector.StockLevelIndex]);
        Assert.Equal(7f, f[FeatureVector.CategoryIndex]);
    }

    [Fact]
    public void Generate_PassesTheHistoryFeaturesFromTheSignals()
    {
        Sut().Generate(Product(current: 12m), new ProductSignals(11m, 30f, HistoricalAvgPrice: 11.4m, HistoricalAvgDemand: 6.5f), AsOf);

        Assert.All(_seenFeatures, f =>
        {
            Assert.Equal(11.4f, f[FeatureVector.HistoricalAvgPriceIndex]);
            Assert.Equal(6.5f, f[FeatureVector.HistoricalAvgDemandIndex]);
        });
    }

    [Fact]
    public void Generate_HistoryFeatureStaysFixedWhileOnlyThePriceIsSwept()
    {
        Sut().Generate(Product(current: 12m), new ProductSignals(11m, 30f, 11.4m, 6.5f), AsOf);

        Assert.True(_seenFeatures.Select(f => f[FeatureVector.PriceIndex]).Distinct().Count() > 1);       // the price varies...
        Assert.Single(_seenFeatures.Select(f => f[FeatureVector.HistoricalAvgPriceIndex]).Distinct());    // ...history does not
    }

    [Fact]
    public void Generate_NoCompetitorData_FallsBackToOwnCurrentPrice()
    {
        Sut().Generate(Product(current: 12m), new ProductSignals(null, 10f), AsOf);

        Assert.Equal(12f, _seenFeatures[0][FeatureVector.CompetitorPriceIndex]);
    }

    [Fact]
    public void Generate_NoSalesHistory_UsesTheTrainingDefaults()
    {
        Sut().Generate(Product(current: 12m), new ProductSignals(null, 10f), AsOf);

        Assert.Equal(12f, _seenFeatures[0][FeatureVector.HistoricalAvgPriceIndex]); // own price
        Assert.Equal(1f, _seenFeatures[0][FeatureVector.HistoricalAvgDemandIndex]); // one unit per month
    }

    [Fact]
    public void Generate_InfeasibleConstraints_IsFlaggedAsConflictSoTheManagerCanSeeWhy()
    {
        // margin floor 12 / 0.85 = 14.12 exceeds the product's MaxPrice of 13: no price satisfies every rule
        var product = Product(cost: 12m, current: 12m, min: 10m, max: 13m);

        var rec = Sut().Generate(product, new ProductSignals(12m, 10f), AsOf);

        Assert.Equal(RecommendationStatus.SystemAdjusted, rec.Status);
        Assert.Equal(PriceGuardrailService.ConflictReason, rec.GuardrailReason);
        Assert.Equal(14.12m, rec.RecommendedPrice);
        Assert.Equal(200f - 10f * 14.12f, rec.PredictedDemand); // demand belongs to the price the recommendation carries
        Assert.False(Explanation(rec).GetProperty("constraint").GetProperty("isFeasible").GetBoolean());
    }

    [Fact]
    public void Generate_NoShapAvailable_StillCarriesTheConstraintDiagnostics()
    {
        _shap.GetShapJson(Arg.Any<string?>()).Returns((string?)null);

        var rec = Sut().Generate(Product(current: 10m), new ProductSignals(11m, 10f), AsOf);

        Assert.Equal(JsonValueKind.Null, Explanation(rec).GetProperty("shap").ValueKind);
        Assert.True(Explanation(rec).GetProperty("constraint").GetProperty("isBinding").GetBoolean());
    }

    [Fact]
    public void Generate_ForecastThrows_Propagates()
    {
        var sut = Sut();
        _forecast.PredictDemand(Arg.Any<float[]>()).Returns(_ => throw new InvalidOperationException("onnx down"));

        Assert.Throws<InvalidOperationException>(() => sut.Generate(Product(), new ProductSignals(10m, 5f), AsOf));
    }

    [Fact]
    public void Generate_NullArguments_Throw()
    {
        var sut = Sut();

        Assert.Throws<ArgumentNullException>(() => sut.Generate(null!, new ProductSignals(1m, 1f), AsOf));
        Assert.Throws<ArgumentNullException>(() => sut.Generate(Product(), null!, AsOf));
    }
}
