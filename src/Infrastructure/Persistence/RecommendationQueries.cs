using Microsoft.EntityFrameworkCore;
using PricePred.Application.Recommendations;
using PricePred.Domain.Enums;

namespace PricePred.Infrastructure.Persistence;

/// <summary>Read model for the review queue: awaiting-review recommendations joined with their product, filtered/sorted/paged in SQL.</summary>
internal sealed class RecommendationQueries(AppDbContext db) : IRecommendationQueries
{
    public async Task<PagedResult<PendingRecommendationItem>> GetPendingAsync(PendingQuery query, CancellationToken ct = default)
    {
        var q = query.Normalized();

        var rows = from r in db.PriceRecommendations.AsNoTracking()
                   where r.Status == RecommendationStatus.PendingReview || r.Status == RecommendationStatus.SystemAdjusted
                   join p in db.Products.AsNoTracking() on r.ProductId equals p.Id
                   where p.IsActive                      // a deactivated product's recommendation is no longer actionable
                   select new { r, p };

        if (q.Search is not null)
        {
            var pattern = "%" + EscapeLike(q.Search) + "%"; // built client-side so EF sends it as a single parameter
            // The explicit escape character matters: without it Npgsql emits "ESCAPE ''", which switches escaping OFF.
            rows = rows.Where(x => EF.Functions.ILike(x.p.Name, pattern, "\\"));
        }
        if (q.Category is not null) rows = rows.Where(x => x.p.Category == q.Category);
        if (q.OnlyConstraintBinding) rows = rows.Where(x => x.r.ConstraintBound != null);

        var total = await rows.CountAsync(ct);

        var ordered = q.Sort switch
        {
            PendingSort.Name => rows.OrderBy(x => x.p.Name).ThenBy(x => x.p.Id),
            PendingSort.Newest => rows.OrderByDescending(x => x.r.CreatedAt).ThenBy(x => x.p.Id),
            _ => rows.OrderByDescending(x => Math.Abs((x.r.RecommendedPrice - x.p.CurrentPrice) / x.p.CurrentPrice)).ThenBy(x => x.p.Id),
        };

        var items = await ordered
            .Skip((q.Page - 1) * q.PageSize).Take(q.PageSize)
            .Select(x => new PendingRecommendationItem(
                x.r.Id, x.p.Id, x.p.Name, x.p.Category, x.p.CurrentPrice, x.r.RecommendedPrice, x.r.PredictedDemand,
                x.r.ElasticityCoefficient, x.r.Status, x.r.ConstraintBound, x.r.GuardrailReason, x.r.CreatedAt))
            .ToListAsync(ct);

        return new PagedResult<PendingRecommendationItem>(items, total, q.Page, q.PageSize);
    }

    public async Task<IReadOnlyList<string>> GetCategoriesAsync(CancellationToken ct = default) =>
        await db.Products.AsNoTracking().Where(p => p.IsActive).Select(p => p.Category).Distinct().OrderBy(c => c).ToListAsync(ct);

    /// <summary>Escapes LIKE wildcards so a search for "50%_off" is matched literally (PostgreSQL's default escape is backslash).</summary>
    internal static string EscapeLike(string text) =>
        text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal);
}
