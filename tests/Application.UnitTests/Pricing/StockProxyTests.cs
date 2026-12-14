using PricePred.Application.Pricing;

namespace PricePred.Application.UnitTests.Pricing;

public class StockProxyTests
{
    [Theory]
    [InlineData(10.0, 22f)]   // ceil(10 * 2) + 2
    [InlineData(2.5, 7f)]     // ceil(5) + 2
    [InlineData(0.2, 3f)]     // ceil(0.4) + 2
    [InlineData(0.0, 2f)]
    public void Estimate_MirrorsTrainingSimulation(double trailingMonthlyDemand, float expected)
    {
        Assert.Equal(expected, StockProxy.Estimate(trailingMonthlyDemand));
    }

    [Fact]
    public void Estimate_NoSalesHistory_UsesTrainingDefaultOfOneUnit()
    {
        // training filled missing history with 1.0: ceil(1 * 2) + 2
        Assert.Equal(4f, StockProxy.Estimate(null));
    }

    [Fact]
    public void Estimate_NegativeDemand_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => StockProxy.Estimate(-1.0));
    }
}
