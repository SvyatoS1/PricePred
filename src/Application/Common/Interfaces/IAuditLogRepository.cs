using PricePred.Application.Recommendations;
using PricePred.Domain.Entities;

namespace PricePred.Application.Common.Interfaces;

public interface IAuditLogRepository
{
    /// <summary>Append-only by design: this interface must never expose Update or Delete.</summary>
    Task AppendAsync(AuditLogEntry entry);

    /// <summary>Read-only history of a product's price changes, newest first.</summary>
    Task<IReadOnlyList<AuditLogItem>> GetForProductAsync(Guid productId, int take = 100, CancellationToken ct = default);
}
