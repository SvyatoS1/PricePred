using System.Text.Json;
using PricePred.Application.Pricing;
using PricePred.Domain.Enums;

namespace PricePred.Application.UnitTests.Pricing;

public class RecommendationExplanationTests
{
    private static readonly FeasibleBounds Bounds = new(90m, 110m, true, 82.35m, 90m, 110m);

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement;

    [Fact]
    public void Build_EmbedsShapValuesAsAnObject()
    {
        var json = RecommendationExplanation.Build("""{"price":0.12,"stock_level":-1.5}""", Bounds, null);

        var shap = Parse(json).GetProperty("shap");
        Assert.Equal(0.12, shap.GetProperty("price").GetDouble());
        Assert.Equal(-1.5, shap.GetProperty("stock_level").GetDouble());
    }

    [Fact]
    public void Build_UpperBoundBinding_DescribesThePolicyLimit()
    {
        var c = Parse(RecommendationExplanation.Build(null, Bounds, PriceBound.Upper)).GetProperty("constraint");

        Assert.True(c.GetProperty("isBinding").GetBoolean());
        Assert.Equal("upper", c.GetProperty("bound").GetString());
        Assert.Equal(90m, c.GetProperty("lowerBound").GetDecimal());
        Assert.Equal(110m, c.GetProperty("upperBound").GetDecimal());
        Assert.True(c.GetProperty("isFeasible").GetBoolean());
    }

    [Fact]
    public void Build_LowerBoundBinding_NamesTheLowerBound()
    {
        var c = Parse(RecommendationExplanation.Build(null, Bounds, PriceBound.Lower)).GetProperty("constraint");

        Assert.Equal("lower", c.GetProperty("bound").GetString());
    }

    [Fact]
    public void Build_InteriorOptimum_IsNotBindingAndHasNoBound()
    {
        var c = Parse(RecommendationExplanation.Build(null, Bounds, null)).GetProperty("constraint");

        Assert.False(c.GetProperty("isBinding").GetBoolean());
        Assert.Equal(JsonValueKind.Null, c.GetProperty("bound").ValueKind);
    }

    [Fact]
    public void Build_InfeasibleRules_ReportsIsFeasibleFalse()
    {
        var infeasible = new FeasibleBounds(111.77m, 111.77m, false, 111.76m, 90m, 110m);

        var c = Parse(RecommendationExplanation.Build(null, infeasible, PriceBound.Lower)).GetProperty("constraint");

        Assert.False(c.GetProperty("isFeasible").GetBoolean());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    public void Build_MissingOrMalformedShap_YieldsNullShapInsteadOfFailing(string? shap)
    {
        var json = RecommendationExplanation.Build(shap, Bounds, null);

        Assert.Equal(JsonValueKind.Null, Parse(json).GetProperty("shap").ValueKind);
    }
}
