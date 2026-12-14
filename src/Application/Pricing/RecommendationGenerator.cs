using PricePred.Application.Common.Interfaces;
using PricePred.Application.Common.Models;
using PricePred.Domain.Entities;
using PricePred.Domain.Enums;

namespace PricePred.Application.Pricing;

/// <summary>
/// Slice 1 + 3 for a single product: feature vector → demand forecast → grid-search optimum along the category's measured
/// elasticity → guardrails → SHAP lookup.
/// Every recommended price passes through <see cref="IPriceGuardrailService"/> before it leaves this class.
/// </summary>
public sealed class RecommendationGenerator : IRecommendationGenerator
{
    private readonly PriceOptimizer _optimizer;
    private readonly FeatureVectorBuilder _featureBuilder;
    private readonly IDemandForecastService _forecast;
    private readonly IPriceGuardrailService _guardrails;
    private readonly IShapProvider _shap;
    private readonly CategoryElasticities _elasticities;
    private readonly string _modelVersion;

    public RecommendationGenerator(
        PriceOptimizer optimizer, FeatureVectorBuilder featureBuilder, IDemandForecastService forecast,
        IPriceGuardrailService guardrails, IShapProvider shap, CategoryElasticities elasticities, string modelVersion)
    {
        _optimizer = optimizer ?? throw new ArgumentNullException(nameof(optimizer));
        _featureBuilder = featureBuilder ?? throw new ArgumentNullException(nameof(featureBuilder));
        _forecast = forecast ?? throw new ArgumentNullException(nameof(forecast));
        _guardrails = guardrails ?? throw new ArgumentNullException(nameof(guardrails));
        _shap = shap ?? throw new ArgumentNullException(nameof(shap));
        _elasticities = elasticities ?? throw new ArgumentNullException(nameof(elasticities));
        _modelVersion = modelVersion ?? throw new ArgumentNullException(nameof(modelVersion));
    }

    public PriceRecommendation Generate(Product product, ProductSignals signals, DateOnly asOf)
    {
        ArgumentNullException.ThrowIfNull(product);
        ArgumentNullException.ThrowIfNull(signals);

        // Missing market data falls back to the product's own price, exactly as the training data did.
        var baseFeatures = _featureBuilder.Build(
            product.CurrentPrice, signals.CompetitorPrice ?? product.CurrentPrice, asOf, signals.StockLevel, product.Category,
            signals.HistoricalAvgPrice ?? product.CurrentPrice, signals.HistoricalAvgDemand, signals.PastSales ?? PastSales.None);

        var elasticity = _elasticities.For(product.Category);
        var recommendation = _optimizer.OptimizePrice(product, baseFeatures, _forecast, elasticity);
        var bounds = PriceGuardrailService.ComputeFeasibleBounds(product, product.CurrentPrice);

        // The search already stayed inside the feasible corridor, so this is a safety net that only acts on a
        // constraint conflict (or a bug). It still runs for every price: guardrails are never bypassed.
        var guardrail = _guardrails.Validate(product, recommendation.RecommendedPrice, product.CurrentPrice);
        if (guardrail.IsAdjusted)
        {
            // The demand attached to a recommendation must belong to the price it carries.
            recommendation.PredictedDemand = PriceOptimizer.DemandAt(
                _forecast.PredictDemand(baseFeatures), guardrail.Price, product.CurrentPrice, elasticity);
            recommendation.Status = RecommendationStatus.SystemAdjusted;
            recommendation.GuardrailReason = guardrail.Reason;
        }

        recommendation.RecommendedPrice = guardrail.Price;
        recommendation.ShapValuesJson = RecommendationExplanation.Build(
            _shap.GetShapJson(product.ExternalId), bounds, recommendation.ConstraintBound, product.IsEmergencyDeficit);
        recommendation.ModelVersion = _modelVersion;
        return recommendation;
    }
}
