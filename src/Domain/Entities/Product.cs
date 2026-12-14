namespace PricePred.Domain.Entities;

public class Product
{
    public Guid Id { get; set; }

    /// <summary>Product identifier in Dynamics 365 Commerce.</summary>
    public string? ExternalId { get; set; }

    /// <summary>Inactive products are skipped by the nightly recalculation.</summary>
    public bool IsActive { get; set; } = true;

    public string Name { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;

    public decimal Cost { get; set; }
    public decimal MinPrice { get; set; }
    public decimal MaxPrice { get; set; }
    public decimal CurrentPrice { get; set; }

    /// <summary>Minimum allowed margin as a fraction of price, e.g. 0.15.</summary>
    public decimal MinMarginThreshold { get; set; }

    /// <summary>Maximum allowed single-step price change as a fraction, e.g. 0.10.</summary>
    public decimal MaxPriceChangePercent { get; set; }

    /// <summary>
    /// Set by an administrator while the product is in an emergency shortage, for example after a warehouse was destroyed.
    /// While set, the allowed single-step change doubles, the price ceiling becomes MaxPrice * <see cref="EmergencyCeilingMultiplier"/>,
    /// and the volume limit on raises is off: a higher price is meant to slow panic buying. The margin floor still applies.
    /// </summary>
    public bool IsEmergencyDeficit { get; set; }

    /// <summary>The price ceiling during an emergency deficit, as a multiple of <see cref="MaxPrice"/>; in [1, <see cref="MaxEmergencyCeilingMultiplier"/>].</summary>
    public decimal EmergencyCeilingMultiplier { get; set; } = DefaultEmergencyCeilingMultiplier;

    public const decimal DefaultEmergencyCeilingMultiplier = 1.5m;
    public const decimal MaxEmergencyCeilingMultiplier = 3m;

    /// <summary>
    /// Grows with every change of the rules above. Stops two administrators overwriting each other, and a price decision
    /// from being saved on rules that changed after its guardrail check.
    /// </summary>
    public int RulesVersion { get; set; } = 1;
}
