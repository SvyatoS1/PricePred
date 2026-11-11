using PricePred.Domain.ValueObjects;

namespace PricePred.Web.Dashboard;

/// <summary>
/// The rule editor's fields as typed: text, because people type "12,5" and half-finished numbers. Percent fields are shown as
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
    public string EmergencyCeiling { get; set; } = Uk.EditableMultiplier(Domain.Entities.Product.DefaultEmergencyCeilingMultiplier);

    public static ProductRulesForm From(ProductRules rules) => new()
    {
        Cost = Uk.EditableAmount(rules.Cost),
        MinPrice = Uk.EditableAmount(rules.MinPrice),
        MaxPrice = Uk.EditableAmount(rules.MaxPrice),
        MinMarginPercent = Uk.EditablePercent(rules.MinMarginThreshold),
        MaxChangePercent = Uk.EditablePercent(rules.MaxPriceChangePercent),
        IsActive = rules.IsActive,
        IsEmergencyDeficit = rules.IsEmergencyDeficit,
        EmergencyCeiling = Uk.EditableMultiplier(rules.EmergencyCeilingMultiplier),
    };

    /// <summary>The rules these fields describe, or null with an error for each field that is wrong (keyed by property name).</summary>
    public ProductRules? TryBuild(out IReadOnlyDictionary<string, string> errors)
    {
        var problems = new Dictionary<string, string>();

        decimal Read(string field, string text, string example)
        {
            if (PriceInput.TryParseNumber(text, out var value)) return value;
            problems[field] = string.IsNullOrWhiteSpace(text) ? "Заповніть це поле." : $"Вкажіть число, наприклад {example}.";
            return 0m;
        }

        var cost = Read(nameof(Cost), Cost, "59,90");
        var minPrice = Read(nameof(MinPrice), MinPrice, "79,90");
        var maxPrice = Read(nameof(MaxPrice), MaxPrice, "129,90");
        var marginPercent = Read(nameof(MinMarginPercent), MinMarginPercent, "15");
        var changePercent = Read(nameof(MaxChangePercent), MaxChangePercent, "10");
        var ceiling = Read(nameof(EmergencyCeiling), EmergencyCeiling, "1,5");
        errors = problems;
        if (problems.Count > 0) return null;

        var rules = new ProductRules(cost, minPrice, maxPrice, marginPercent / 100m, changePercent / 100m, IsActive, IsEmergencyDeficit, ceiling);
        foreach (var violation in rules.Validate())
        {
            switch (violation)
            {
                case RuleViolation.CostNegative:
                    problems[nameof(Cost)] = "Собівартість не може бути від'ємною.";
                    break;
                case RuleViolation.MinPriceNotPositive:
                    problems[nameof(MinPrice)] = "Мінімальна ціна має бути більшою за нуль.";
                    break;
                case RuleViolation.MaxPriceBelowMinPrice:
                    problems[nameof(MaxPrice)] = "Максимальна ціна не може бути меншою за мінімальну.";
                    break;
                case RuleViolation.MinMarginOutOfRange:
                    problems[nameof(MinMarginPercent)] = "Мінімальна маржа має бути від 0 до 99,99 %.";
                    break;
                case RuleViolation.MaxChangeOutOfRange:
                    problems[nameof(MaxChangePercent)] = "Максимальна зміна має бути більшою за 0 і не більшою за 100 %.";
                    break;
                case RuleViolation.AmountTooLarge:
                    if (cost > ProductRules.MaxMoney) problems.TryAdd(nameof(Cost), TooLarge);
                    if (minPrice > ProductRules.MaxMoney) problems.TryAdd(nameof(MinPrice), TooLarge);
                    if (maxPrice > ProductRules.MaxMoney) problems.TryAdd(nameof(MaxPrice), TooLarge);
                    break;
                case RuleViolation.TooManyDecimals:
                    TooPrecise(problems, nameof(Cost), cost, "Вкажіть не більше чотирьох знаків після коми.");
                    TooPrecise(problems, nameof(MinPrice), minPrice, "Вкажіть не більше чотирьох знаків після коми.");
                    TooPrecise(problems, nameof(MaxPrice), maxPrice, "Вкажіть не більше чотирьох знаків після коми.");
                    TooPrecise(problems, nameof(MinMarginPercent), marginPercent / 100m, "Вкажіть не більше двох знаків після коми.");
                    TooPrecise(problems, nameof(MaxChangePercent), changePercent / 100m, "Вкажіть не більше двох знаків після коми.");
                    TooPrecise(problems, nameof(EmergencyCeiling), ceiling, "Вкажіть не більше чотирьох знаків після коми.");
                    break;
                case RuleViolation.EmergencyCeilingOutOfRange:
                    problems[nameof(EmergencyCeiling)] =
                        $"Стеля має бути від 1 до {Uk.EditableMultiplier(Domain.Entities.Product.MaxEmergencyCeilingMultiplier)} максимальної ціни.";
                    break;
            }
        }
        return problems.Count > 0 ? null : rules;
    }

    private const string TooLarge = "Завелике значення.";

    private static void TooPrecise(Dictionary<string, string> problems, string field, decimal value, string message)
    {
        if (decimal.Round(value, 4) != value) problems.TryAdd(field, message);
    }
}
