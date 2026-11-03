using PricePred.Application.Common.Interfaces;
using PricePred.Domain.Entities;
using PricePred.Domain.Enums;

namespace PricePred.Application.Pricing;

/// <summary>
/// Grid-searches the profit-maximizing price (the RF demand function is piecewise-constant, so no closed-form optimum
/// exists) INSIDE the feasible corridor from <see cref="PriceGuardrailService.ComputeFeasibleBounds"/>, and derives the
/// demand elasticity at the current price as a byproduct. Searching only the feasible corridor means the result is the
/// best price the rules allow (not a clamped global optimum) and costs a fraction of the inference calls.
/// If the best price lands exactly on an edge of the corridor the recommendation is flagged (IsConstraintBinding):
/// the model would go further, policy stops it. No extra search is needed to detect that.
/// Stateless and thread-safe: safe to call in parallel across products, provided the forecast service is.
/// </summary>
public sealed class PriceOptimizer
{
    public const decimal DefaultPriceStep = 1.00m;

    private readonly decimal _priceStep;
    private readonly TimeProvider _timeProvider;

    public PriceOptimizer(decimal priceStep = DefaultPriceStep, TimeProvider? timeProvider = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(priceStep, 0m);
        _priceStep = priceStep;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public PriceRecommendation OptimizePrice(
        Product product, float[] baseFeatures, IDemandForecastService forecastService)
    {
        ArgumentNullException.ThrowIfNull(product);
        ArgumentNullException.ThrowIfNull(baseFeatures);
        ArgumentNullException.ThrowIfNull(forecastService);
        if (baseFeatures.Length == 0)
            throw new ArgumentException("Feature vector must not be empty.", nameof(baseFeatures));

        var bounds = PriceGuardrailService.ComputeFeasibleBounds(product, product.CurrentPrice);

        decimal bestPrice = bounds.Lower;
        double bestProfit = double.MinValue;
        var demandCurve = new List<(decimal Price, float Demand)>();

        foreach (var price in SearchGrid(bounds, product.CurrentPrice))
        {
            float[] features = ReplacePriceFeature(baseFeatures, price);
            float predictedDemand = forecastService.PredictDemand(features);
            demandCurve.Add((price, predictedDemand));

            double profit = (double)(price - product.Cost) * predictedDemand;
            if (profit > bestProfit) { bestProfit = profit; bestPrice = price; }
        }

        decimal elasticity = CalculateElasticity(demandCurve, product.CurrentPrice);
        var bestPoint = demandCurve.First(d => d.Price == bestPrice);

        return new PriceRecommendation
        {
            Id = Guid.NewGuid(),
            ProductId = product.Id,
            BasePrice = product.CurrentPrice,
            RecommendedPrice = bestPrice,
            PredictedDemand = bestPoint.Demand,
            ElasticityCoefficient = elasticity,
            ConstraintBound = BindingBound(bounds, bestPrice),
            Status = RecommendationStatus.PendingReview,
            CreatedAt = _timeProvider.GetUtcNow().UtcDateTime,
        };
    }

    /// <summary>
    /// Point elasticity (%ΔQ / %ΔP) between the grid point nearest the current price and the next one up.
    /// The gap to the next point is used as is: the corridor's upper bound is appended to the grid and need not be a
    /// full step away.
    /// </summary>
    public decimal CalculateElasticity(IReadOnlyList<(decimal Price, float Demand)> curve, decimal currentPrice)
    {
        ArgumentNullException.ThrowIfNull(curve);
        if (curve.Count == 0) return 0m;

        var basePoint = curve.OrderBy(c => Math.Abs(c.Price - currentPrice)).First();
        var above = curve.Where(c => c.Price > basePoint.Price).ToList();
        if (above.Count == 0 || basePoint.Demand == 0) return 0m;
        var nextPoint = above.MinBy(c => c.Price);

        double demandChangePct = ((double)nextPoint.Demand - basePoint.Demand) / basePoint.Demand;
        double priceChangePct = (double)(nextPoint.Price - basePoint.Price) / (double)basePoint.Price;
        return (decimal)(demandChangePct / priceChangePct);
    }

    /// <summary>Lower bound, then every step up, always ending on the upper bound; plus the current price if it is inside.</summary>
    private IEnumerable<decimal> SearchGrid(FeasibleBounds bounds, decimal currentPrice)
    {
        var points = new SortedSet<decimal> { bounds.Lower, bounds.Upper };
        for (var price = bounds.Lower + _priceStep; price < bounds.Upper; price += _priceStep) points.Add(price);
        if (currentPrice >= bounds.Lower && currentPrice <= bounds.Upper) points.Add(currentPrice); // exact elasticity base
        return points;
    }

    private static PriceBound? BindingBound(FeasibleBounds bounds, decimal bestPrice)
    {
        if (!bounds.IsFeasible) return PriceBound.Lower; // margin floor wins: the other rules are being overridden
        if (bestPrice == bounds.Upper) return PriceBound.Upper;
        if (bestPrice == bounds.Lower) return PriceBound.Lower;
        return null;
    }

    private static float[] ReplacePriceFeature(float[] baseFeatures, decimal price)
    {
        var features = (float[])baseFeatures.Clone();
        features[FeatureVector.PriceIndex] = (float)price;
        return features;
    }
}
