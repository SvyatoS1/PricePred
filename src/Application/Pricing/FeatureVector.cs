namespace PricePred.Application.Pricing;

/// <summary>
/// Single source of truth (C# side) for the model's feature vector layout.
/// MUST stay identical to <c>FEATURE_NAMES</c> and <c>HISTORY_MONTHS</c> in ml/training (a pytest enforces it).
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

    /// <summary>Months of prior sales behind the historical_avg_* features (and the stock proxy).</summary>
    public const int HistoryMonths = 3;

    public static readonly IReadOnlyList<string> Names = new[]
    {
        "price", "competitor_price", "seasonality", "stock_level", "category_encoded",
        "historical_avg_price", "historical_avg_demand",
    };

    public static int Length => Names.Count;
}
