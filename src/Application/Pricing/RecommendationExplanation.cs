using System.Text.Json;
using System.Text.Json.Nodes;
using PricePred.Domain.Enums;

namespace PricePred.Application.Pricing;

/// <summary>
/// Builds the explanation document stored with every recommendation (column ShapValuesJson):
/// <code>{ "shap": { "price": 0.1, ... } | null,
///        "constraint": { "isBinding": true, "bound": "upper"|"lower"|"volumecap"|null, "lowerBound": 90.00, "upperBound": 110.00,
///                        "isFeasible": true, "emergencyDeficit": false } }</code>
/// "shap" holds the values pre-computed by ml/training (never recomputed here); "constraint" tells the dashboard whether
/// the price-change policy, not the model, decided the price ("the model would prefer a higher price, but ... limits it").
/// </summary>
public static class RecommendationExplanation
{
    /// <param name="emergencyDeficit">The product was flagged as an emergency deficit when the price was chosen.</param>
    public static string Build(string? shapJson, FeasibleBounds bounds, PriceBound? bindingBound, bool emergencyDeficit = false)
    {
        var root = new JsonObject
        {
            ["shap"] = ParseShap(shapJson),
            ["constraint"] = new JsonObject
            {
                ["isBinding"] = bindingBound is not null,
                ["bound"] = bindingBound?.ToString().ToLowerInvariant(),
                ["lowerBound"] = bounds.Lower,
                ["upperBound"] = bounds.Upper,
                ["isFeasible"] = bounds.IsFeasible,
                ["emergencyDeficit"] = emergencyDeficit,
            },
        };
        return root.ToJsonString();
    }

    private static JsonNode? ParseShap(string? shapJson)
    {
        if (string.IsNullOrWhiteSpace(shapJson)) return null;
        try
        {
            return JsonNode.Parse(shapJson) is JsonObject shap ? shap : null;
        }
        catch (JsonException)
        {
            return null; // a corrupt pre-computed entry must not fail the whole recommendation
        }
    }
}
