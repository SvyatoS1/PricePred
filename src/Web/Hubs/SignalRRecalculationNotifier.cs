using Microsoft.AspNetCore.SignalR;
using PricePred.Application.Common.Interfaces;
using PricePred.Web.Dashboard;

namespace PricePred.Web.Hubs;

/// <summary>Tells everyone a recalculation finished: external clients through the hub, the Blazor dashboard in-process.</summary>
internal sealed class SignalRRecalculationNotifier : IRecalculationNotifier
{
    /// <summary>
    /// Every open dashboard re-queries when it hears this. A stalled circuit must not hold up the job's completion
    /// (nor the hub push), so the in-process fan-out gets a bounded amount of time.
    /// </summary>
    internal static readonly TimeSpan DefaultInProcessTimeout = TimeSpan.FromSeconds(10);

    private readonly IHubContext<PricingHub> _hub;
    private readonly RecalculationEvents _events;
    private readonly TimeSpan _inProcessTimeout;

    public SignalRRecalculationNotifier(IHubContext<PricingHub> hub, RecalculationEvents events)
        : this(hub, events, DefaultInProcessTimeout) { }

    internal SignalRRecalculationNotifier(IHubContext<PricingHub> hub, RecalculationEvents events, TimeSpan inProcessTimeout)
    {
        _hub = hub;
        _events = events;
        _inProcessTimeout = inProcessTimeout;
    }

    public async Task NotifyCompletedAsync(int recommendationCount, CancellationToken ct = default)
    {
        await _hub.Clients.All.SendAsync(PricingHub.RecalculationCompleted, recommendationCount, ct);

        try
        {
            await _events.RaiseAsync(recommendationCount).WaitAsync(_inProcessTimeout, ct);
        }
        catch (TimeoutException)
        {
            // Some dashboards are slow to react; they will still show the new data on their next interaction. Not worth failing the job.
        }
    }
}
