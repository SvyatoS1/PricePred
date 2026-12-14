using PricePred.Domain.Entities;

namespace PricePred.Application.Common.Interfaces;

/// <summary>History of the Dynamics 365 price import runs. Append-only.</summary>
public interface IDynamicsSyncRunRepository
{
    Task AddAsync(DynamicsSyncRun run, CancellationToken ct = default);

    Task<DynamicsSyncRun?> GetLatestAsync(CancellationToken ct = default);

    Task<DynamicsSyncRun?> GetLatestSuccessfulAsync(CancellationToken ct = default);
}
