namespace PricePred.Application.Pricing;

/// <summary>
/// Single source of truth (C# side) for the model's feature vector layout.
/// MUST stay identical to <c>FEATURE_NAMES</c>, <c>HISTORY_MONTHS</c> and <c>RECENT_DAYS</c> in ml/training (a pytest enforces it).
/// Changing it requires retraining and bumps ModelVersion.
/// </summary>
public static class FeatureVector
{
    public const int PriceIndex = 0;
    public const int CompetitorPriceIndex = 1;
    public const int SeasonalityIndex = 2;
    public const int StockLevelIndex = 3;
    public const int CategoryIndex = 4;
    public const int HistoricalAvgPriceIndex = 5;
    public const int HistoricalAvgDemandIndex = 6;
    public const int DemandLag1Index = 7;
    public const int DemandLag2Index = 8;
    public const int DemandLag3Index = 9;
    public const int DemandMean6Index = 10;
    public const int MonthsSinceFirstSaleIndex = 11;
    public const int ActiveShare3Index = 12;
    public const int DemandLast7DaysIndex = 13;

    /// <summary>Months of prior sales behind the historical_avg_* features (and the stock proxy).</summary>
    public const int HistoryMonths = 3;

    /// <summary>Months behind demand_mean6.</summary>
    public const int LongHistoryMonths = 6;

    /// <summary>Months behind active_share3.</summary>
    public const int ActivityMonths = 3;

    /// <summary>Days behind demand_last_7_days: the units sold in the days just before the month starts.</summary>
    public const int RecentDays = 7;

    public static readonly IReadOnlyList<string> Names = new[]
    {
        "price", "competitor_price", "seasonality", "stock_level", "category_encoded",
        "historical_avg_price", "historical_avg_demand",
        "demand_lag1", "demand_lag2", "demand_lag3", "demand_mean6", "months_since_first_sale", "active_share3",
        "demand_last_7_days",
    };

    public static int Length => Names.Count;
}
