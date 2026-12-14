using PricePred.Application.Common.Interfaces;
using PricePred.Application.Pricing;
using PricePred.Domain.Enums;

namespace PricePred.Application.Recommendations;

/// <param name="RecommendationId">Optimistic-concurrency check only; see <see cref="ConfirmRecommendationCommand"/>.</param>
public sealed record OverrideRecommendationCommand(Guid ProductId, decimal Price, Guid? RecommendationId, Guid UserId);

public enum OverrideOutcome
{
    Applied,
    NotFound,
    Conflict,

    /// <summary>The manager's price breaks the product's rules; nothing was changed.</summary>
    InvalidPrice,
}

/// <param name="DynamicsPushQueued">The new price was queued for delivery to Dynamics 365 (linked product, price changed).</param>
public sealed record OverrideRecommendationResult(
    OverrideOutcome Outcome, string? Reason = null, Guid? RecommendationId = null, decimal? NewPrice = null,
    DateTime? DecidedAt = null, decimal? LowerBound = null, decimal? UpperBound = null, bool DynamicsPushQueued = false);

/// <summary>
/// A manager enters their own price instead of the model's. The price must pass the same guardrails as every other
/// price. A violation is REJECTED with the allowed range (never silently corrected: the manager's intent is not changed
/// behind their back), and the server never persists a price that breaks the rules.
/// </summary>
public sealed class OverrideRecommendationUseCase(
    IProductRepository products, IPriceRecommendationRepository recommendations, IPriceGuardrailService guardrails, TimeProvider time,
    IPricePushTrigger pushTrigger)
{
    public const string BelowOrAboveRangeReason = "The price is outside the allowed range for this product.";
    public const string NotPositiveReason = "The price must be greater than zero.";

    public async Task<OverrideRecommendationResult> ExecuteAsync(OverrideRecommendationCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        var product = await products.GetByIdAsync(command.ProductId, ct);
        var current = product is null || !product.IsActive ? null : await recommendations.GetPendingForProductAsync(command.ProductId);
        if (product is null || current is null)
            return new OverrideRecommendationResult(OverrideOutcome.NotFound, ConfirmRecommendationUseCase.NoRecommendationReason);

        if (command.RecommendationId is { } shown && shown != current.Id)
            return new OverrideRecommendationResult(OverrideOutcome.Conflict, ConfirmRecommendationUseCase.SupersededReason);

        if (command.Price <= 0m)
            return new OverrideRecommendationResult(OverrideOutcome.InvalidPrice, NotPositiveReason);

        var bounds = PriceGuardrailService.ComputeFeasibleBounds(product, product.CurrentPrice);
        var validated = guardrails.Validate(product, command.Price, product.CurrentPrice);
        if (validated.IsAdjusted)
        {
            return new OverrideRecommendationResult(
                OverrideOutcome.InvalidPrice, validated.Reason ?? BelowOrAboveRangeReason, LowerBound: bounds.Lower, UpperBound: bounds.Upper);
        }

        var decidedAt = time.GetUtcNow().UtcDateTime;
        var pushTo = ConfirmRecommendationUseCase.PushTarget(product, validated.Price);
        var result = await recommendations.TryDecideAsync(new DecisionRecord(
            product.Id, current.Id, command.UserId, validated.Price, AuditSource.Manager, current.ModelVersion, decidedAt,
            RecommendationStatus.ManuallyAdjusted, ExpectedCurrentPrice: product.CurrentPrice, PushToExternalId: pushTo,
            ExpectedRulesVersion: product.RulesVersion), ct);

        switch (result)
        {
            case DecisionResult.Applied:
                if (pushTo is not null) pushTrigger.RequestDelivery();
                return new OverrideRecommendationResult(OverrideOutcome.Applied, null, current.Id, validated.Price, decidedAt,
                    DynamicsPushQueued: pushTo is not null);
            case DecisionResult.PriceChanged:
                return new OverrideRecommendationResult(OverrideOutcome.Conflict, ConfirmRecommendationUseCase.ConcurrentPriceChangeReason);
            case DecisionResult.RulesChanged:
                return new OverrideRecommendationResult(OverrideOutcome.Conflict, ConfirmRecommendationUseCase.ConcurrentRulesChangeReason);
            default:
                return new OverrideRecommendationResult(OverrideOutcome.Conflict, ConfirmRecommendationUseCase.SupersededReason);
        }
    }
}
