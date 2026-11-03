using PricePred.Domain.Entities;
using PricePred.Domain.ValueObjects;

namespace PricePred.Application.Common.Interfaces;

public interface IProductRepository
{
    /// <summary>Products included in the nightly recalculation (<see cref="Product.IsActive"/>).</summary>
    Task<IReadOnlyList<Product>> GetActiveProductsAsync(CancellationToken ct = default);

    Task<Product?> GetByIdAsync(Guid productId, CancellationToken ct = default);

    /// <summary>
    /// Every product linked to Dynamics 365 (ExternalId set) with its current price, active or not: the price import keeps
    /// all of them current.
    /// </summary>
    Task<IReadOnlyList<LinkedProductPrice>> GetLinkedPricesAsync(CancellationToken ct = default);

    /// <summary>
    /// Applies a price read from Dynamics 365 together with its audit row, atomically, and only when it is safe: the product
    /// still has <see cref="ExternalPriceChange.ExpectedCurrentPrice"/> (nobody changed it meanwhile), and no newer local
    /// price is on its way to Dynamics 365 (no Pending/Failed push, no push delivered after
    /// <see cref="ExternalPriceChange.RecentDeliveryCutoff"/>). Returns false when it was skipped.
    /// </summary>
    Task<bool> TryApplyExternalPriceAsync(ExternalPriceChange change, CancellationToken ct = default);

    /// <summary>
    /// Replaces the product's rules and appends the <see cref="ProductRuleChange"/>, atomically, only while the rules are still
    /// at <see cref="ProductRulesUpdate.ExpectedRulesVersion"/>. Returns the new version, or null when someone got there first.
    /// </summary>
    Task<int?> TryUpdateRulesAsync(ProductRulesUpdate update, CancellationToken ct = default);

    /// <summary>The product's rule changes, newest first, with who made them. <paramref name="take"/> is clamped to 1..200.</summary>
    Task<IReadOnlyList<ProductRuleChangeItem>> GetRuleChangesAsync(Guid productId, int take = 50, CancellationToken ct = default);
}

public sealed record ProductRulesUpdate(Guid ProductId, ProductRules Rules, int ExpectedRulesVersion, Guid UserId, DateTime ChangedAt);

public sealed record ProductRuleChangeItem(long Id, DateTime ChangedAt, string? UserEmail, ProductRules Before, ProductRules After);

public sealed record LinkedProductPrice(Guid ProductId, string ExternalId, decimal CurrentPrice);

/// <param name="RecentDeliveryCutoff">
/// A push delivered after this moment may not be visible in what Dynamics 365 reports yet (Commerce channels pick up
/// headquarters prices only after the distribution jobs run), so a different price read now is not trusted.
/// </param>
public sealed record ExternalPriceChange(
    Guid ProductId, decimal ExpectedCurrentPrice, decimal NewPrice, DateTime ObservedAt, DateTime RecentDeliveryCutoff);
