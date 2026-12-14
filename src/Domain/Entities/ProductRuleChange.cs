using PricePred.Domain.ValueObjects;

namespace PricePred.Domain.Entities;

/// <summary>
/// One administrator's change of a product's pricing rules: the rules decide which prices are allowed, so who changed them,
/// when and from what is kept for good. Append-only, like the price audit log.
/// </summary>
public class ProductRuleChange
{
    public long Id { get; set; }
    public Guid ProductId { get; set; }
    public Guid UserId { get; set; }
    public DateTime ChangedAt { get; set; }

    public decimal OldCost { get; set; }
    public decimal NewCost { get; set; }
    public decimal OldMinPrice { get; set; }
    public decimal NewMinPrice { get; set; }
    public decimal OldMaxPrice { get; set; }
    public decimal NewMaxPrice { get; set; }
    public decimal OldMinMarginThreshold { get; set; }
    public decimal NewMinMarginThreshold { get; set; }
    public decimal OldMaxPriceChangePercent { get; set; }
    public decimal NewMaxPriceChangePercent { get; set; }
    public bool OldIsActive { get; set; }
    public bool NewIsActive { get; set; }
    public bool OldIsEmergencyDeficit { get; set; }
    public bool NewIsEmergencyDeficit { get; set; }
    public decimal OldEmergencyCeilingMultiplier { get; set; } = Product.DefaultEmergencyCeilingMultiplier;
    public decimal NewEmergencyCeilingMultiplier { get; set; } = Product.DefaultEmergencyCeilingMultiplier;

    public static ProductRuleChange Between(Guid productId, Guid userId, DateTime changedAt, ProductRules before, ProductRules after) => new()
    {
        ProductId = productId, UserId = userId, ChangedAt = changedAt,
        OldCost = before.Cost, NewCost = after.Cost,
        OldMinPrice = before.MinPrice, NewMinPrice = after.MinPrice,
        OldMaxPrice = before.MaxPrice, NewMaxPrice = after.MaxPrice,
        OldMinMarginThreshold = before.MinMarginThreshold, NewMinMarginThreshold = after.MinMarginThreshold,
        OldMaxPriceChangePercent = before.MaxPriceChangePercent, NewMaxPriceChangePercent = after.MaxPriceChangePercent,
        OldIsActive = before.IsActive, NewIsActive = after.IsActive,
        OldIsEmergencyDeficit = before.IsEmergencyDeficit, NewIsEmergencyDeficit = after.IsEmergencyDeficit,
        OldEmergencyCeilingMultiplier = before.EmergencyCeilingMultiplier, NewEmergencyCeilingMultiplier = after.EmergencyCeilingMultiplier,
    };

    public ProductRules Before => new(OldCost, OldMinPrice, OldMaxPrice, OldMinMarginThreshold, OldMaxPriceChangePercent, OldIsActive,
        OldIsEmergencyDeficit, OldEmergencyCeilingMultiplier);

    public ProductRules After => new(NewCost, NewMinPrice, NewMaxPrice, NewMinMarginThreshold, NewMaxPriceChangePercent, NewIsActive,
        NewIsEmergencyDeficit, NewEmergencyCeilingMultiplier);
}
