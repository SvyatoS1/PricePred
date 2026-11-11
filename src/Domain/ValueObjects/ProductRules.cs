using PricePred.Domain.Entities;

namespace PricePred.Domain.ValueObjects;

public enum RuleViolation
{
    CostNegative,
    MinPriceNotPositive,
    MaxPriceBelowMinPrice,
    MinMarginOutOfRange,
    MaxChangeOutOfRange,

    /// <summary>A money value above <see cref="ProductRules.MaxMoney"/>.</summary>
    AmountTooLarge,

    /// <summary>More decimals than the database keeps (4): the value would be silently rounded.</summary>
    TooManyDecimals,

    /// <summary>The emergency ceiling multiplier is outside [1, <see cref="Product.MaxEmergencyCeilingMultiplier"/>].</summary>
    EmergencyCeilingOutOfRange,
}

/// <summary>What an administrator sets for a product. The current price is not among them: only decisions and imports change it.</summary>
public sealed record ProductRules(
    decimal Cost, decimal MinPrice, decimal MaxPrice, decimal MinMarginThreshold, decimal MaxPriceChangePercent, bool IsActive,
    bool IsEmergencyDeficit = false, decimal EmergencyCeilingMultiplier = Product.DefaultEmergencyCeilingMultiplier)
{
    /// <summary>A sanity limit well inside the numeric(18,4) columns.</summary>
    public const decimal MaxMoney = 1_000_000_000m;

    public static ProductRules Of(Product product)
    {
        ArgumentNullException.ThrowIfNull(product);
        return new ProductRules(product.Cost, product.MinPrice, product.MaxPrice, product.MinMarginThreshold, product.MaxPriceChangePercent,
            product.IsActive, product.IsEmergencyDeficit, product.EmergencyCeilingMultiplier);
    }

    public void ApplyTo(Product product)
    {
        ArgumentNullException.ThrowIfNull(product);
        product.Cost = Cost;
        product.MinPrice = MinPrice;
        product.MaxPrice = MaxPrice;
        product.MinMarginThreshold = MinMarginThreshold;
        product.MaxPriceChangePercent = MaxPriceChangePercent;
        product.IsActive = IsActive;
        product.IsEmergencyDeficit = IsEmergencyDeficit;
        product.EmergencyCeilingMultiplier = EmergencyCeilingMultiplier;
    }

    /// <summary>Every rule that is wrong on its own, in form order. Mirrors the database check constraints on Products.</summary>
    public IReadOnlyList<RuleViolation> Validate()
    {
        var violations = new List<RuleViolation>();
        if (Cost < 0m) violations.Add(RuleViolation.CostNegative);
        if (MinPrice <= 0m) violations.Add(RuleViolation.MinPriceNotPositive);
        if (MaxPrice < MinPrice) violations.Add(RuleViolation.MaxPriceBelowMinPrice);
        if (MinMarginThreshold is < 0m or >= 1m) violations.Add(RuleViolation.MinMarginOutOfRange);
        if (MaxPriceChangePercent is <= 0m or > 1m) violations.Add(RuleViolation.MaxChangeOutOfRange);
        if (EmergencyCeilingMultiplier < 1m || EmergencyCeilingMultiplier > Product.MaxEmergencyCeilingMultiplier)
            violations.Add(RuleViolation.EmergencyCeilingOutOfRange);
        if (Cost > MaxMoney || MinPrice > MaxMoney || MaxPrice > MaxMoney) violations.Add(RuleViolation.AmountTooLarge);
        if (new[] { Cost, MinPrice, MaxPrice, MinMarginThreshold, MaxPriceChangePercent, EmergencyCeilingMultiplier }.Any(v => decimal.Round(v, 4) != v))
            violations.Add(RuleViolation.TooManyDecimals);
        return violations;
    }
}
