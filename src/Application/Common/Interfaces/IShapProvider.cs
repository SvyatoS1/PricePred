namespace PricePred.Application.Common.Interfaces;

/// <summary>Reads SHAP values that ml/training pre-computed. SHAP is never recomputed on the .NET side.</summary>
public interface IShapProvider
{
    /// <summary>JSON object of feature name → SHAP value for the product, or null when none was pre-computed.</summary>
    string? GetShapJson(string? externalProductId);
}
