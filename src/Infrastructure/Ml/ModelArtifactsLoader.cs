using System.Text.Json;
using System.Text.Json.Serialization;
using PricePred.Application.Pricing;

namespace PricePred.Infrastructure.Ml;

/// <summary>Reads model_meta.json and category_encoding.json written by ml/training next to the ONNX model.</summary>
public static class ModelArtifactsLoader
{
    public const string MetaFileName = "model_meta.json";
    public const string CategoryEncodingFileName = "category_encoding.json";

    public static ModelMetadata Load(string modelDirectory)
    {
        var meta = Deserialize<MetaFile>(Path.Combine(modelDirectory, MetaFileName));
        var categories = Deserialize<Dictionary<string, int>>(Path.Combine(modelDirectory, CategoryEncodingFileName));

        var seasonality = meta.SeasonalityByMonth.ToDictionary(kv => int.Parse(kv.Key, System.Globalization.CultureInfo.InvariantCulture), kv => (float)kv.Value);
        var feature = new ModelMetadata(meta.ModelVersion, meta.FeatureNames, seasonality, categories, NoElasticities);
        feature.EnsureCompatibleWithFeatureContract(); // first: a model from an older schema has no elasticities to read

        var measured = meta.PriceElasticity
            ?? throw new InvalidOperationException($"'{MetaFileName}' has no price_elasticity. Retrain the model.");
        var metadata = feature with { Elasticities = new CategoryElasticities(measured.Overall, measured.ByCategory) };
        return metadata;
    }

    private static readonly CategoryElasticities NoElasticities = new(-1d, new Dictionary<string, double>());

    private static T Deserialize<T>(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("Model artifact missing. Run ml/training.", path);
        return JsonSerializer.Deserialize<T>(File.ReadAllText(path))
            ?? throw new InvalidOperationException($"'{path}' is empty or invalid.");
    }

    private sealed record MetaFile(
        [property: JsonPropertyName("model_version")] string ModelVersion,
        [property: JsonPropertyName("feature_names")] List<string> FeatureNames,
        [property: JsonPropertyName("seasonality_by_month")] Dictionary<string, double> SeasonalityByMonth,
        [property: JsonPropertyName("price_elasticity")] ElasticityFile? PriceElasticity);

    private sealed record ElasticityFile(
        [property: JsonPropertyName("overall")] double Overall,
        [property: JsonPropertyName("by_category")] Dictionary<string, double> ByCategory);
}
