using PricePred.Domain.Enums;

namespace PricePred.Application.Recommendations;

public enum PendingSort
{
    /// <summary>Biggest absolute price change first: what a manager most needs to look at.</summary>
    LargestChange,
    Name,
    Newest,
}

public sealed record PendingQuery(
    string? Search = null, string? Category = null, bool OnlyConstraintBinding = false,
    PendingSort Sort = PendingSort.LargestChange, int Page = 1, int PageSize = 50)
{
    public const int MaxPageSize = 200;

    /// <summary>Keeps (Page - 1) * PageSize far inside int range, so an absurd page number cannot become a negative SQL OFFSET.</summary>
    public const int MaxPage = 1_000_000;

    public PendingQuery Normalized() => this with
    {
        Page = Math.Clamp(Page, 1, MaxPage),
        PageSize = Math.Clamp(PageSize, 1, MaxPageSize),
        Search = string.IsNullOrWhiteSpace(Search) ? null : Search.Trim(),
        Category = string.IsNullOrWhiteSpace(Category) ? null : Category.Trim(),
    };
}

public sealed record PagedResult<T>(IReadOnlyList<T> Items, int Total, int Page, int PageSize)
{
    public int TotalPages => PageSize == 0 ? 0 : (int)Math.Ceiling(Total / (double)PageSize);
}

/// <summary>One row of the manager's review queue.</summary>
public sealed record PendingRecommendationItem(
    Guid RecommendationId, Guid ProductId, string ProductName, string Category,
    decimal CurrentPrice, decimal RecommendedPrice, float PredictedDemand, decimal ElasticityCoefficient,
    RecommendationStatus Status, PriceBound? ConstraintBound, string? GuardrailReason, DateTime CreatedAt)
{
    public bool IsConstraintBinding => ConstraintBound is not null;

    /// <summary>Recommended vs current price, as a fraction (0.10 = +10%).</summary>
    public decimal ChangeFraction => CurrentPrice == 0m ? 0m : (RecommendedPrice - CurrentPrice) / CurrentPrice;
}

public interface IRecommendationQueries
{
    Task<PagedResult<PendingRecommendationItem>> GetPendingAsync(PendingQuery query, CancellationToken ct = default);

    Task<IReadOnlyList<string>> GetCategoriesAsync(CancellationToken ct = default);
}

/// <summary>One immutable price change, with the acting user's email resolved for display.</summary>
public sealed record AuditLogItem(
    long Id, DateTime Timestamp, decimal OldPrice, decimal NewPrice, AuditSource Source, string? ModelVersion,
    Guid? UserId, string? UserEmail);
