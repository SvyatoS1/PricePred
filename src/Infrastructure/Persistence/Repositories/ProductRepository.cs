using Microsoft.EntityFrameworkCore;
using PricePred.Application.Common.Interfaces;
using PricePred.Domain.Entities;
using PricePred.Domain.Enums;
using PricePred.Domain.ValueObjects;

namespace PricePred.Infrastructure.Persistence.Repositories;

internal sealed class ProductRepository(AppDbContext db) : IProductRepository
{
    public async Task<IReadOnlyList<Product>> GetActiveProductsAsync(CancellationToken ct = default) =>
        await db.Products.AsNoTracking().Where(p => p.IsActive).OrderBy(p => p.Id).ToListAsync(ct);

    public Task<Product?> GetByIdAsync(Guid productId, CancellationToken ct = default) =>
        db.Products.AsNoTracking().FirstOrDefaultAsync(p => p.Id == productId, ct);

    public async Task<IReadOnlyList<LinkedProductPrice>> GetLinkedPricesAsync(CancellationToken ct = default) =>
        await db.Products.AsNoTracking()
            .Where(p => p.ExternalId != null && p.ExternalId != "")
            .OrderBy(p => p.ExternalId)
            .Select(p => new LinkedProductPrice(p.Id, p.ExternalId!, p.CurrentPrice))
            .ToListAsync(ct);

    public async Task<bool> TryApplyExternalPriceAsync(ExternalPriceChange change, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(change);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(change.NewPrice, 0m);

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        // One conditional statement: the price is replaced only if nobody changed it since the import read it, and no newer
        // local price is still on its way to Dynamics (undelivered, or delivered too recently to be visible there). A manager
        // decision in progress holds the row lock; this statement then waits and re-checks the committed price.
        var cutoff = change.RecentDeliveryCutoff;
        var updated = await db.Products
            .Where(p => p.Id == change.ProductId && p.CurrentPrice == change.ExpectedCurrentPrice)
            .Where(p => !db.PricePushes.Any(x => x.ProductId == p.Id
                && (x.Status == PricePushStatus.Pending || x.Status == PricePushStatus.Failed
                    || (x.Status == PricePushStatus.Succeeded && x.CompletedAt > cutoff))))
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.CurrentPrice, change.NewPrice), ct);
        if (updated == 0) return false;   // skipped: nothing written, the transaction is disposed

        var entry = new AuditLogEntry
        {
            ProductId = change.ProductId, OldPrice = change.ExpectedCurrentPrice, NewPrice = change.NewPrice,
            Source = AuditSource.Dynamics, Timestamp = change.ObservedAt,   // no user and no model: the change came from Dynamics 365
        };
        db.AuditLog.Add(entry);
        try
        {
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return true;
        }
        finally
        {
            db.Entry(entry).State = EntityState.Detached;
        }
    }

    public const int MaxRuleChangesTake = 200;

    public async Task<int?> TryUpdateRulesAsync(ProductRulesUpdate update, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(update);

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        try
        {
            // The same row lock a price decision takes: a decision in progress finishes on the old rules, and one that
            // starts now sees the new version and is refused if its guardrail check used the old one.
            var product = (await db.Products
                .FromSql($"""SELECT * FROM "Products" WHERE "Id" = {update.ProductId} FOR UPDATE""")
                .ToListAsync(ct)).SingleOrDefault();
            if (product is null || product.RulesVersion != update.ExpectedRulesVersion) return null;

            var before = ProductRules.Of(product);
            update.Rules.ApplyTo(product);
            product.RulesVersion++;
            db.ProductRuleChanges.Add(ProductRuleChange.Between(product.Id, update.UserId, update.ChangedAt, before, update.Rules));

            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return product.RulesVersion;
        }
        finally
        {
            db.ChangeTracker.Clear();   // this method owns every entity it touched (product + change row)
        }
    }

    public async Task<IReadOnlyList<ProductRuleChangeItem>> GetRuleChangesAsync(Guid productId, int take = 50, CancellationToken ct = default)
    {
        var rows = await (from c in db.ProductRuleChanges.AsNoTracking()
                          where c.ProductId == productId
                          join u in db.Users.AsNoTracking() on c.UserId equals u.Id into users
                          from user in users.DefaultIfEmpty()
                          orderby c.ChangedAt descending, c.Id descending
                          select new { Change = c, user.Email })
            .Take(Math.Clamp(take, 1, MaxRuleChangesTake))
            .ToListAsync(ct);
        return rows.Select(r => new ProductRuleChangeItem(r.Change.Id, r.Change.ChangedAt, r.Email, r.Change.Before, r.Change.After)).ToList();
    }
}
