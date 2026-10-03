using PricePred.Domain.Entities;

namespace PricePred.Application.Common.Interfaces;

public interface IProductRepository
{
    /// <summary>Products included in the nightly recalculation (<see cref="Product.IsActive"/>).</summary>
    Task<IReadOnlyList<Product>> GetActiveProductsAsync(CancellationToken ct = default);

    Task<Product?> GetByIdAsync(Guid productId, CancellationToken ct = default);
}
