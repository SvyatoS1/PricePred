namespace PricePred.Web.Dashboard;

/// <summary>
/// In-process "a recalculation finished" signal for the Blazor dashboard. Blazor Server already pushes UI updates over its
/// own SignalR circuit, so components subscribe here instead of opening a second connection back to this same server
/// (which would need the user's auth cookie). External clients still receive the same event through the /pricingHub hub.
/// </summary>
public sealed class RecalculationEvents
{
    private readonly object _gate = new();
    private Func<int, Task>? _handlers;

    public IDisposable Subscribe(Func<int, Task> handler)
    {
        lock (_gate) _handlers += handler;
        return new Subscription(this, handler);
    }

    /// <summary>Calls every subscriber; one failing or slow subscriber (e.g. a closed circuit) never affects the others.</summary>
    public async Task RaiseAsync(int recommendationCount)
    {
        Func<int, Task>? snapshot;
        lock (_gate) snapshot = _handlers;
        if (snapshot is null) return;

        await Task.WhenAll(snapshot.GetInvocationList().Cast<Func<int, Task>>().Select(async handler =>
        {
            try { await handler(recommendationCount); }
            catch (Exception) { /* a dead circuit must not break the notification for everyone else */ }
        }));
    }

    private sealed class Subscription(RecalculationEvents owner, Func<int, Task> handler) : IDisposable
    {
        public void Dispose()
        {
            lock (owner._gate) owner._handlers -= handler;
        }
    }
}
