using PricePred.Application.Pricing;
using PricePred.Infrastructure.Ml;

namespace PricePred.Infrastructure.IntegrationTests;

public class ModelArtifactsLoaderTests
{
    [RequiresModelFact]
    public void Load_ReadsVersionSeasonalityAndCategoryEncoding()
    {
        var meta = ModelArtifactsLoader.Load(ModelFixture.ModelDirectory);

        Assert.StartsWith("rf-v", meta.ModelVersion);
        Assert.Equal(FeatureVector.Names, meta.FeatureNames);
        Assert.Equal(12, meta.SeasonalityByMonth.Count);
        Assert.Contains(FeatureVectorBuilder.UnknownCategory, meta.CategoryEncoding.Keys);
    }

    [RequiresModelFact]
    public void Load_EveryCategoryOfTheModelHasARealMeasuredElasticity()
    {
        var meta = ModelArtifactsLoader.Load(ModelFixture.ModelDirectory);

        Assert.InRange(meta.Elasticities.Overall, -3d, -0.2d);
        Assert.All(meta.CategoryEncoding.Keys, c => Assert.InRange(meta.Elasticities.For(c), -3d, -0.2d));
    }

    [Theory]
    [InlineData("")]                                                                      // an older model has none
    [InlineData(",\"price_elasticity\":{\"overall\":0.4,\"by_category\":{}}")]         // not a price response
    [InlineData(",\"price_elasticity\":{\"overall\":-1.0,\"by_category\":{\"a\":0.0}}")]
    public void Load_MissingOrNonsenseElasticity_FailsFast(string elasticity)
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var names = string.Join(",", FeatureVector.Names.Select(n => $"\"{n}\""));
            File.WriteAllText(Path.Combine(dir, ModelArtifactsLoader.MetaFileName),
                $$"""{"model_version":"rf-v3-x","feature_names":[{{names}}],"seasonality_by_month":{"1":1.0}{{elasticity}}}""");
            File.WriteAllText(Path.Combine(dir, ModelArtifactsLoader.CategoryEncodingFileName), """{"unknown":0}""");

            Assert.Throws<InvalidOperationException>(() => ModelArtifactsLoader.Load(dir));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Load_MissingDirectory_ThrowsFileNotFound()
    {
        Assert.Throws<FileNotFoundException>(() => ModelArtifactsLoader.Load(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString())));
    }

    [Fact]
    public void Load_FeatureOrderMismatch_FailsFast()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, ModelArtifactsLoader.MetaFileName), """
                {"model_version":"rf-v0-x","feature_names":["competitor_price","price","seasonality","stock_level","category_encoded"],
                 "seasonality_by_month":{"1":1.0}}
                """);
            File.WriteAllText(Path.Combine(dir, ModelArtifactsLoader.CategoryEncodingFileName), """{"unknown":0}""");

            Assert.Throws<InvalidOperationException>(() => ModelArtifactsLoader.Load(dir));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
