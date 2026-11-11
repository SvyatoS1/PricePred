using PricePred.Application.Common.Models;
using PricePred.Application.Pricing;
using PricePred.Domain.Entities;
using PricePred.Infrastructure.Ml;

namespace PricePred.Infrastructure.IntegrationTests;

public class OnnxDemandForecastServiceTests
{
    [RequiresModelFact]
    public void PredictDemand_MatchesPythonGoldenVectors()
    {
        using var sut = new OnnxDemandForecastService(ModelFixture.ModelPath);

        foreach (var golden in ModelFixture.LoadGoldenVectors())
        {
            var actual = sut.PredictDemand(golden.Features);
            Assert.Equal(golden.Expected, actual, precision: 3);
        }
    }

    [RequiresModelFact]
    public void PredictDemand_IsDeterministicAndNonNegative()
    {
        using var sut = new OnnxDemandForecastService(ModelFixture.ModelPath);
        var features = ModelFixture.LoadGoldenVectors()[0].Features;

        var first = sut.PredictDemand(features);

        Assert.Equal(first, sut.PredictDemand(features));
        Assert.True(first >= 0f);
    }

    [RequiresModelFact]
    public void PredictDemand_ParallelCallsMatchSequentialResults()
    {
        using var sut = new OnnxDemandForecastService(ModelFixture.ModelPath);
        var vectors = ModelFixture.LoadGoldenVectors().Select(g => g.Features).ToArray();
        var sequential = vectors.Select(sut.PredictDemand).ToArray();

        var parallel = new float[vectors.Length * 40];
        Parallel.For(0, parallel.Length, new ParallelOptions { MaxDegreeOfParallelism = 8 },
            i => parallel[i] = sut.PredictDemand(vectors[i % vectors.Length]));

        for (var i = 0; i < parallel.Length; i++) Assert.Equal(sequential[i % vectors.Length], parallel[i]);
    }

    [RequiresModelFact]
    public void PredictDemand_WrongFeatureCount_Throws()
    {
        using var sut = new OnnxDemandForecastService(ModelFixture.ModelPath);

        Assert.Throws<ArgumentException>(() => sut.PredictDemand(new float[] { 1f, 2f, 3f }));
        Assert.Throws<ArgumentException>(() => sut.PredictDemand(new float[13]));   // schema v3, before demand_last_7_days
        Assert.Throws<ArgumentNullException>(() => sut.PredictDemand(null!));
    }

    [RequiresModelFact]
    public void TheExportedModel_DeclaresAnInputAsWideAsTheFeatureContract()
    {
        using var session = new Microsoft.ML.OnnxRuntime.InferenceSession(ModelFixture.ModelPath);

        var input = Assert.Single(session.InputMetadata);
        Assert.Equal("float_input", input.Key);
        Assert.Equal(PricePred.Application.Pricing.FeatureVector.Length, input.Value.Dimensions[1]);
        Assert.Equal(14, input.Value.Dimensions[1]);
    }

    [Fact]
    public void Constructor_MissingModelFile_ThrowsFileNotFound()
    {
        Assert.Throws<FileNotFoundException>(() => new OnnxDemandForecastService(Path.Combine(Path.GetTempPath(), "nope.onnx")));
    }

    [RequiresModelFact]
    public void OptimizePrice_WithRealModel_ReturnsRecommendationInsideProductCorridor()
    {
        using var forecast = new OnnxDemandForecastService(ModelFixture.ModelPath);
        var metadata = ModelArtifactsLoader.Load(ModelFixture.ModelDirectory);
        var builder = new FeatureVectorBuilder(metadata.SeasonalityByMonth, metadata.CategoryEncoding);
        var product = new Product
        {
            Id = Guid.NewGuid(), Category = "health_beauty",
            Cost = 60m, MinPrice = 80m, MaxPrice = 125m, CurrentPrice = 100m,
            MinMarginThreshold = 0.15m, MaxPriceChangePercent = 0.10m,
        };
        var baseFeatures = builder.Build(product.CurrentPrice, 98m, new DateOnly(2018, 5, 1), stockLevel: 12, product.Category,
            historicalAvgPrice: 99m, historicalAvgDemand: 4.5f, new PastSales(5f, 4f, 3f, 4.5f, 8f, 1f));

        var rec = new PriceOptimizer(priceStep: 1m).OptimizePrice(product, baseFeatures, forecast, metadata.Elasticities.For(product.Category));

        Assert.InRange(rec.RecommendedPrice, product.MinPrice, product.MaxPrice);
        Assert.True(rec.PredictedDemand >= 0f);
        Assert.Equal(product.Id, rec.ProductId);
    }
}
