using System.Text.Json;
using PricePred.Application.Common.Interfaces;

namespace PricePred.Infrastructure.Ml;

/// <summary>
/// Serves SHAP values pre-computed by ml/training (shap_precomputed.json). Loaded once; lookups are dictionary reads.
/// Expected shape: { "products": { "&lt;externalId&gt;": { "price": 0.1, ... } }, ... }
/// </summary>
public sealed class JsonShapProvider : IShapProvider
{
    public const string FileName = "shap_precomputed.json";

    private readonly IReadOnlyDictionary<string, string> _byProduct;

    public JsonShapProvider(IReadOnlyDictionary<string, string> byProduct) => _byProduct = byProduct;

    public static JsonShapProvider Empty { get; } = new(new Dictionary<string, string>());

    /// <summary>Returns an empty provider when the file does not exist (recommendations then simply carry no SHAP).</summary>
    public static JsonShapProvider Load(string modelDirectory)
    {
        var path = Path.Combine(modelDirectory, FileName);
        if (!File.Exists(path)) return Empty;

        using var document = JsonDocument.Parse(File.ReadAllText(path));
        if (!document.RootElement.TryGetProperty("products", out var products) || products.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException($"'{path}' has no 'products' object.");

        var map = new Dictionary<string, string>();
        foreach (var product in products.EnumerateObject()) map[product.Name] = product.Value.GetRawText();
        return new JsonShapProvider(map);
    }

    public int Count => _byProduct.Count;

    public string? GetShapJson(string? externalProductId) =>
        externalProductId is not null && _byProduct.TryGetValue(externalProductId, out var json) ? json : null;
}
