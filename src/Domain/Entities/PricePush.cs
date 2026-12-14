using PricePred.Domain.Enums;

namespace PricePred.Domain.Entities;

/// <summary>
/// Outbox row: a decided price that has to reach Dynamics 365. It is written in the same transaction as the decision, so
/// a confirmed price can never be lost between "saved here" and "sent there", and it is delivered by a background job
/// that retries temporary failures. At most one unsettled (Pending or Failed) push exists per product.
/// </summary>
public class PricePush
{
    public Guid Id { get; set; }
    public Guid ProductId { get; set; }

    /// <summary>The product's Dynamics 365 id at the time of the decision.</summary>
    public string ExternalProductId { get; set; } = string.Empty;

    public decimal Price { get; set; }

    /// <summary>The decision that produced this price.</summary>
    public Guid? RecommendationId { get; set; }

    public PricePushStatus Status { get; set; } = PricePushStatus.Pending;
    public int Attempts { get; set; }
    public DateTime CreatedAt { get; set; }

    /// <summary>Earliest time of the next delivery attempt (backoff after a temporary failure).</summary>
    public DateTime NextAttemptAt { get; set; }

    public DateTime? LastAttemptAt { get; set; }

    /// <summary>
    /// Set while a delivery run is sending this push (a lease): no other run may send it until then, and a newer decision
    /// for the product waits until it has passed, so an older price in flight can never arrive after a newer one.
    /// </summary>
    public DateTime? ClaimedUntil { get; set; }

    /// <summary>When it reached a final state: Succeeded, Failed or Superseded.</summary>
    public DateTime? CompletedAt { get; set; }

    public string? LastError { get; set; }

    public bool IsUnsettled => Status.IsUnsettled();
}
