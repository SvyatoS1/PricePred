namespace PricePred.Domain.Enums;

/// <summary>Where a decided price is on its way to Dynamics 365.</summary>
public enum PricePushStatus
{
    /// <summary>Waiting for its first attempt, or for a retry after a temporary failure (see LastError / NextAttemptAt).</summary>
    Pending = 0,

    /// <summary>Dynamics 365 accepted the price.</summary>
    Succeeded = 1,

    /// <summary>Dynamics 365 rejected the price for a reason a retry cannot fix; needs a person (then "retry").</summary>
    Failed = 2,

    /// <summary>A newer decision for the same product replaced this price before it was delivered; it will never be sent.</summary>
    Superseded = 3,
}

public static class PricePushStatusExtensions
{
    /// <summary>
    /// Pending or Failed: the product's local price is newer than what Dynamics 365 has, so a price read from Dynamics
    /// must not overwrite it.
    /// </summary>
    public static bool IsUnsettled(this PricePushStatus status) =>
        status is PricePushStatus.Pending or PricePushStatus.Failed;
}
