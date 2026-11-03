using PricePred.Application.Recommendations;
using PricePred.Domain.ValueObjects;

namespace PricePred.Application.Administration;

public enum ProductActivityFilter
{
    All,
    Active,
    Inactive,
}

public sealed record ProductListQuery(
    string? Search = null, string? Category = null, ProductActivityFilter Activity = ProductActivityFilter.All, int Page = 1, int PageSize = 50)
{
    public const int MaxPageSize = 200;

    public ProductListQuery Normalized() => this with
    {
        Page = Math.Clamp(Page, 1, PendingQuery.MaxPage),
        PageSize = Math.Clamp(PageSize, 1, MaxPageSize),
        Search = string.IsNullOrWhiteSpace(Search) ? null : Search.Trim(),
        Category = string.IsNullOrWhiteSpace(Category) ? null : Category.Trim(),
    };
}

/// <summary>A product as the administrator's catalog shows it.</summary>
public sealed record ProductListItem(
    Guid Id, string? ExternalId, string Name, string Category, decimal CurrentPrice, ProductRules Rules, int RulesVersion);

public interface IProductAdminQueries
{
    /// <summary>The whole catalog, inactive products included, by name.</summary>
    Task<PagedResult<ProductListItem>> GetProductsAsync(ProductListQuery query, CancellationToken ct = default);

    Task<ProductListItem?> GetProductAsync(Guid productId, CancellationToken ct = default);

    /// <summary>Every category in the catalog, including those with only inactive products.</summary>
    Task<IReadOnlyList<string>> GetCategoriesAsync(CancellationToken ct = default);
}
