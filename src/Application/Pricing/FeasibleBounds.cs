namespace PricePred.Application.Pricing;

/// <summary>
/// The price interval allowed by ALL of a product's rules at once, rounded to the cent in the safe direction
/// (lower bound up, upper bound down). When the rules cannot all be satisfied, <see cref="IsFeasible"/> is false and
/// both bounds collapse to the minimum-margin price, which wins by policy.
/// </summary>
/// <param name="MarginFloor">Cost / (1 - MinMarginThreshold), unrounded.</param>
/// <param name="ChangeLower">previousPrice * (1 - max change), unrounded; the max change doubles during an emergency deficit.</param>
/// <param name="ChangeUpper">previousPrice * (1 + max change), unrounded.</param>
public readonly record struct FeasibleBounds(
    decimal Lower, decimal Upper, bool IsFeasible, decimal MarginFloor, decimal ChangeLower, decimal ChangeUpper);
