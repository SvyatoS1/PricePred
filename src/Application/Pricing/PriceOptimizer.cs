using PricePred.Application.Common.Interfaces;
using PricePred.Domain.Entities;
using PricePred.Domain.Enums;

namespace PricePred.Application.Pricing;

/// <summary>
/// Grid-searches the profit-maximizing price INSIDE the feasible corridor from
/// <see cref="PriceGuardrailService.ComputeFeasibleBounds"/>.
/// <para>
/// Demand at a candidate price is the forest's forecast at the current price, moved along the product category's measured
/// elasticity: d(p) = d(p0) * (p / p0)^e. The forest predicts how much a product will sell, but it learns its price effect
/// from comparing products with each other, so it cannot say what happens when one product's price moves. The forest is
/// therefore asked once per product. One consequence is deliberate: because d(p0) only scales the curve, the chosen price
/// depends on cost, elasticity and the limits, while the forecast decides the expected volume and profit.
/// </para>
/// <para>
/// Raises are also capped by a business rule: the price may not go so high that expected units fall by more than the
/// configured share. It is not a guardrail: it shapes what is recommended, and a manager may still enter a higher price.
/// The hard rules win over it: it never pushes the price below the corridor. It is off during an emergency deficit
/// (<see cref="Product.IsEmergencyDeficit"/>): then fewer units is the point of a raise.
/// </para>
/// If the best price lands on a limit the recommendation is flagged (IsConstraintBinding): profit alone would go further.
/// Stateless and thread-safe: safe to call in parallel across products, provided the forecast service is.
/// </summary>
public sealed class PriceOptimizer
{
    public const decimal DefaultPriceStep = 1.00m;
    public const decimal DefaultMaxVolumeLoss = 0.05m;

    private readonly decimal _priceStep;
    private readonly decimal _maxVolumeLoss;
    private readonly TimeProvider _timeProvider;

    /// <param name="priceStep">Grid step, in the product's currency.</param>
    /// <param name="maxVolumeLoss">Largest expected drop in units a raise may cause, as a fraction in (0, 1]; 1 switches the limit off.</param>
    /// <param name="timeProvider">Clock for CreatedAt.</param>
    public PriceOptimizer(decimal priceStep = DefaultPriceStep, decimal maxVolumeLoss = DefaultMaxVolumeLoss, TimeProvider? timeProvider = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(priceStep, 0m);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxVolumeLoss, 0m);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxVolumeLoss, 1m);
        _priceStep = priceStep;
        _maxVolumeLoss = maxVolumeLoss;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public PriceRecommendation OptimizePrice(
        Product product, float[] baseFeatures, IDemandForecastService forecastService, double elasticity)
    {
        ArgumentNullException.ThrowIfNull(product);
        ArgumentNullException.ThrowIfNull(baseFeatures);
        ArgumentNullException.ThrowIfNull(forecastService);
        if (baseFeatures.Length == 0)
            throw new ArgumentException("Feature vector must not be empty.", nameof(baseFeatures));
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(elasticity, 0d);

        var bounds = PriceGuardrailService.ComputeFeasibleBounds(product, product.CurrentPrice);
        float baseDemand = forecastService.PredictDemand(WithPrice(baseFeatures, product.CurrentPrice));
        decimal searchUpper = product.IsEmergencyDeficit ? bounds.Upper : SearchUpper(bounds, product.CurrentPrice, elasticity);

        decimal bestPrice = bounds.Lower;
        double bestProfit = double.MinValue;
        foreach (var price in SearchGrid(bounds.Lower, searchUpper, product.CurrentPrice))
        {
            // Per unit of forecast: the best price must not depend on the forecast's scale, and a zero forecast has no profit to compare.
            double profit = (double)(price - product.Cost) * DemandMultiplier(price, product.CurrentPrice, elasticity);
            if (profit > bestProfit) { bestProfit = profit; bestPrice = price; }
        }

        return new PriceRecommendation
        {
            Id = Guid.NewGuid(),
            ProductId = product.Id,
            BasePrice = product.CurrentPrice,
            RecommendedPrice = bestPrice,
            PredictedDemand = DemandAt(baseDemand, bestPrice, product.CurrentPrice, elasticity),
            ElasticityCoefficient = (decimal)elasticity,
            ConstraintBound = BindingBound(bounds, searchUpper, bestPrice),
            Status = RecommendationStatus.PendingReview,
            CreatedAt = _timeProvider.GetUtcNow().UtcDateTime,
        };
    }

    /// <summary>The forecast at the current price, moved along the elasticity to <paramref name="price"/>.</summary>
    public static float DemandAt(float baseDemand, decimal price, decimal currentPrice, double elasticity) =>
        (float)(baseDemand * DemandMultiplier(price, currentPrice, elasticity));

    public static float[] WithPrice(float[] features, decimal price)
    {
        var copy = (float[])features.Clone();
        copy[FeatureVector.PriceIndex] = (float)price;
        return copy;
    }

    private static double DemandMultiplier(decimal price, decimal currentPrice, double elasticity) =>
        Math.Pow((double)price / (double)currentPrice, elasticity);

    /// <summary>
    /// The corridor's top, lowered to the highest price at which expected units stay within the volume limit:
    /// (p / p0)^e = 1 - limit. Rounded down to the cent so the limit holds, and never below the corridor's bottom.
    /// </summary>
    private decimal SearchUpper(FeasibleBounds bounds, decimal currentPrice, double elasticity)
    {
        double ratio = Math.Pow(1d - (double)_maxVolumeLoss, 1d / elasticity); // limit 1 -> 0^(negative) -> +infinity
        double limit = (double)currentPrice * ratio;
        if (limit >= (double)bounds.Upper) return bounds.Upper;

        decimal rounded = Math.Floor((decimal)limit * 100m) / 100m;
        return Math.Max(bounds.Lower, rounded);
    }

    /// <summary>Lower bound, then every step up, always ending on the upper bound; plus the current price if it is inside.</summary>
    private IEnumerable<decimal> SearchGrid(decimal lower, decimal upper, decimal currentPrice)
    {
        var points = new SortedSet<decimal> { lower, upper };
        for (var price = lower + _priceStep; price < upper; price += _priceStep) points.Add(price);
        if (currentPrice >= lower && currentPrice <= upper) points.Add(currentPrice); // "no change" is always a candidate
        return points;
    }

    private static PriceBound? BindingBound(FeasibleBounds bounds, decimal searchUpper, decimal bestPrice)
    {
        if (!bounds.IsFeasible) return PriceBound.Lower; // margin floor wins: the other rules are being overridden
        if (bestPrice == bounds.Upper) return PriceBound.Upper;
        if (bestPrice == bounds.Lower) return PriceBound.Lower;
        if (bestPrice == searchUpper) return PriceBound.VolumeCap;
        return null;
    }
}
