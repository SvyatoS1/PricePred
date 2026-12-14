using Microsoft.EntityFrameworkCore;
using PricePred.Application.Common.Interfaces;
using PricePred.Application.Recommendations;
using PricePred.Domain.Entities;

namespace PricePred.Infrastructure.Persistence.Repositories;

/// <summary>Append-only. The runtime DB role has no UPDATE/DELETE on AuditLog, and a trigger rejects them for every role.</summary>
internal sealed class AuditLogRepository(AppDbContext db) : IAuditLogRepository
{
    public const int MaxTake = 500;

    public async Task AppendAsync(AuditLogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        db.AuditLog.Add(entry);
        try
        {
            await db.SaveChangesAsync();
        }
        finally
        {
            // A failed insert must not linger as "Added" and be retried by a later SaveChanges on the same scope.
            db.Entry(entry).State = EntityState.Detached;
        }
    }

    public async Task<IReadOnlyList<AuditLogItem>> GetForProductAsync(Guid productId, int take = 100, CancellationToken ct = default) =>
        await (from a in db.AuditLog.AsNoTracking()
               where a.ProductId == productId
               join u in db.Users.AsNoTracking() on a.UserId equals u.Id into users
               from user in users.DefaultIfEmpty()
               orderby a.Timestamp descending, a.Id descending
               select new AuditLogItem(a.Id, a.Timestamp, a.OldPrice, a.NewPrice, a.Source, a.ModelVersion, a.UserId, user.Email))
            .Take(Math.Clamp(take, 1, MaxTake))
            .ToListAsync(ct);
}
