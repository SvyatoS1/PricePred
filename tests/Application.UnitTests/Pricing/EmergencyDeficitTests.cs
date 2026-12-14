using System.Text.Json;
using NSubstitute;
using PricePred.Application.Administration;
using PricePred.Application.Common.Interfaces;
using PricePred.Application.Pricing;
using PricePred.Domain.Entities;
using PricePred.Domain.Enums;
using PricePred.Domain.ValueObjects;

namespace PricePred.Application.UnitTests.Pricing;

/// <summary>The emergency-deficit rule: wider change, higher ceiling, no volume limit; the margin floor and MinPrice unchanged.</summary>
public class EmergencyDeficitTests
{
    private static Product Product(bool deficit, decimal multiplier = 1.5m, decimal cost = 50m, decimal current = 100m,
        decimal min = 80m, decimal max = 110m, decimal maxChange = 0.10m, decimal minMargin = 0.15m) => new()
    {
        Id = Guid.NewGuid(), Cost = cost, CurrentPrice = current, MinPrice = min, MaxPrice = max,
        MaxPriceChangePercent = maxChange, MinMarginThreshold = minMargin,
        IsEmergencyDeficit = deficit, EmergencyCeilingMultiplier = multiplier,
    };

    private static IDemandForecastService Forecast()
    {
        var service = Substitute.For<IDemandForecastService>();
        service.PredictDemand(Arg.Any<float[]>()).Returns(100f);
        return service;
    }

    // ---- the corridor ----

    [Fact]
    public void Bounds_WithoutDeficit_AreUnchanged_AndIgnoreTheMultiplier()
    {
        var b = PriceGuardrailService.ComputeFeasibleBounds(Product(deficit: false, multiplier: 3m), 100m);

        Assert.Equal(90m, b.Lower);
        Assert.Equal(110m, b.Upper);   // min(+10 %, MaxPrice 110)
    }

    [Fact]
    public void Bounds_InDeficit_DoubleTheChange_AndRaiseTheCeilingToTheMultiplier()
    {
        var b = PriceGuardrailService.ComputeFeasibleBounds(Product(deficit: true, max: 200m), 100m);

        Assert.Equal(80m, b.Lower);    // -20 % would be 80; MinPrice is also 80
        Assert.Equal(120m, b.Upper);   // +20 %, inside the ceiling 300
        Assert.Equal(120m, b.ChangeUpper);
    }

    [Fact]
    public void Bounds_InDeficit_TheEmergencyCeilingCapsTheRaise()
    {
        // +20 % would be 120; MaxPrice 104 * 1.1 = 114.40
        var b = PriceGuardrailService.ComputeFeasibleBounds(Product(deficit: true, max: 104m, multiplier: 1.1m), 100m);

        Assert.Equal(114.40m, b.Upper);
        Assert.Equal(114.40m, PriceGuardrailService.EffectiveMaxPrice(Product(deficit: true, max: 104m, multiplier: 1.1m)));
    }

    [Fact]
    public void Bounds_InDeficit_KeepTheMarginFloorAndMinPrice()
    {
        var b = PriceGuardrailService.ComputeFeasibleBounds(Product(deficit: true, cost: 85m, min: 70m, max: 200m), 100m);

        Assert.Equal(100m, b.Lower);   // 85 / 0.85, not the -20 % band
        Assert.True(b.IsFeasible);
    }

    [Fact]
    public void Validate_InDeficit_ApprovesAPriceAboveMaxPrice_ButNotAboveTheEmergencyCeiling()
    {
        var guardrails = new PriceGuardrailService();
        var product = Product(deficit: true, max: 105m, multiplier: 1.1m);   // ceiling 115.50, change band up to 120

        Assert.False(guardrails.Validate(product, 112m, 100m).IsAdjusted);

        var tooHigh = guardrails.Validate(product, 119m, 100m);
        Assert.True(tooHigh.IsAdjusted);
        Assert.Equal(115.50m, tooHigh.Price);
        Assert.Contains(PriceGuardrailService.PriceRangeReason, tooHigh.Reason);
    }

    [Fact]
    public void Bounds_InDeficit_RejectAMultiplierBelowOne()
    {
        Assert.Throws<ArgumentException>(() => PriceGuardrailService.ComputeFeasibleBounds(Product(deficit: true, multiplier: 0.9m), 100m));
    }

    // ---- the price search ----

