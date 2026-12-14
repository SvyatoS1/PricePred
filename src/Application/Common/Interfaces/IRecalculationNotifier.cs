namespace PricePred.Application.Common.Interfaces;

/// <summary>Pushes "recalculation finished" to connected dashboards (SignalR in the Web project).</summary>
public interface IRecalculationNotifier
{
    Task NotifyCompletedAsync(int recommendationCount, CancellationToken ct = default);
}
