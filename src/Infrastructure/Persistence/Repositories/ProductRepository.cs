using Microsoft.EntityFrameworkCore;
using PricePred.Application.Common.Interfaces;
using PricePred.Domain.Entities;

namespace PricePred.Infrastructure.Persistence.Repositories;

internal sealed class ProductRepository(AppDbContext db) : IProductRepository
{
    public async Task<IReadOnlyList<Product>> GetActiveProductsAsync(CancellationToken ct = default) =>
        await db.Products.AsNoTracking().Where(p => p.IsActive).OrderBy(p => p.Id).ToListAsync(ct);

    public Task<Product?> GetByIdAsync(Guid productId, CancellationToken ct = default) =>
        db.Products.AsNoTracking().FirstOrDefaultAsync(p => p.Id == productId, ct);
}
