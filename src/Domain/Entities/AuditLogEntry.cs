using PricePred.Domain.Enums;

namespace PricePred.Domain.Entities;

/// <summary>Immutable record of a price change. Append-only: never updated or deleted.</summary>
public class AuditLogEntry
{
    public long Id { get; set; }
    public Guid ProductId { get; set; }
    public decimal OldPrice { get; set; }
    public decimal NewPrice { get; set; }
    public AuditSource Source { get; set; }
    public string? ModelVersion { get; set; }
    public DateTime Timestamp { get; set; }

    /// <summary>Acting user; null when the change was made by the model or guardrail system.</summary>
    public Guid? UserId { get; set; }
}
