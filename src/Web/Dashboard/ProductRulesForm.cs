using PricePred.Domain.ValueObjects;

namespace PricePred.Web.Dashboard;

/// <summary>
/// The rule editor's fields as typed: text, because people type "12.5" and half-finished numbers. Percent fields are shown as
/// percents and stored as fractions. Gives instant per-field feedback; the server repeats the rules authoritatively
/// (UpdateProductRulesUseCase and the database's check constraints).
/// </summary>
public sealed class ProductRulesForm
{
    public string Cost { get; set; } = "";
    public string MinPrice { get; set; } = "";
    public string MaxPrice { get; set; } = "";
    public string MinMarginPercent { get; set; } = "";
    public string MaxChangePercent { get; set; } = "";
    public bool IsActive { get; set; } = true;
    public bool IsEmergencyDeficit { get; set; }
    public string EmergencyCeiling { get; set; } = Ui.EditableMultiplier(Domain.Entities.Product.DefaultEmergencyCeilingMultiplier);

    public static ProductRulesForm From(ProductRules rules) => new()
    {
        Cost = Ui.EditableAmount(rules.Cost),
        MinPrice = Ui.EditableAmount(rules.MinPrice),
        MaxPrice = Ui.EditableAmount(rules.MaxPrice),
        MinMarginPercent = Ui.EditablePercent(rules.MinMarginThreshold),
        MaxChangePercent = Ui.EditablePercent(rules.MaxPriceChangePercent),
        IsActive = rules.IsActive,
        IsEmergencyDeficit = rules.IsEmergencyDeficit,
        EmergencyCeiling = Ui.EditableMultiplier(rules.EmergencyCeilingMultiplier),
    };

    /// <summary>The rules these fields describe, or null with an error for each field that is wrong (keyed by property name).</summary>
    public ProductRules? TryBuild(out IReadOnlyDictionary<string, string> errors)
    {
        var problems = new Dictionary<string, string>();

        decimal Read(string field, string text, string example)
        {
            if (PriceInput.TryParseNumber(text, out var value)) return value;
            problems[field] = string.IsNullOrWhiteSpace(text) ? "Fill in this field." : $"Enter a number, for example {example}.";
            return 0m;
        }

        var cost = Read(nameof(Cost), Cost, "59.90");
        var minPrice = Read(nameof(MinPrice), MinPrice, "79.90");
        var maxPrice = Read(nameof(MaxPrice), MaxPrice, "129.90");
        var marginPercent = Read(nameof(MinMarginPercent), MinMarginPercent, "15");
        var changePercent = Read(nameof(MaxChangePercent), MaxChangePercent, "10");
        var ceiling = Read(nameof(EmergencyCeiling), EmergencyCeiling, "1.5");
        errors = problems;
        if (problems.Count > 0) return null;

        var rules = new ProductRules(cost, minPrice, maxPrice, marginPercent / 100m, changePercent / 100m, IsActive, IsEmergencyDeficit, ceiling);
        foreach (var violation in rules.Validate())
        {
            switch (violation)
            {
                case RuleViolation.CostNegative:
                    problems[nameof(Cost)] = "The cost cannot be negative.";
                    break;
                case RuleViolation.MinPriceNotPositive:
                    problems[nameof(MinPrice)] = "The minimum price must be greater than zero.";
                    break;
                case RuleViolation.MaxPriceBelowMinPrice:
                    problems[nameof(MaxPrice)] = "The maximum price cannot be lower than the minimum price.";
                    break;
                case RuleViolation.MinMarginOutOfRange:
                    problems[nameof(MinMarginPercent)] = "The minimum margin must be between 0 and 99.99%.";
                    break;
                case RuleViolation.MaxChangeOutOfRange:
                    problems[nameof(MaxChangePercent)] = "The maximum change must be greater than 0 and at most 100%.";
                    break;
                case RuleViolation.AmountTooLarge:
                    if (cost > ProductRules.MaxMoney) problems.TryAdd(nameof(Cost), TooLarge);
                    if (minPrice > ProductRules.MaxMoney) problems.TryAdd(nameof(MinPrice), TooLarge);
                    if (maxPrice > ProductRules.MaxMoney) problems.TryAdd(nameof(MaxPrice), TooLarge);
                    break;
                case RuleViolation.TooManyDecimals:
                    TooPrecise(problems, nameof(Cost), cost, "Use at most four decimal places.");
                    TooPrecise(problems, nameof(MinPrice), minPrice, "Use at most four decimal places.");
                    TooPrecise(problems, nameof(MaxPrice), maxPrice, "Use at most four decimal places.");
                    TooPrecise(problems, nameof(MinMarginPercent), marginPercent / 100m, "Use at most two decimal places.");
                    TooPrecise(problems, nameof(MaxChangePercent), changePercent / 100m, "Use at most two decimal places.");
                    TooPrecise(problems, nameof(EmergencyCeiling), ceiling, "Use at most four decimal places.");
                    break;
                case RuleViolation.EmergencyCeilingOutOfRange:
                    problems[nameof(EmergencyCeiling)] =
                        $"The ceiling must be between 1 and {Ui.EditableMultiplier(Domain.Entities.Product.MaxEmergencyCeilingMultiplier)} times the maximum price.";
                    break;
            }
        }
        return problems.Count > 0 ? null : rules;
    }

    private const string TooLarge = "The value is too large.";

    private static void TooPrecise(Dictionary<string, string> problems, string field, decimal value, string message)
    {
        if (decimal.Round(value, 4) != value) problems.TryAdd(field, message);
    }
}
