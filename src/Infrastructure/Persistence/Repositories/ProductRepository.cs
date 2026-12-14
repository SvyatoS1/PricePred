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

    public async Task<IReadOnlyList<Product>> GetLinkedProductsAsync(CancellationToken ct = default) =>
        await db.Products.AsNoTracking()
            .Where(p => p.ExternalId != null && p.ExternalId != "")
            .OrderBy(p => p.ExternalId)
            .ToListAsync(ct);

    public async Task<bool> TryApplyExternalPriceAsync(ExternalPriceChange change, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(change);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(change.NewPrice, 0m);
        if (change.Source is not (AuditSource.Dynamics or AuditSource.GuardrailSystem))
            throw new ArgumentException("An imported price is recorded as Dynamics (as read) or GuardrailSystem (corrected).", nameof(change));
        if (change.NewPrice == change.ExpectedCurrentPrice && change.CorrectionPushExternalId is null)
            throw new ArgumentException("Nothing to apply: the price does not change and no correction is queued.", nameof(change));

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        // One conditional statement: the price is replaced only if nobody changed it (or the rules the guardrails checked it
        // against) since the import read it, and no newer local price is still on its way to the ERP (undelivered, or
        // delivered too recently to be visible there). It also locks the row until commit, even when the value stays the same,
        // so a manager decision in progress makes this wait and re-check, and a decision starting now waits for this one.
        var cutoff = change.RecentDeliveryCutoff;
        var rulesVersion = change.ExpectedRulesVersion;
        var updated = await db.Products
            .Where(p => p.Id == change.ProductId && p.CurrentPrice == change.ExpectedCurrentPrice)
            .Where(p => rulesVersion == null || p.RulesVersion == rulesVersion)
            .Where(p => !db.PricePushes.Any(x => x.ProductId == p.Id
                && (x.Status == PricePushStatus.Pending || x.Status == PricePushStatus.Failed
                    || (x.Status == PricePushStatus.Succeeded && x.CompletedAt > cutoff))))
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.CurrentPrice, change.NewPrice), ct);
        if (updated == 0) return false;   // skipped: nothing written, the transaction is disposed

        // The audit log records price CHANGES: a correction that leaves the price where it was only queues the push.
        var entry = change.NewPrice == change.ExpectedCurrentPrice ? null : new AuditLogEntry
        {
            ProductId = change.ProductId, OldPrice = change.ExpectedCurrentPrice, NewPrice = change.NewPrice,
            Source = change.Source, Timestamp = change.ObservedAt,   // no user and no model: the ERP, or the guardrails
        };
        // No undelivered push exists (checked above, under the row lock), so this is the product's only one
        // (UX_PricePushes_Unsettled). A later manager decision supersedes it like any older push.
        var push = change.CorrectionPushExternalId is not { } externalId ? null : new PricePush
        {
            Id = Guid.NewGuid(), ProductId = change.ProductId, ExternalProductId = externalId, Price = change.NewPrice,
            Status = PricePushStatus.Pending, CreatedAt = change.ObservedAt, NextAttemptAt = change.ObservedAt,
        };
        if (entry is not null) db.AuditLog.Add(entry);
        if (push is not null) db.PricePushes.Add(push);
        try
        {
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return true;
        }
        finally
        {
            // Only what this method added: the context may be shared with other repositories of the same scope.
            if (entry is not null) db.Entry(entry).State = EntityState.Detached;
            if (push is not null) db.Entry(push).State = EntityState.Detached;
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
