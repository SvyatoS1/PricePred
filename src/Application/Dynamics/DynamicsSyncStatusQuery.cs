using PricePred.Application.Common.Interfaces;
using PricePred.Domain.Entities;

namespace PricePred.Application.Dynamics;

/// <param name="LastImport">The most recent price import run, successful or not (null: never ran).</param>
/// <param name="LastSuccessfulImportAt">When prices were last read completely: the age of the "last known good" data.</param>
public sealed record DynamicsSyncStatus(DynamicsSyncRun? LastImport, DateTime? LastSuccessfulImportAt, PricePushSummary Pushes)
{
    /// <summary>The latest import failed (fully or partly): the dashboard works on older prices.</summary>
    public bool ImportIsFailing => LastImport is { Succeeded: false };
}

/// <summary>What the dashboard shows about the Dynamics 365 sync.</summary>
public sealed class DynamicsSyncStatusQuery(IPricePushRepository pushes, IDynamicsSyncRunRepository runs)
{
    public async Task<DynamicsSyncStatus> GetAsync(CancellationToken ct = default)
    {
        var lastImport = await runs.GetLatestAsync(ct);
        var lastSuccess = lastImport is { Succeeded: true } ? lastImport : await runs.GetLatestSuccessfulAsync(ct);
        return new DynamicsSyncStatus(lastImport, lastSuccess?.FinishedAt, await pushes.GetSummaryAsync(ct));
    }
}
