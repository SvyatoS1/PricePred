using Microsoft.EntityFrameworkCore;
using PricePred.Application.Administration;
using PricePred.Application.Recommendations;
using PricePred.Domain.ValueObjects;

namespace PricePred.Infrastructure.Persistence;

/// <summary>Read model for the administrators' catalog: every product, active or not.</summary>
internal sealed class ProductAdminQueries(AppDbContext db) : IProductAdminQueries
{
    public async Task<PagedResult<ProductListItem>> GetProductsAsync(ProductListQuery query, CancellationToken ct = default)
    {
        var q = query.Normalized();
        var rows = db.Products.AsNoTracking();

        if (q.Search is not null)
        {
            var pattern = "%" + RecommendationQueries.EscapeLike(q.Search) + "%";
            rows = rows.Where(p => EF.Functions.ILike(p.Name, pattern, "\\"));
        }
        if (q.Category is not null) rows = rows.Where(p => p.Category == q.Category);
        rows = q.Activity switch
        {
            ProductActivityFilter.Active => rows.Where(p => p.IsActive),
            ProductActivityFilter.Inactive => rows.Where(p => !p.IsActive),
            _ => rows,
        };

        var total = await rows.CountAsync(ct);
        var items = await rows
            .OrderBy(p => p.Name).ThenBy(p => p.Id)
            .Skip((q.Page - 1) * q.PageSize).Take(q.PageSize)
            .Select(p => new ProductListItem(
                p.Id, p.ExternalId, p.Name, p.Category, p.CurrentPrice,
                new ProductRules(p.Cost, p.MinPrice, p.MaxPrice, p.MinMarginThreshold, p.MaxPriceChangePercent, p.IsActive,
                    p.IsEmergencyDeficit, p.EmergencyCeilingMultiplier),
                p.RulesVersion))
            .ToListAsync(ct);

        return new PagedResult<ProductListItem>(items, total, q.Page, q.PageSize);
    }

    public Task<ProductListItem?> GetProductAsync(Guid productId, CancellationToken ct = default) =>
        db.Products.AsNoTracking()
            .Where(p => p.Id == productId)
            .Select(p => new ProductListItem(
                p.Id, p.ExternalId, p.Name, p.Category, p.CurrentPrice,
                new ProductRules(p.Cost, p.MinPrice, p.MaxPrice, p.MinMarginThreshold, p.MaxPriceChangePercent, p.IsActive,
                    p.IsEmergencyDeficit, p.EmergencyCeilingMultiplier),
                p.RulesVersion))
            .FirstOrDefaultAsync(ct);

    public async Task<IReadOnlyList<string>> GetCategoriesAsync(CancellationToken ct = default) =>
        await db.Products.AsNoTracking().Select(p => p.Category).Distinct().OrderBy(c => c).ToListAsync(ct);
}
