using PricePred.Application.Common.Interfaces;

namespace PricePred.Application.Dynamics;

/// <summary>A person fixed what made pushes fail permanently (e.g. a product missing in Dynamics 365): send them again.</summary>
public sealed class RetryFailedPushesUseCase(IPricePushRepository pushes, IPricePushTrigger trigger, TimeProvider time)
{
    /// <returns>How many failed pushes were put back in the queue.</returns>
    public async Task<int> ExecuteAsync(CancellationToken ct = default)
    {
        var requeued = await pushes.RetryFailedAsync(time.GetUtcNow().UtcDateTime, ct);
        if (requeued > 0) trigger.RequestDelivery();
        return requeued;
    }
}
