namespace PricePred.Application.Common.Models;

/// <summary>Per-product inputs to the feature vector that are not stored on the product itself.</summary>
/// <param name="CompetitorPrice">Mean of each competitor's latest observed price; null when none is known.</param>
/// <param name="StockLevel">On-hand stock (or a proxy derived from the recent sales run-rate).</param>
/// <param name="HistoricalAvgPrice">Unit-weighted mean price over the previous months; null when no units were sold in them.</param>
/// <param name="HistoricalAvgDemand">Mean monthly demand over the previous months; 1.0 when there is no history (as in training).</param>
public sealed record ProductSignals(
    decimal? CompetitorPrice, float StockLevel, decimal? HistoricalAvgPrice = null, float HistoricalAvgDemand = ProductSignals.NoHistoryDemand)
{
    /// <summary>Training filled products without any history with a run-rate of one unit per month.</summary>
    public const float NoHistoryDemand = 1f;
}
