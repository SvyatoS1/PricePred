using Hangfire;
using Microsoft.Extensions.Logging;
using PricePred.Application.Common.Interfaces;

namespace PricePred.Infrastructure.Jobs;

/// <summary>Queues an immediate delivery run, so a confirmed price reaches Dynamics 365 in seconds rather than at the next minute.</summary>
internal sealed class HangfirePricePushTrigger(IBackgroundJobClient jobs, ILogger<HangfirePricePushTrigger> logger) : IPricePushTrigger
{
    public void RequestDelivery()
    {
        try
        {
            jobs.Enqueue<DynamicsPushJob>(j => j.RunAsync(CancellationToken.None));
        }
        catch (Exception ex)
        {
            // The decision is already committed and its push is in the outbox: the scheduled run delivers it anyway.
            logger.LogWarning(ex, "Could not queue an immediate Dynamics 365 price push; the scheduled run will deliver it");
        }
    }
}

/// <summary>Without a background job server (tests, Hangfire disabled) delivery waits for whoever runs the push use case.</summary>
internal sealed class ScheduledOnlyPricePushTrigger : IPricePushTrigger
{
    public void RequestDelivery()
    {
    }
}
