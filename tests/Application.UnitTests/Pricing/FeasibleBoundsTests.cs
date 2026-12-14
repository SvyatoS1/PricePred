using PricePred.Application.Pricing;
using PricePred.Domain.Entities;

namespace PricePred.Application.UnitTests.Pricing;

public class FeasibleBoundsTests
{
    private static Product Product(
        decimal cost = 70m, decimal minMargin = 0.15m, decimal maxChange = 0.10m,
        decimal minPrice = 1m, decimal maxPrice = 1000m) => new()
    {
        Cost = cost, MinMarginThreshold = minMargin, MaxPriceChangePercent = maxChange, MinPrice = minPrice, MaxPrice = maxPrice,
    };

    [Fact]
    public void Compute_ChangeBandIsTheTightestRule_BoundsAreThePlusMinusBand()
    {
        var b = PriceGuardrailService.ComputeFeasibleBounds(Product(), previousPrice: 100m);

        Assert.True(b.IsFeasible);
        Assert.Equal(90m, b.Lower);
        Assert.Equal(110m, b.Upper);
    }

    [Fact]
    public void Compute_MarginFloorAboveChangeBand_LowerBoundIsFloorRoundedUp()
    {
        // 70 / 0.85 = 82.3529 -> 82.36 ; change band 72..88
        var b = PriceGuardrailService.ComputeFeasibleBounds(Product(), previousPrice: 80m);

        Assert.Equal(82.36m, b.Lower);
        Assert.Equal(88m, b.Upper);
    }

    [Fact]
    public void Compute_ProductCorridorTighterThanChangeBand_CorridorWins()
    {
        var b = PriceGuardrailService.ComputeFeasibleBounds(Product(cost: 40m, minPrice: 95m, maxPrice: 105m), previousPrice: 100m);

        Assert.Equal(95m, b.Lower);
        Assert.Equal(105m, b.Upper);
    }

    [Fact]
    public void Compute_UpperBoundIsRoundedDownAndLowerUpToTheCent()
    {
        var b = PriceGuardrailService.ComputeFeasibleBounds(Product(cost: 1m), previousPrice: 33.337m);

        Assert.Equal(30.01m, b.Lower); // 30.0033 -> up
        Assert.Equal(36.67m, b.Upper); // 36.6707 -> down
    }

    [Fact]
    public void Compute_RulesCannotAllBeMet_IsInfeasibleAndCollapsesToTheMarginFloor()
    {
        // floor 95 / 0.85 = 111.7647 -> 111.77 exceeds the +10% cap (110)
        var b = PriceGuardrailService.ComputeFeasibleBounds(Product(cost: 95m), previousPrice: 100m);

        Assert.False(b.IsFeasible);
        Assert.Equal(111.77m, b.Lower);
        Assert.Equal(111.77m, b.Upper);
    }

    [Fact]
    public void Compute_ExposesTheUnroundedRuleBoundariesForReporting()
    {
        var b = PriceGuardrailService.ComputeFeasibleBounds(Product(), previousPrice: 100m);

        Assert.Equal(70m / 0.85m, b.MarginFloor);
        Assert.Equal(90m, b.ChangeLower);
        Assert.Equal(110m, b.ChangeUpper);
    }

    [Fact]
    public void Compute_InvalidInput_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => PriceGuardrailService.ComputeFeasibleBounds(null!, 100m));
        Assert.Throws<ArgumentOutOfRangeException>(() => PriceGuardrailService.ComputeFeasibleBounds(Product(), 0m));
        Assert.Throws<ArgumentException>(() => PriceGuardrailService.ComputeFeasibleBounds(Product(minMargin: 1m), 100m));
        Assert.Throws<ArgumentException>(() => PriceGuardrailService.ComputeFeasibleBounds(Product(maxChange: -0.1m), 100m));
    }

    [Theory]
    [InlineData(75, 80)]   // margin violated
    [InlineData(120, 100)] // above the cap
    [InlineData(85, 100)]  // below the floor of the band
    [InlineData(100, 100)] // fine
    public void Validate_AgreesWithTheSharedBounds_ForEveryProposal(double proposed, double previous)
    {
        var product = Product();
        var bounds = PriceGuardrailService.ComputeFeasibleBounds(product, (decimal)previous);

        var result = new PriceGuardrailService().Validate(product, (decimal)proposed, (decimal)previous);

        Assert.InRange(result.Price, bounds.Lower, bounds.Upper); // one rule set, two callers, same answer
    }
}
