namespace PricePred.Application.Common.Models;

/// <summary>Per-product inputs to the feature vector that are not stored on the product itself.</summary>
/// <param name="CompetitorPrice">Mean of each competitor's latest observed price; null when none is known.</param>
/// <param name="StockLevel">On-hand stock (or a proxy derived from the recent sales run-rate).</param>
/// <param name="HistoricalAvgPrice">Unit-weighted mean price over the previous months; null when no units were sold in them.</param>
/// <param name="HistoricalAvgDemand">Mean monthly demand over the previous months; 1.0 when there is no history (as in training).</param>
/// <param name="PastSales">The product's recent sales pattern; all zeros when there is no history (as in training).</param>
public sealed record ProductSignals(
    decimal? CompetitorPrice, float StockLevel, decimal? HistoricalAvgPrice = null, float HistoricalAvgDemand = ProductSignals.NoHistoryDemand,
    PastSales? PastSales = null)
{
    /// <summary>Training filled products without any history with a run-rate of one unit per month.</summary>
    public const float NoHistoryDemand = 1f;
}

/// <summary>Sales pattern from months before the current one; see add_lag_features in ml/training for the exact definitions.</summary>
/// <param name="Lag1">Units sold last month.</param>
/// <param name="Lag2">Units sold two months ago.</param>
/// <param name="Lag3">Units sold three months ago.</param>
/// <param name="Mean6">Mean monthly units over up to six previous months, counting only months since the first sale.</param>
/// <param name="MonthsSinceFirstSale">Whole calendar months since the first sale; 0 in its month and without any sale.</param>
/// <param name="ActiveShare3">Share of up to three previous months, since the first sale, with any sale.</param>
/// <param name="UnitsLast7Days">Units sold in the <see cref="Pricing.FeatureVector.RecentDays"/> days before the current month starts.</param>
public sealed record PastSales(
    float Lag1, float Lag2, float Lag3, float Mean6, float MonthsSinceFirstSale, float ActiveShare3, float UnitsLast7Days = 0f)
{
    public static readonly PastSales None = new(0f, 0f, 0f, 0f, 0f, 0f);
}
