namespace PricePred.Application.Dynamics;

/// <summary>Tuning of the Dynamics 365 price sync (bound from the "Dynamics" configuration section).</summary>
public sealed class DynamicsSyncOptions
{
    /// <summary>Most pushes one delivery run attempts; the rest wait for the next run.</summary>
    public int PushBatchSize { get; set; } = 200;

    /// <summary>Products per Dynamics 365 price read.</summary>
    public int ImportBatchSize { get; set; } = 100;

    /// <summary>
    /// After this many temporary failures in a row a run stops calling Dynamics 365 (it is evidently down), instead of
    /// waiting for a timeout on every remaining item.
    /// </summary>
    public int MaxConsecutiveFailures { get; set; } = 3;

    /// <summary>Upper limit of the retry backoff (1, 2, 4, ... minutes).</summary>
    public TimeSpan MaxRetryDelay { get; set; } = TimeSpan.FromHours(1);

    /// <summary>
    /// How long after delivering a price the import still distrusts a different price read back from Dynamics 365 for that
    /// product. Commerce channels see a headquarters price change only after the distribution (CDX) jobs run, so for a while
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
        if (PushBatchSize < 1) throw new InvalidOperationException("Dynamics:PushBatchSize must be at least 1.");
        if (ImportBatchSize < 1) throw new InvalidOperationException("Dynamics:ImportBatchSize must be at least 1.");
        if (MaxConsecutiveFailures < 1) throw new InvalidOperationException("Dynamics:MaxConsecutiveFailures must be at least 1.");
        if (MaxRetryDelay <= TimeSpan.Zero) throw new InvalidOperationException("Dynamics:MaxRetryDelay must be positive.");
        if (PushSettleWindow < TimeSpan.Zero) throw new InvalidOperationException("Dynamics:PushSettleWindow cannot be negative.");
        if (PushClaimDuration <= TimeSpan.Zero) throw new InvalidOperationException("Dynamics:PushClaimDuration must be positive.");
        if (MaxRunDuration <= TimeSpan.Zero) throw new InvalidOperationException("Dynamics:MaxRunDuration must be positive.");
    }
}
