using PricePred.Application.Pricing;
using PricePred.Domain.Entities;

namespace PricePred.Application.UnitTests.Pricing;

public class PriceGuardrailServiceTests
{
    private readonly PriceGuardrailService _sut = new();

    private static Product Product(
        decimal cost = 70m, decimal minMargin = 0.15m, decimal maxChange = 0.10m,
        decimal minPrice = 1m, decimal maxPrice = 1000m) => new()
    {
        Id = Guid.NewGuid(),
        Cost = cost,
        MinMarginThreshold = minMargin,
        MaxPriceChangePercent = maxChange,
        MinPrice = minPrice,
        MaxPrice = maxPrice,
    };

    [Fact]
    public void Validate_PriceWithinAllRules_IsApprovedUnchanged()
    {
        var result = _sut.Validate(Product(), proposedPrice: 100m, previousPrice: 100m);

        Assert.False(result.IsAdjusted);
        Assert.False(result.HasConflict);
        Assert.Equal(100m, result.Price);
        Assert.Null(result.Reason);
    }

    [Fact]
    public void Validate_MarginBelowThreshold_RaisesToMarginFloorRoundedUpToTheCent()
    {
        // floor = 70 / 0.85 = 82.3529...  -> 82.36 (rounded UP so the margin is never undershot)
        var result = _sut.Validate(Product(), proposedPrice: 75m, previousPrice: 80m);

        Assert.True(result.IsAdjusted);
        Assert.Equal(82.36m, result.Price);
        Assert.Equal(PriceGuardrailService.MinMarginReason, result.Reason);
    }

    [Fact]
    public void Validate_MarginExactlyAtThreshold_IsApproved()
    {
        // margin = (100 - 85) / 100 = 15% exactly
        var result = _sut.Validate(Product(cost: 85m), proposedPrice: 100m, previousPrice: 100m);

        Assert.False(result.IsAdjusted);
        Assert.Equal(100m, result.Price);
    }

    [Fact]
    public void Validate_IncreaseAboveMaxChange_IsCappedAtUpperBound()
    {
        var result = _sut.Validate(Product(), proposedPrice: 120m, previousPrice: 100m);

        Assert.True(result.IsAdjusted);
        Assert.Equal(110m, result.Price);
        Assert.Equal(PriceGuardrailService.MaxChangeReason, result.Reason);
    }

    [Fact]
    public void Validate_DecreaseAboveMaxChange_IsCappedAtLowerBound()
    {
        // margin at 85 is fine (17.6%) but the drop is 15% > 10%
        var result = _sut.Validate(Product(), proposedPrice: 85m, previousPrice: 100m);

        Assert.True(result.IsAdjusted);
        Assert.Equal(90m, result.Price);
        Assert.Equal(PriceGuardrailService.MaxChangeReason, result.Reason);
    }

    [Fact]
    public void Validate_ChangeExactlyAtMaxChange_IsApproved()
    {
        var result = _sut.Validate(Product(), proposedPrice: 110m, previousPrice: 100m);

        Assert.False(result.IsAdjusted);
        Assert.Equal(110m, result.Price);
    }

    [Fact]
    public void Validate_BothMarginAndChangeViolated_ResultSatisfiesBothAndNamesBothReasons()
    {
        // 72 breaches the margin floor (82.36) AND the -10% band (>= 90). The old sequential check returned 82.35,
        // which still broke the change cap; the feasible-interval clamp lands on 90.
        var result = _sut.Validate(Product(), proposedPrice: 72m, previousPrice: 100m);

        Assert.True(result.IsAdjusted);
        Assert.Equal(90m, result.Price);
        Assert.Contains(PriceGuardrailService.MinMarginReason, result.Reason);
        Assert.Contains(PriceGuardrailService.MaxChangeReason, result.Reason);
    }

    [Fact]
    public void Validate_BelowProductMinPrice_IsRaisedToCorridorFloor()
    {
        var product = Product(cost: 40m, minPrice: 95m);

        var result = _sut.Validate(product, proposedPrice: 91m, previousPrice: 100m);

        Assert.Equal(95m, result.Price);
        Assert.Contains(PriceGuardrailService.PriceRangeReason, result.Reason);
    }

    [Fact]
    public void Validate_AboveProductMaxPrice_IsLoweredToCorridorCeiling()
    {
        var product = Product(maxPrice: 128m);

        var result = _sut.Validate(product, proposedPrice: 137m, previousPrice: 125m);

        Assert.Equal(128m, result.Price);
        Assert.Contains(PriceGuardrailService.PriceRangeReason, result.Reason);
    }

    [Fact]
    public void Validate_ConstraintsCannotAllBeMet_ReturnsMarginFloorFlaggedAsConflict()
    {
        // margin floor 95 / 0.85 = 111.7647 -> 111.77, but the +10% cap from 100 is 110: infeasible.
        var result = _sut.Validate(Product(cost: 95m), proposedPrice: 105m, previousPrice: 100m);

        Assert.True(result.IsAdjusted);
        Assert.True(result.HasConflict);
        Assert.Equal(111.77m, result.Price);
        Assert.Contains("conflict", result.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Validate_RoundsProposedPriceToTheCent()
    {
        var result = _sut.Validate(Product(), proposedPrice: 100.456m, previousPrice: 100m);

        Assert.False(result.IsAdjusted);
        Assert.Equal(100.46m, result.Price);
    }

    [Fact]
    public void Validate_NeverReturnsPriceBelowMarginFloor_ForAnyProposal()
    {
        var product = Product(cost: 63.37m);
        var floor = product.Cost / (1 - product.MinMarginThreshold);

        for (var proposed = 1m; proposed <= 300m; proposed += 0.37m)
        {
            var result = _sut.Validate(product, proposed, previousPrice: 90m);

            Assert.True(result.Price >= floor, $"proposed {proposed} -> {result.Price} below floor {floor}");
            Assert.Equal(Math.Round(result.Price, 2), result.Price);
        }
    }

    [Theory]
    [InlineData(0, 100)]
    [InlineData(-5, 100)]
    [InlineData(100, 0)]
    [InlineData(100, -1)]
    public void Validate_NonPositivePrice_Throws(double proposed, double previous)
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => _sut.Validate(Product(), (decimal)proposed, (decimal)previous));
    }

    [Fact]
    public void Validate_NullProduct_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => _sut.Validate(null!, 100m, 100m));
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(1.5)]
    [InlineData(-0.1)]
    public void Validate_InvalidMarginThreshold_Throws(double minMargin)
    {
        Assert.Throws<ArgumentException>(() => _sut.Validate(Product(minMargin: (decimal)minMargin), 100m, 100m));
    }
}
