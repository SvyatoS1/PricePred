using PricePred.Application.Common.Interfaces;
using PricePred.Domain.Entities;
using PricePred.Domain.ValueObjects;

namespace PricePred.Application.Pricing;

/// <summary>
/// Clamps any proposed price (model output or manual entry) into the interval allowed by ALL of the product's rules:
/// minimum margin, maximum single-step change, and the product's own price corridor. The interval itself is computed by
/// <see cref="ComputeFeasibleBounds"/>, which the price search shares, so the two can never disagree. If the rules are
/// mutually infeasible the margin floor wins and the result is flagged as a conflict.
/// <para>
/// During an emergency deficit (<see cref="Product.IsEmergencyDeficit"/>) the maximum change doubles and the ceiling becomes
/// MaxPrice * EmergencyCeilingMultiplier. Every price is still checked, and the margin floor and MinPrice are unchanged.
/// </para>
/// </summary>
public sealed class PriceGuardrailService : IPriceGuardrailService
{
    public const string MinMarginReason = "Minimum margin violated";
    public const string MaxChangeReason = "Max price change exceeded";
    public const string PriceRangeReason = "Price outside allowed range";
    public const string ConflictReason = "Constraints conflict: minimum margin, max price change and price range cannot all be satisfied";

    /// <summary>How much the allowed single-step change grows during an emergency deficit.</summary>
    public const decimal EmergencyChangeFactor = 2m;

    /// <summary>The largest single-step change the product's rules allow right now.</summary>
    public static decimal EffectiveMaxChange(Product product) =>
        product.IsEmergencyDeficit ? product.MaxPriceChangePercent * EmergencyChangeFactor : product.MaxPriceChangePercent;

    /// <summary>The highest price the product's rules allow right now: MaxPrice, or the emergency ceiling during a deficit.</summary>
    public static decimal EffectiveMaxPrice(Product product) =>
        product.IsEmergencyDeficit ? product.MaxPrice * product.EmergencyCeilingMultiplier : product.MaxPrice;

    /// <summary>The single definition of the feasible price corridor for a product, given the price it is changing from.</summary>
    public static FeasibleBounds ComputeFeasibleBounds(Product product, decimal previousPrice)
    {
        ArgumentNullException.ThrowIfNull(product);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(previousPrice, 0m);
        if (product.MinMarginThreshold is < 0m or >= 1m)
            throw new ArgumentException("MinMarginThreshold must be in [0, 1).", nameof(product));
        if (product.MaxPriceChangePercent < 0m)
            throw new ArgumentException("MaxPriceChangePercent must not be negative.", nameof(product));
        if (product.IsEmergencyDeficit && product.EmergencyCeilingMultiplier < 1m)
            throw new ArgumentException("EmergencyCeilingMultiplier must be at least 1.", nameof(product));

        decimal maxChange = EffectiveMaxChange(product);
        decimal marginFloor = product.Cost / (1 - product.MinMarginThreshold);
        decimal changeLower = previousPrice * (1 - maxChange);
        decimal changeUpper = previousPrice * (1 + maxChange);

        decimal lower = CeilToCents(Math.Max(Math.Max(marginFloor, changeLower), product.MinPrice));
        decimal upper = FloorToCents(Math.Min(changeUpper, EffectiveMaxPrice(product)));

        if (lower > upper)
        {
            var fallback = CeilToCents(marginFloor);
            return new FeasibleBounds(fallback, fallback, false, marginFloor, changeLower, changeUpper);
        }
        return new FeasibleBounds(lower, upper, true, marginFloor, changeLower, changeUpper);
    }

    public GuardrailResult Validate(Product product, decimal proposedPrice, decimal previousPrice)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(proposedPrice, 0m);
        var bounds = ComputeFeasibleBounds(product, previousPrice);

        if (!bounds.IsFeasible)
            return GuardrailResult.ConstraintsConflict(bounds.Lower, ConflictReason);

        decimal proposed = RoundToCents(proposedPrice);
        decimal clamped = Math.Clamp(proposed, bounds.Lower, bounds.Upper);
        if (clamped == proposed) return GuardrailResult.Approved(clamped);

        var reasons = new List<string>(3);
        if (proposed < bounds.MarginFloor) reasons.Add(MinMarginReason);
        if (proposed < bounds.ChangeLower || proposed > bounds.ChangeUpper) reasons.Add(MaxChangeReason);
        if (proposed < product.MinPrice || proposed > EffectiveMaxPrice(product)) reasons.Add(PriceRangeReason);
        return GuardrailResult.Adjusted(clamped, string.Join("; ", reasons));
    }

    private static decimal RoundToCents(decimal value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);
    private static decimal CeilToCents(decimal value) => Math.Ceiling(value * 100m) / 100m;
    private static decimal FloorToCents(decimal value) => Math.Floor(value * 100m) / 100m;
}
