using PricePred.Application.Common.Interfaces;
using PricePred.Domain.Enums;

namespace PricePred.Application.Recommendations;

/// <param name="RecommendationId">
/// Optimistic-concurrency check only: "the recommendation I believe is on screen". It never selects what is confirmed.
/// </param>
public sealed record ConfirmRecommendationCommand(Guid ProductId, Guid? RecommendationId, Guid UserId);

public enum ConfirmOutcome
{
    Confirmed,
    NotFound,
    Conflict,
}

public sealed record ConfirmRecommendationResult(
    ConfirmOutcome Outcome, string? Reason = null, Guid? RecommendationId = null, decimal? NewPrice = null, DateTime? DecidedAt = null)
{
    public static ConfirmRecommendationResult NotFound(string reason) => new(ConfirmOutcome.NotFound, reason);
    public static ConfirmRecommendationResult Conflict(string reason) => new(ConfirmOutcome.Conflict, reason);
}

/// <summary>
/// Confirms a product's CURRENT recommendation. Invariant: the server confirms whatever is currently awaiting review
/// for the product, never an old recommendation just because the client holds its id.
/// </summary>
public sealed class ConfirmRecommendationUseCase(
    IProductRepository products, IPriceRecommendationRepository recommendations, IPriceGuardrailService guardrails, TimeProvider time)
{
    public const string SupersededReason = "Recommendation was superseded by a newer run. Refresh and retry.";
    public const string GuardrailsReason = "The recommended price no longer satisfies the product's pricing rules (product data changed). Recalculate and retry.";
    public const string NoRecommendationReason = "No pending recommendation exists for this product.";
    public const string RulesConflictReason = "The product's pricing rules contradict each other (margin, max change, price range); fix the product settings.";

    public async Task<ConfirmRecommendationResult> ExecuteAsync(ConfirmRecommendationCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        var product = await products.GetByIdAsync(command.ProductId, ct);
        var current = product is null || !product.IsActive ? null : await recommendations.GetPendingForProductAsync(command.ProductId);
        if (product is null || current is null)
            return ConfirmRecommendationResult.NotFound(NoRecommendationReason);

        if (command.RecommendationId is { } shown && shown != current.Id)
            return ConfirmRecommendationResult.Conflict(SupersededReason);

        // Guardrails run on every price, whatever its origin: the product may have changed since the recommendation was made.
        var validated = guardrails.Validate(product, current.RecommendedPrice, product.CurrentPrice);
        if (validated.HasConflict) return ConfirmRecommendationResult.Conflict(RulesConflictReason);   // not "data changed": the rules themselves are inconsistent
        if (validated.IsAdjusted) return ConfirmRecommendationResult.Conflict(GuardrailsReason);

        var decidedAt = time.GetUtcNow().UtcDateTime;
        var source = current.Status == RecommendationStatus.SystemAdjusted ? AuditSource.GuardrailSystem : AuditSource.Model;
        // validated.Price is the recommended price rounded to the cent: exactly what is persisted and audited.
        var confirmed = await recommendations.TryDecideAsync(new DecisionRecord(
            product.Id, current.Id, command.UserId, validated.Price, source, current.ModelVersion, decidedAt), ct);

        // false = a recalculation (or another manager) got there first between our read and the conditional update.
        return confirmed
            ? new ConfirmRecommendationResult(ConfirmOutcome.Confirmed, null, current.Id, validated.Price, decidedAt)
            : ConfirmRecommendationResult.Conflict(SupersededReason);
    }
}
