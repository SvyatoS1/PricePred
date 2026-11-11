using PricePred.Application.Common.Interfaces;
using PricePred.Application.Pricing;
using PricePred.Domain.Entities;
using PricePred.Domain.ValueObjects;

namespace PricePred.Application.Administration;

/// <summary>What the proposed rules would mean for the product at its current price.</summary>
/// <param name="Bounds">The price corridor the rules allow right now; when not feasible, recommendations cannot be confirmed.</param>
public sealed record RulesPreview(FeasibleBounds Bounds, bool CurrentPriceOutsideRange, bool CurrentMarginBelowFloor)
{
    /// <summary>The rules must be valid on their own (<see cref="ProductRules.Validate"/>).</summary>
    public static RulesPreview For(ProductRules rules, decimal currentPrice)
    {
        ArgumentNullException.ThrowIfNull(rules);
        var candidate = new Product { CurrentPrice = currentPrice };
        rules.ApplyTo(candidate);
        var bounds = PriceGuardrailService.ComputeFeasibleBounds(candidate, currentPrice);
        return new RulesPreview(
            bounds, currentPrice < rules.MinPrice || currentPrice > PriceGuardrailService.EffectiveMaxPrice(candidate),
            currentPrice < bounds.MarginFloor);
    }
}

/// <param name="ExpectedRulesVersion">The version the administrator was looking at: a concurrency check.</param>
/// <param name="ConfirmInfeasible">The administrator saw that these rules contradict each other at the current price, and wants them anyway.</param>
public sealed record UpdateProductRulesCommand(
    Guid ProductId, ProductRules Rules, int ExpectedRulesVersion, bool ConfirmInfeasible, Guid UserId);

public enum UpdateRulesOutcome
{
    Updated,

    /// <summary>The rules are what they already were: nothing written, nothing to audit.</summary>
    Unchanged,
    NotFound,
    Invalid,

    /// <summary>
    /// The rules are valid but contradict each other at the current price: no price would satisfy them, so no recommendation
    /// for the product could be confirmed. Saved only when explicitly confirmed.
    /// </summary>
    NeedsConfirmation,

    /// <summary>Someone else changed the rules since they were loaded; nothing changed.</summary>
    Conflict,
}

public sealed record UpdateProductRulesResult(
    UpdateRulesOutcome Outcome, IReadOnlyList<RuleViolation> Violations, RulesPreview? Preview = null, int? RulesVersion = null);

/// <summary>An administrator changes a product's pricing rules. Prices themselves are not touched: guardrails use the new rules from now on.</summary>
public sealed class UpdateProductRulesUseCase(IProductRepository products, TimeProvider time)
{
    private static readonly IReadOnlyList<RuleViolation> None = Array.Empty<RuleViolation>();

    public async Task<UpdateProductRulesResult> ExecuteAsync(UpdateProductRulesCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        var product = await products.GetByIdAsync(command.ProductId, ct);
        if (product is null) return new UpdateProductRulesResult(UpdateRulesOutcome.NotFound, None);

        var violations = command.Rules.Validate();
        if (violations.Count > 0) return new UpdateProductRulesResult(UpdateRulesOutcome.Invalid, violations);

        if (product.RulesVersion != command.ExpectedRulesVersion)
            return new UpdateProductRulesResult(UpdateRulesOutcome.Conflict, None, RulesVersion: product.RulesVersion);

        var preview = RulesPreview.For(command.Rules, product.CurrentPrice);
        if (command.Rules == ProductRules.Of(product))
            return new UpdateProductRulesResult(UpdateRulesOutcome.Unchanged, None, preview, product.RulesVersion);

        // Deactivating a product is always allowed: an inactive product gets no recommendations, so it cannot be stuck on them.
        if (!preview.Bounds.IsFeasible && command.Rules.IsActive && !command.ConfirmInfeasible)
            return new UpdateProductRulesResult(UpdateRulesOutcome.NeedsConfirmation, None, preview);

        var version = await products.TryUpdateRulesAsync(new ProductRulesUpdate(
            product.Id, command.Rules, command.ExpectedRulesVersion, command.UserId, time.GetUtcNow().UtcDateTime), ct);
        return version is null
            ? new UpdateProductRulesResult(UpdateRulesOutcome.Conflict, None)
            : new UpdateProductRulesResult(UpdateRulesOutcome.Updated, None, preview, version);
    }
}