    [Fact]
    public void Optimizer_WithoutDeficit_StopsAtTheVolumeLimit()
    {
        var rec = new PriceOptimizer(1m, 0.05m).OptimizePrice(Product(deficit: false, max: 200m), new float[14], Forecast(), -1d);

        Assert.Equal(PriceBound.VolumeCap, rec.ConstraintBound);
        Assert.Equal(105.26m, rec.RecommendedPrice);
    }

    [Fact]
    public void Optimizer_InDeficit_SwitchesTheVolumeLimitOff_AndRaisesToTheWiderCorridor()
    {
        var rec = new PriceOptimizer(1m, 0.05m).OptimizePrice(Product(deficit: true, max: 200m), new float[14], Forecast(), -1d);

        Assert.Equal(120m, rec.RecommendedPrice);           // the doubled +20 % step, not the 5 % volume limit
        Assert.Equal(PriceBound.Upper, rec.ConstraintBound);
        Assert.Equal(100f * 100f / 120f, rec.PredictedDemand, precision: 3);   // fewer units: the intended effect
    }

    // ---- the rules ----

    [Theory]
    [InlineData(0.99, true)]
    [InlineData(1.0, false)]
    [InlineData(3.0, false)]
    [InlineData(3.01, true)]
    public void Rules_EmergencyCeilingMustBeBetweenOneAndThree(double multiplier, bool invalid)
    {
        var rules = new ProductRules(60m, 80m, 130m, 0.15m, 0.10m, true, true, (decimal)multiplier);

        Assert.Equal(invalid, rules.Validate().Contains(RuleViolation.EmergencyCeilingOutOfRange));
    }

    [Fact]
    public void Rules_EmergencyCeilingWithTooManyDecimals_IsRefused()
    {
        Assert.Contains(RuleViolation.TooManyDecimals, new ProductRules(60m, 80m, 130m, 0.15m, 0.10m, true, false, 1.23456m).Validate());
    }

    [Fact]
    public void Rules_CarryTheDeficitBothWays_AndDefaultToOffAtOnePointFive()
    {
        var product = Product(deficit: true, multiplier: 2m);
        var rules = ProductRules.Of(product);
        Assert.True(rules.IsEmergencyDeficit);
        Assert.Equal(2m, rules.EmergencyCeilingMultiplier);

        var target = new Product();
        rules.ApplyTo(target);
        Assert.True(target.IsEmergencyDeficit);
        Assert.Equal(2m, target.EmergencyCeilingMultiplier);

        var defaults = new ProductRules(60m, 80m, 130m, 0.15m, 0.10m, true);
        Assert.False(defaults.IsEmergencyDeficit);
        Assert.Equal(1.5m, defaults.EmergencyCeilingMultiplier);
    }

    [Fact]
    public void RuleChange_RecordsTheDeficitBeforeAndAfter()
    {
        var before = new ProductRules(60m, 80m, 130m, 0.15m, 0.10m, true);
        var after = before with { IsEmergencyDeficit = true, EmergencyCeilingMultiplier = 2m };

        var change = ProductRuleChange.Between(Guid.NewGuid(), Guid.NewGuid(), DateTime.UtcNow, before, after);

        Assert.Equal(before, change.Before);
        Assert.Equal(after, change.After);
    }

    [Fact]
    public void Preview_InDeficit_APriceAboveMaxPriceButUnderTheCeilingIsNotOutsideTheRange()
    {
        var normal = RulesPreview.For(new ProductRules(60m, 80m, 130m, 0.15m, 0.10m, true), currentPrice: 150m);
        var deficit = RulesPreview.For(new ProductRules(60m, 80m, 130m, 0.15m, 0.10m, true, true, 1.5m), currentPrice: 150m);

        Assert.True(normal.CurrentPriceOutsideRange);
        Assert.False(deficit.CurrentPriceOutsideRange);   // ceiling 195
    }

    // ---- the explanation stored with the recommendation ----

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Explanation_RecordsWhetherTheProductWasInDeficit(bool deficit)
    {
        var bounds = PriceGuardrailService.ComputeFeasibleBounds(Product(deficit), 100m);

        using var json = JsonDocument.Parse(RecommendationExplanation.Build(null, bounds, PriceBound.Upper, deficit));

        Assert.Equal(deficit, json.RootElement.GetProperty("constraint").GetProperty("emergencyDeficit").GetBoolean());
    }
}
