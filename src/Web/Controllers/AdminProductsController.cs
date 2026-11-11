using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PricePred.Application.Administration;
using PricePred.Domain.ValueObjects;
using PricePred.Web.Auth;
using PricePred.Web.Contracts;

namespace PricePred.Web.Controllers;

/// <summary>The catalog and each product's pricing rules (administrators only).</summary>
[ApiController]
[Route("api/admin/products")]
[Authorize(Policy = AuthPrincipal.AdministratorsPolicy)]
public sealed class AdminProductsController(IProductAdminQueries queries, UpdateProductRulesUseCase updateRules) : ControllerBase
{
    /// <summary>The whole catalog, inactive products included, by name.</summary>
    [HttpGet]
    public async Task<IActionResult> GetProducts(
        [FromQuery] string? search, [FromQuery] string? category, [FromQuery] ProductActivityFilter activity = ProductActivityFilter.All,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 50, CancellationToken ct = default) =>
        Ok(await queries.GetProductsAsync(new ProductListQuery(search, category, activity, page, pageSize), ct));

    /// <summary>
    /// Replaces the product's rules. <c>expectedRulesVersion</c> is a concurrency check (409 if someone else changed them);
    /// rules that contradict each other at the current price need <c>confirmInfeasible</c> (422 otherwise).
    /// </summary>
    [HttpPut("{productId:guid}/rules")]
    public async Task<IActionResult> UpdateRules(Guid productId, [FromBody] UpdateProductRulesRequest request, CancellationToken ct)
    {
        if (!Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId)) return Forbid();

        var rules = new ProductRules(
            request.Cost, request.MinPrice, request.MaxPrice, request.MinMarginThreshold, request.MaxPriceChangePercent, request.IsActive,
            request.IsEmergencyDeficit, request.EmergencyCeilingMultiplier);
        var result = await updateRules.ExecuteAsync(
            new UpdateProductRulesCommand(productId, rules, request.ExpectedRulesVersion, request.ConfirmInfeasible, userId), ct);

        return result.Outcome switch
        {
            UpdateRulesOutcome.Updated or UpdateRulesOutcome.Unchanged => Ok(new RulesSavedResponse(
                result.RulesVersion!.Value, result.Outcome == UpdateRulesOutcome.Updated,
                result.Preview!.Bounds.Lower, result.Preview.Bounds.Upper, result.Preview.Bounds.IsFeasible)),
            UpdateRulesOutcome.NotFound => NotFound(new ReasonResponse("Product not found.")),
            UpdateRulesOutcome.Conflict => Conflict(new ReasonResponse("Someone else changed this product's rules. Reload and retry.")),
            UpdateRulesOutcome.NeedsConfirmation => UnprocessableEntity(new InvalidRulesResponse(
                "At the current price these rules contradict each other: no price satisfies them all, so recommendations could not be confirmed. "
                + "Send confirmInfeasible to save them anyway.", Array.Empty<string>())),
            _ => UnprocessableEntity(new InvalidRulesResponse(
                "The rules are invalid.", result.Violations.Select(v => v.ToString()).ToList())),
        };
    }
}
