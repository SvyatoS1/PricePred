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

    /// <summary>The forest always forecasts 100 units; "toys" has the given elasticity, the volume limit is off unless asked for.</summary>
    private RecommendationGenerator Sut(double toys = -0.5, decimal maxVolumeLoss = 1m)
    {
        _forecast.PredictDemand(Arg.Any<float[]>()).Returns(call =>
        {
            lock (_seenFeatures) _seenFeatures.Add((float[])call.Arg<float[]>().Clone());
            return 100f;
        });
        var builder = new FeatureVectorBuilder(
            Enumerable.Range(1, 12).ToDictionary(m => m, _ => 1.25f),
            new Dictionary<string, int> { ["toys"] = 7, ["unknown"] = 0 });
        var elasticities = new CategoryElasticities(-3.0, new Dictionary<string, double> { ["toys"] = toys });
        return new RecommendationGenerator(new PriceOptimizer(1m, maxVolumeLoss), builder, _forecast, new PriceGuardrailService(), _shap, elasticities, Version);
    }

    private static JsonElement Explanation(PriceRecommendation rec) => JsonDocument.Parse(rec.ShapValuesJson!).RootElement;

    [Fact]
    public void Generate_OptimumInsideTheCorridor_IsPendingReviewWithModelMetadata()
    {
        _shap.GetShapJson("ext-1").Returns("""{"price":0.1}""");
        var product = Product(cost: 8m, current: 12m, maxChange: 0.25m); // corridor [9.41, 15]; best price 8 * 3/2 = 12 is interior

        var rec = Sut(toys: -3).Generate(product, new ProductSignals(11m, 30f), AsOf);

        Assert.Equal(RecommendationStatus.PendingReview, rec.Status);
        Assert.Equal(12m, rec.RecommendedPrice);
        Assert.Equal(100f, rec.PredictedDemand);
        Assert.Equal(-3m, rec.ElasticityCoefficient);
        Assert.Equal(product.Id, rec.ProductId);
        Assert.Equal(Version, rec.ModelVersion);
        Assert.False(rec.IsConstraintBinding);
        Assert.Equal(0.1, Explanation(rec).GetProperty("shap").GetProperty("price").GetDouble());
    }

    [Fact]
    public void Generate_ProfitWantsMoreThanPolicyAllows_RecommendsTheUpperBoundAndExplainsWhy()
    {
        var product = Product(current: 10m); // profit keeps rising with the price at this elasticity, +10% cap -> 11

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
    public void Generate_VolumeLimitBinds_KeepsTheStatusAndExplainsWhy()
    {
        var rec = Sut(toys: -1, maxVolumeLoss: 0.05m).Generate(Product(current: 10m), new ProductSignals(10m, 30f), AsOf);

        Assert.Equal(10.52m, rec.RecommendedPrice);     // 10 * 0.95^(1/-1), rounded down
        Assert.Equal(RecommendationStatus.PendingReview, rec.Status);
        Assert.Equal(PriceBound.VolumeCap, rec.ConstraintBound);

        var constraint = Explanation(rec).GetProperty("constraint");
        Assert.Equal("volumecap", constraint.GetProperty("bound").GetString());
        Assert.Equal(11m, constraint.GetProperty("upperBound").GetDecimal()); // the corridor itself is what it was
    }

    [Fact]
    public void Generate_UsesTheElasticityOfTheProductsCategory_OrTheOverallValue()
    {
        var known = Sut(toys: -1.25).Generate(Product(), new ProductSignals(10m, 30f), AsOf);
        var product = Product();
        product.Category = "never_seen";
        var unknown = Sut(toys: -1.25).Generate(product, new ProductSignals(10m, 30f), AsOf);

        Assert.Equal(-1.25m, known.ElasticityCoefficient);
        Assert.Equal(-3m, unknown.ElasticityCoefficient);
    }

    [Fact]
    public void Generate_AsksTheForestOnce_AtTheCurrentPrice()
    {
        Sut().Generate(Product(current: 10m), new ProductSignals(10m, 30f), AsOf);

        Assert.Equal(10f, Assert.Single(_seenFeatures)[FeatureVector.PriceIndex]);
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

        Assert.Equal(11.4f, _seenFeatures[0][FeatureVector.HistoricalAvgPriceIndex]);
        Assert.Equal(6.5f, _seenFeatures[0][FeatureVector.HistoricalAvgDemandIndex]);
    }

    [Fact]
    public void Generate_PassesThePastSalesFromTheSignals()
    {
        var past = new PastSales(1f, 2f, 3f, 4.5f, 9f, 0.5f, 2f);

        Sut().Generate(Product(current: 12m), new ProductSignals(11m, 30f, 11.4m, 6.5f, past), AsOf);

        Assert.Equal(new[] { 1f, 2f, 3f, 4.5f, 9f, 0.5f, 2f }, _seenFeatures[0].Skip(FeatureVector.DemandLag1Index));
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
        Assert.All(_seenFeatures[0].Skip(FeatureVector.DemandLag1Index), v => Assert.Equal(0f, v));
    }

    [Fact]
    public void Generate_InfeasibleConstraints_IsFlaggedAsConflictSoTheManagerCanSeeWhy()
    {
        // margin floor 12 / 0.85 = 14.12 exceeds the product's MaxPrice of 13: no price satisfies every rule
        var product = Product(cost: 12m, current: 12m, min: 10m, max: 13m);

        var rec = Sut(toys: -2).Generate(product, new ProductSignals(12m, 10f), AsOf);

        Assert.Equal(RecommendationStatus.SystemAdjusted, rec.Status);
        Assert.Equal(PriceGuardrailService.ConflictReason, rec.GuardrailReason);
        Assert.Equal(14.12m, rec.RecommendedPrice);
        Assert.Equal(100f * MathF.Pow(12f / 14.12f, 2f), rec.PredictedDemand, precision: 3); // demand belongs to the price the recommendation carries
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
