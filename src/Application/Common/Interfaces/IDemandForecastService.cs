namespace PricePred.Application.Common.Interfaces;

public interface IDemandForecastService
{
    /// <summary>
    /// Predicts demand for one feature vector. Order is fixed and shared with ml/training:
    /// price, competitor_price, seasonality, stock_level, category_encoded.
    /// </summary>
    float PredictDemand(float[] featureVector);
}
