using System.Text.Json;

namespace PricePred.Infrastructure.IntegrationTests;

/// <summary>Locates the artifacts produced by ml/training (ml/models).</summary>
internal static class ModelFixture
{
    public static readonly string RepoRoot = FindRepoRoot();
    public static readonly string ModelDirectory = Path.Combine(RepoRoot, "ml", "models");
    public static readonly string ModelPath = Path.Combine(ModelDirectory, "demand_forecast_model.onnx");
    public static readonly string GoldenVectorsPath = Path.Combine(ModelDirectory, "golden_vectors.json");

    public static bool ModelAvailable =>
        File.Exists(ModelPath) && File.Exists(GoldenVectorsPath) &&
        File.Exists(Path.Combine(ModelDirectory, "model_meta.json")) &&
        File.Exists(Path.Combine(ModelDirectory, "category_encoding.json"));

    public static IReadOnlyList<GoldenVector> LoadGoldenVectors() =>
        JsonSerializer.Deserialize<List<GoldenVector>>(
            File.ReadAllText(GoldenVectorsPath),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "PricePred.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("PricePred.sln not found above the test binaries.");
    }

    internal sealed record GoldenVector(float[] Features, float Expected);
}

/// <summary>A fact that is skipped (with a reason) when ml/training has not produced the model yet.</summary>
internal sealed class RequiresModelFactAttribute : FactAttribute
{
    public RequiresModelFactAttribute()
    {
        if (!ModelFixture.ModelAvailable)
            Skip = "ML artifacts missing in ml/models. Run: cd ml/training && python -m pricepred_ml.train";
    }
}
