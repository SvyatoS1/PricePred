using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PricePred.Application.Common.Interfaces;
using PricePred.Application.Recommendations;
using PricePred.Web.Contracts;

namespace PricePred.Web.Controllers;

[ApiController]
[Route("api/products/{productId:guid}")]
[Authorize(Roles = Roles)]
public sealed class RecommendationsController(
    IPriceRecommendationRepository recommendations, ConfirmRecommendationUseCase confirmUseCase,
    OverrideRecommendationUseCase overrideUseCase) : ControllerBase
{
    public const string Roles = "PricingManager,Administrator";

    /// <summary>The product's current recommendation (the one awaiting review).</summary>
    [HttpGet("recommendation")]
    public async Task<IActionResult> GetCurrent(Guid productId)
    {
        var current = await recommendations.GetPendingForProductAsync(productId);
        return current is null
            ? NotFound(new ReasonResponse(ConfirmRecommendationUseCase.NoRecommendationReason))
            : Ok(RecommendationResponse.From(current));
    }

    /// <summary>Every recommendation ever made for the product, newest first, including superseded and decided ones.</summary>
    [HttpGet("recommendations")]
    public async Task<IActionResult> GetHistory(Guid productId, [FromQuery] int take = 100, CancellationToken ct = default) =>
        Ok((await recommendations.GetHistoryForProductAsync(productId, take, ct)).Select(RecommendationResponse.From));

    /// <summary>
    /// Confirms the product's CURRENT pending recommendation. The body is optional; when it carries a recommendationId
    /// it is only a concurrency check ("I am looking at this one"): a mismatch yields 409, never a confirmation of the stale row.
    /// </summary>
    [HttpPost("recommendation/confirm")]
    public async Task<IActionResult> Confirm(Guid productId, [FromBody] ConfirmRecommendationRequest? request, CancellationToken ct)
    {
        if (!Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId)) return Forbid();

        var result = await confirmUseCase.ExecuteAsync(new ConfirmRecommendationCommand(productId, request?.RecommendationId, userId), ct);

        return result.Outcome switch
        {
            ConfirmOutcome.Confirmed => Ok(new ConfirmedRecommendationResponse(
                result.RecommendationId!.Value, productId, result.NewPrice!.Value, result.DecidedAt!.Value, result.DynamicsPushQueued)),
            ConfirmOutcome.NotFound => NotFound(new ReasonResponse(result.Reason!)),
            _ => Conflict(new ReasonResponse(result.Reason!)),
        };
    }

    /// <summary>
    /// Applies the manager's own price to the product's CURRENT recommendation (status ManuallyAdjusted). The price must pass
    /// the guardrails: a violation is rejected with 422 and the allowed range, never silently corrected.
    /// </summary>
    [HttpPost("recommendation/override")]
    public async Task<IActionResult> Override(Guid productId, [FromBody] OverrideRecommendationRequest request, CancellationToken ct)
    {
        if (!Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId)) return Forbid();

        var result = await overrideUseCase.ExecuteAsync(
            new OverrideRecommendationCommand(productId, request.Price, request.RecommendationId, userId), ct);

        return result.Outcome switch
        {
            OverrideOutcome.Applied => Ok(new ConfirmedRecommendationResponse(
                result.RecommendationId!.Value, productId, result.NewPrice!.Value, result.DecidedAt!.Value, result.DynamicsPushQueued)),
            OverrideOutcome.NotFound => NotFound(new ReasonResponse(result.Reason!)),
            OverrideOutcome.Conflict => Conflict(new ReasonResponse(result.Reason!)),
            _ => UnprocessableEntity(new InvalidPriceResponse(result.Reason!, result.LowerBound, result.UpperBound)),
        };
    }
}
