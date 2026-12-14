namespace PricePred.Application.Pricing;

/// <summary>
/// Price elasticity of demand per category, measured by ml/training (pricepred_ml/elasticity.py) from how each product's sales
/// reacted to its own price changes, and shipped with the model. Categories the model does not know use the overall value.
/// Every value is strictly negative: the optimizer's volume limit relies on it, so anything else fails at load.
/// </summary>
public sealed class CategoryElasticities
{
    private readonly IReadOnlyDictionary<string, double> _byCategory;

    public double Overall { get; }

    public CategoryElasticities(double overall, IReadOnlyDictionary<string, double> byCategory)
    {
        ArgumentNullException.ThrowIfNull(byCategory);
        EnsureNegative("overall", overall);
        foreach (var (category, value) in byCategory) EnsureNegative(category, value);
        Overall = overall;
        _byCategory = byCategory;
    }

    public double For(string category) => _byCategory.GetValueOrDefault(category, Overall);

    private static void EnsureNegative(string name, double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value) || value >= 0)
            throw new InvalidOperationException($"Elasticity for '{name}' must be a negative number, got {value}. Retrain the model.");
    }
}
