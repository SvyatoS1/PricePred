namespace PricePred.Application.Dynamics;

/// <summary>Tuning of the ERP price sync (bound from the "Erp" configuration section).</summary>
public sealed class ErpSyncOptions
{
    /// <summary>Most pushes one delivery run attempts; the rest wait for the next run.</summary>
    public int PushBatchSize { get; set; } = 200;

    /// <summary>Products per ERP price read.</summary>
    public int ImportBatchSize { get; set; } = 100;

    /// <summary>
    /// After this many temporary failures in a row a run stops calling the ERP (it is evidently down), instead of
    /// waiting for a timeout on every remaining item.
    /// </summary>
    public int MaxConsecutiveFailures { get; set; } = 3;

    /// <summary>Upper limit of the retry backoff (1, 2, 4, ... minutes).</summary>
    public TimeSpan MaxRetryDelay { get; set; } = TimeSpan.FromHours(1);

    /// <summary>
    /// How long after delivering a price the import still distrusts a different price read back from the ERP for that
    /// product. Some systems (Dynamics 365 Commerce channels, via distribution jobs) show a price change only after a delay, so for a while
    /// a read can return the old price; applying it would silently undo the manager's decision.
    /// </summary>
    public TimeSpan PushSettleWindow { get; set; } = TimeSpan.FromHours(2);

    /// <summary>
    /// How long a delivery run may hold a push while sending it. Must exceed the longest possible send (token request plus
    /// the price request, each bounded by the HTTP timeout): a newer price for the product is held back until it has passed.
    /// </summary>
    public TimeSpan PushClaimDuration { get; set; } = TimeSpan.FromMinutes(3);

    /// <summary>A delivery run stops starting new sends after this long; the rest waits for the next run.</summary>
    public TimeSpan MaxRunDuration { get; set; } = TimeSpan.FromMinutes(5);

    public void Validate()
    {
        if (PushBatchSize < 1) throw new InvalidOperationException("Erp:PushBatchSize must be at least 1.");
        if (ImportBatchSize < 1) throw new InvalidOperationException("Erp:ImportBatchSize must be at least 1.");
        if (MaxConsecutiveFailures < 1) throw new InvalidOperationException("Erp:MaxConsecutiveFailures must be at least 1.");
        if (MaxRetryDelay <= TimeSpan.Zero) throw new InvalidOperationException("Erp:MaxRetryDelay must be positive.");
        if (PushSettleWindow < TimeSpan.Zero) throw new InvalidOperationException("Erp:PushSettleWindow cannot be negative.");
        if (PushClaimDuration <= TimeSpan.Zero) throw new InvalidOperationException("Erp:PushClaimDuration must be positive.");
        if (MaxRunDuration <= TimeSpan.Zero) throw new InvalidOperationException("Erp:MaxRunDuration must be positive.");
    }
}
