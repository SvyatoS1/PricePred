namespace PricePred.Domain.ValueObjects;

/// <summary>Outcome of validating a proposed price against a product's business rules.</summary>
public sealed record GuardrailResult
{
    public decimal Price { get; }
    public bool IsAdjusted { get; }

    /// <summary>True when the product's rules cannot all be satisfied at once; the price then needs manual attention.</summary>
    public bool HasConflict { get; }

    public string? Reason { get; }

    private GuardrailResult(decimal price, bool isAdjusted, bool hasConflict, string? reason)
    {
        Price = price;
        IsAdjusted = isAdjusted;
        HasConflict = hasConflict;
        Reason = reason;
    }

    public static GuardrailResult Approved(decimal price) => new(price, false, false, null);

    public static GuardrailResult Adjusted(decimal price, string reason) => new(price, true, false, reason);

    /// <summary>The price is adjusted (so callers flag it SystemAdjusted) and the rules are mutually infeasible.</summary>
    public static GuardrailResult ConstraintsConflict(decimal fallbackPrice, string reason) =>
        new(fallbackPrice, true, true, reason);
}
