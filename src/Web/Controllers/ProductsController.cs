using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PricePred.Application.Common.Interfaces;
using PricePred.Application.Pricing;
using PricePred.Application.Recommendations;
using PricePred.Web.Contracts;

namespace PricePred.Web.Controllers;

[ApiController]
[Authorize(Roles = RecommendationsController.Roles)]
public sealed class ProductsController(
    IProductRepository products, IAuditLogRepository audit, IRecommendationQueries queries, IPricePushRepository pushes) : ControllerBase
{
    /// <summary>A product with the price range its rules allow right now, for client-side validation of manual prices.</summary>
    [HttpGet("api/products/{productId:guid}")]
    public async Task<IActionResult> GetProduct(Guid productId, CancellationToken ct)
    {
        var product = await products.GetByIdAsync(productId, ct);
        return product is null
            ? NotFound(new ReasonResponse("Product not found."))
            : Ok(ProductDetailResponse.From(product, PriceGuardrailService.ComputeFeasibleBounds(product, product.CurrentPrice)));
    }

    /// <summary>Read-only, newest first. There is deliberately no way to change or remove an audit row through the API.</summary>
    [HttpGet("api/products/{productId:guid}/audit")]
    public async Task<IActionResult> GetAudit(Guid productId, [FromQuery] int take = 100, CancellationToken ct = default)
    {
        if (await products.GetByIdAsync(productId, ct) is null) return NotFound(new ReasonResponse("Product not found."));

        var entries = await audit.GetForProductAsync(productId, take, ct);
        return Ok(entries.Select(e => new AuditEntryResponse(
            e.Id, e.Timestamp, e.OldPrice, e.NewPrice, e.Source.ToString(), e.ModelVersion, e.UserId, e.UserEmail)));
    }

    /// <summary>Who changed the product's pricing rules and how, newest first. Read-only, like the audit log.</summary>
    [HttpGet("api/products/{productId:guid}/rule-changes")]
    public async Task<IActionResult> GetRuleChanges(Guid productId, [FromQuery] int take = 50, CancellationToken ct = default)
    {
        if (await products.GetByIdAsync(productId, ct) is null) return NotFound(new ReasonResponse("Product not found."));

        return Ok((await products.GetRuleChangesAsync(productId, take, ct))
            .Select(c => new RuleChangeResponse(c.Id, c.ChangedAt, c.UserEmail, c.Before, c.After)));
    }

    /// <summary>The product's decided prices on their way to (or delivered to) Dynamics 365, newest first.</summary>
    [HttpGet("api/products/{productId:guid}/pushes")]
    public async Task<IActionResult> GetPushes(Guid productId, [FromQuery] int take = 50, CancellationToken ct = default)
    {
        if (await products.GetByIdAsync(productId, ct) is null) return NotFound(new ReasonResponse("Product not found."));

        return Ok((await pushes.GetForProductAsync(productId, take, ct)).Select(PricePushResponse.From));
    }

    /// <summary>The manager's review queue: recommendations awaiting a decision, filtered, sorted and paged.</summary>
    [HttpGet("api/recommendations/pending")]
    public async Task<IActionResult> GetPending(
        [FromQuery] string? search, [FromQuery] string? category, [FromQuery] bool bindingOnly = false,
        [FromQuery] PendingSort sort = PendingSort.LargestChange, [FromQuery] int page = 1, [FromQuery] int pageSize = 50,
        CancellationToken ct = default) =>
        Ok(await queries.GetPendingAsync(new PendingQuery(search, category, bindingOnly, sort, page, pageSize), ct));

    [HttpGet("api/categories")]
    public async Task<IActionResult> GetCategories(CancellationToken ct) => Ok(await queries.GetCategoriesAsync(ct));
}
