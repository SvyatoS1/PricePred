using System.Text.Json;
using PricePred.Domain.Enums;

namespace PricePred.Web.Dashboard;

/// <summary>One bar of the SHAP chart: how much a feature pushed the predicted demand up (+) or down (−).</summary>
public sealed record ShapBar(string Feature, string Label, double Value);

/// <param name="EmergencyDeficit">The product was in emergency-deficit mode when the price was chosen.</param>
public sealed record ConstraintInfo(
    bool IsBinding, PriceBound? Bound, decimal? LowerBound, decimal? UpperBound, bool IsFeasible, bool EmergencyDeficit = false);

/// <summary>Parsed view of the explanation document stored with a recommendation (see RecommendationExplanation).</summary>
public sealed record ExplanationView(IReadOnlyList<ShapBar> Shap, ConstraintInfo? Constraint)
{
    public static readonly ExplanationView Empty = new(Array.Empty<ShapBar>(), null);

    /// <summary>Tolerant by design: a missing or malformed document yields an empty view instead of breaking the page.</summary>
    public static ExplanationView Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Empty;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return Empty;

            var bars = new List<ShapBar>();
            if (doc.RootElement.TryGetProperty("shap", out var shap) && shap.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in shap.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.Number))
                    bars.Add(new ShapBar(p.Name, Uk.Feature(p.Name), p.Value.GetDouble()));
            }

            return new ExplanationView(bars.OrderByDescending(b => Math.Abs(b.Value)).ToList(), ParseConstraint(doc.RootElement));
        }
        catch (JsonException)
        {
            return Empty;
        }
    }

    private static ConstraintInfo? ParseConstraint(JsonElement root)
    {
        if (!root.TryGetProperty("constraint", out var c) || c.ValueKind != JsonValueKind.Object) return null;

        PriceBound? bound = c.TryGetProperty("bound", out var b) && b.ValueKind == JsonValueKind.String
            ? Enum.TryParse<PriceBound>(b.GetString(), ignoreCase: true, out var parsed) ? parsed : null
            : null;
        return new ConstraintInfo(
            c.TryGetProperty("isBinding", out var ib) && ib.ValueKind == JsonValueKind.True,
            bound,
            Decimal(c, "lowerBound"), Decimal(c, "upperBound"),
            !c.TryGetProperty("isFeasible", out var f) || f.ValueKind != JsonValueKind.False,
            c.TryGetProperty("emergencyDeficit", out var e) && e.ValueKind == JsonValueKind.True);
    }

    private static decimal? Decimal(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var d) ? d : null;
}
