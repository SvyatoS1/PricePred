using PricePred.Application.Common.Models;

namespace PricePred.Application.Pricing;

/// <summary>
/// Assembles the model input in the exact order shared with ml/training (see <see cref="FeatureVector.Names"/>).
/// Seasonality and category lookups come from the artifacts the training pipeline ships with the model.
/// </summary>
public sealed class FeatureVectorBuilder
{
    public const string UnknownCategory = "unknown";
    private const float NeutralSeasonality = 1f;

    private readonly IReadOnlyDictionary<int, float> _seasonalityByMonth;
    private readonly IReadOnlyDictionary<string, int> _categoryEncoding;

    public FeatureVectorBuilder(
        IReadOnlyDictionary<int, float> seasonalityByMonth, IReadOnlyDictionary<string, int> categoryEncoding)
    {
        _seasonalityByMonth = seasonalityByMonth ?? throw new ArgumentNullException(nameof(seasonalityByMonth));
        _categoryEncoding = categoryEncoding ?? throw new ArgumentNullException(nameof(categoryEncoding));
    }

    public float[] Build(
        decimal price, decimal competitorPrice, DateOnly date, float stockLevel, string category,
        decimal historicalAvgPrice, float historicalAvgDemand, PastSales pastSales)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(price, 0m);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(competitorPrice, 0m);
        ArgumentOutOfRangeException.ThrowIfNegative(stockLevel);
        ArgumentNullException.ThrowIfNull(category);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(historicalAvgPrice, 0m);
        ArgumentOutOfRangeException.ThrowIfNegative(historicalAvgDemand);
        ArgumentNullException.ThrowIfNull(pastSales);

        var vector = new float[FeatureVector.Length];
        vector[FeatureVector.PriceIndex] = (float)price;
        vector[FeatureVector.CompetitorPriceIndex] = (float)competitorPrice;
        vector[FeatureVector.SeasonalityIndex] = _seasonalityByMonth.GetValueOrDefault(date.Month, NeutralSeasonality);
        vector[FeatureVector.StockLevelIndex] = stockLevel;
        vector[FeatureVector.CategoryIndex] = EncodeCategory(category);
        vector[FeatureVector.HistoricalAvgPriceIndex] = (float)historicalAvgPrice;
        vector[FeatureVector.HistoricalAvgDemandIndex] = historicalAvgDemand;
        vector[FeatureVector.DemandLag1Index] = pastSales.Lag1;
        vector[FeatureVector.DemandLag2Index] = pastSales.Lag2;
        vector[FeatureVector.DemandLag3Index] = pastSales.Lag3;
        vector[FeatureVector.DemandMean6Index] = pastSales.Mean6;
        vector[FeatureVector.MonthsSinceFirstSaleIndex] = pastSales.MonthsSinceFirstSale;
        vector[FeatureVector.ActiveShare3Index] = pastSales.ActiveShare3;
        vector[FeatureVector.DemandLast7DaysIndex] = pastSales.UnitsLast7Days;
        return vector;
    }

    private int EncodeCategory(string category)
    {
        if (_categoryEncoding.TryGetValue(category, out var code)) return code;
        if (_categoryEncoding.TryGetValue(UnknownCategory, out var unknown)) return unknown;
        throw new ArgumentException($"Category '{category}' is not in the model's encoding and no '{UnknownCategory}' fallback exists.", nameof(category));
    }
}
