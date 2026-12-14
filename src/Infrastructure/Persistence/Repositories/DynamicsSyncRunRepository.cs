using Microsoft.EntityFrameworkCore;
using PricePred.Application.Common.Interfaces;
using PricePred.Domain.Entities;

namespace PricePred.Infrastructure.Persistence.Repositories;

internal sealed class DynamicsSyncRunRepository(AppDbContext db) : IDynamicsSyncRunRepository
{
    public async Task AddAsync(DynamicsSyncRun run, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(run);
        db.DynamicsSyncRuns.Add(run);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        finally
        {
            db.Entry(run).State = EntityState.Detached;
        }
    }

    public Task<DynamicsSyncRun?> GetLatestAsync(CancellationToken ct = default) =>
        db.DynamicsSyncRuns.AsNoTracking()
            .OrderByDescending(r => r.FinishedAt).ThenByDescending(r => r.Id)
            .FirstOrDefaultAsync(ct);

    public Task<DynamicsSyncRun?> GetLatestSuccessfulAsync(CancellationToken ct = default) =>
        db.DynamicsSyncRuns.AsNoTracking()
            .Where(r => r.Succeeded)
            .OrderByDescending(r => r.FinishedAt).ThenByDescending(r => r.Id)
            .FirstOrDefaultAsync(ct);
}
