namespace PricePred.Application.Common.Interfaces;

/// <summary>
/// Asks for queued prices to be delivered to Dynamics 365 now instead of at the next scheduled run.
/// Best effort: implementations must never throw, because the scheduled delivery picks the push up anyway.
/// </summary>
public interface IPricePushTrigger
{
    void RequestDelivery();
}
