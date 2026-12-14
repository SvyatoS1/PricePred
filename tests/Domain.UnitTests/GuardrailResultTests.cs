using PricePred.Domain.ValueObjects;

namespace PricePred.Domain.UnitTests;

public class GuardrailResultTests
{
    [Fact]
    public void Approved_KeepsPriceAndHasNoReason()
    {
        var r = GuardrailResult.Approved(99.9m);

        Assert.False(r.IsAdjusted);
        Assert.False(r.HasConflict);
        Assert.Equal(99.9m, r.Price);
        Assert.Null(r.Reason);
    }

    [Fact]
    public void Adjusted_CarriesNewPriceAndReason()
    {
        var r = GuardrailResult.Adjusted(82.36m, "Minimum margin violated");

        Assert.True(r.IsAdjusted);
        Assert.False(r.HasConflict);
        Assert.Equal(82.36m, r.Price);
        Assert.Equal("Minimum margin violated", r.Reason);
    }

    [Fact]
    public void ConstraintsConflict_IsAdjustedAndFlagsConflict()
    {
        var r = GuardrailResult.ConstraintsConflict(111.77m, "Constraints conflict");

        Assert.True(r.IsAdjusted);
        Assert.True(r.HasConflict);
        Assert.Equal(111.77m, r.Price);
        Assert.Equal("Constraints conflict", r.Reason);
    }
}
