using PricePred.Domain.Entities;
using PricePred.Domain.Enums;
using PricePred.Domain.ValueObjects;

namespace PricePred.Application.Common.Interfaces;

public interface IProductRepository
{
    /// <summary>Products included in the nightly recalculation (<see cref="Product.IsActive"/>).</summary>
    Task<IReadOnlyList<Product>> GetActiveProductsAsync(CancellationToken ct = default);

    Task<Product?> GetByIdAsync(Guid productId, CancellationToken ct = default);

    /// <summary>
    /// Every product linked to the ERP (ExternalId set), active or not, with its price and pricing rules: the price import keeps
    /// all of them current and checks every price it reads against the rules.
    /// </summary>
    Task<IReadOnlyList<Product>> GetLinkedProductsAsync(CancellationToken ct = default);

    /// <summary>
    /// Applies a price read from the ERP (or the guardrails' correction of it) together with its audit row and, when asked, a
    /// push of the corrected price back to the ERP, atomically, and only when it is safe: the product still has
    /// <see cref="ExternalPriceChange.ExpectedCurrentPrice"/> and <see cref="ExternalPriceChange.ExpectedRulesVersion"/>
    /// (nobody changed them meanwhile), and no newer local price is on its way to the ERP (no Pending/Failed push, no push
    /// delivered after <see cref="ExternalPriceChange.RecentDeliveryCutoff"/>). Returns false when it was skipped.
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

/// <param name="NewPrice">The price to store: the ERP's price, or the guardrails' correction of it. May equal the current price
/// when the correction leaves the price where it was (then only the push is queued and no audit row is written).</param>
/// <param name="RecentDeliveryCutoff">
/// A push delivered after this moment may not be visible in what the ERP reports yet (Dynamics 365 Commerce channels pick up
/// headquarters prices only after the distribution jobs run), so a different price read now is not trusted.
/// </param>
/// <param name="Source">Dynamics for a price taken as the ERP reported it; GuardrailSystem when the guardrails corrected it.</param>
/// <param name="ExpectedRulesVersion">The rules version the guardrails checked the price against (null: not checked).</param>
/// <param name="CorrectionPushExternalId">When set, <see cref="NewPrice"/> is queued for delivery to this ERP product, so the
/// ERP is brought back within the rules.</param>
public sealed record ExternalPriceChange(
    Guid ProductId, decimal ExpectedCurrentPrice, decimal NewPrice, DateTime ObservedAt, DateTime RecentDeliveryCutoff,
    AuditSource Source = AuditSource.Dynamics, int? ExpectedRulesVersion = null, string? CorrectionPushExternalId = null);
