using PricePred.Domain.Enums;
using PricePred.Web.Dashboard;

namespace PricePred.Web.UnitTests;

public class PriceInputTests
{
    [Theory]
    [InlineData("99.90", 99.90)]
    [InlineData("99,90", 99.90)]      // Ukrainian decimal comma
    [InlineData(" 100 ", 100)]
    [InlineData("90", 90)]            // lower bound is allowed
    [InlineData("110", 110)]          // upper bound is allowed
    public void Validate_AcceptsPricesInsideTheRange(string text, double expected)
    {
        var error = PriceInput.Validate(text, 90m, 110m, out var price);

        Assert.Null(error);
        Assert.Equal((decimal)expected, price);
    }

    [Theory]
    [InlineData("1 234,5")]       // plain and no-break spaces as thousands separators
    [InlineData("1 234,5")]
    public void Validate_IgnoresThousandsSeparators(string text)
    {
        Assert.Null(PriceInput.Validate(text, 1000m, 2000m, out var price));
        Assert.Equal(1234.5m, price);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Validate_EmptyInput_AsksForAPrice(string? text)
    {
        Assert.Equal("Введіть ціну.", PriceInput.Validate(text, 90m, 110m, out _));
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("12..5")]
    [InlineData("1e3")]
    [InlineData("--5")]
    [InlineData("99.9.9")]
    public void Validate_NonNumbers_AreRejected(string text)
    {
        Assert.Contains("числом", PriceInput.Validate(text, 90m, 110m, out _));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    public void Validate_ZeroAndNegative_AreRejected(string text)
    {
        Assert.Contains("більшою за нуль", PriceInput.Validate(text, 90m, 110m, out _));
    }

    [Fact]
    public void Validate_MoreThanTwoDecimals_IsRejected()
    {
        Assert.Contains("двох знаків", PriceInput.Validate("99.999", 90m, 110m, out _));
    }

    [Theory]
    [InlineData("89.99")]
    [InlineData("110.01")]
    [InlineData("500")]
    public void Validate_OutsideTheRange_ShowsTheAllowedRange(string text)
    {
        var error = PriceInput.Validate(text, 90m, 110m, out _);

        Assert.Contains("Дозволений діапазон", error);
        Assert.Contains("90,00", error);
        Assert.Contains("110,00", error);
    }
}

public class ExplanationViewTests
{
    [Fact]
    public void Parse_ShapBarsAreSortedByAbsoluteImpactWithUkrainianLabels()
    {
        var view = ExplanationView.Parse("""{"shap":{"price":0.1,"stock_level":-2.5,"seasonality":0.7}}""");

        Assert.Equal(new[] { "stock_level", "seasonality", "price" }, view.Shap.Select(b => b.Feature));
        Assert.Equal("Рівень запасів", view.Shap[0].Label);
        Assert.Equal(-2.5, view.Shap[0].Value);
    }

    [Fact]
    public void Parse_ConstraintBinding_ReadsBoundAndRange()
    {
        var view = ExplanationView.Parse("""{"shap":null,"constraint":{"isBinding":true,"bound":"upper","lowerBound":90.0,"upperBound":110.5,"isFeasible":true}}""");

        Assert.Empty(view.Shap);
        Assert.Equal(new ConstraintInfo(true, PriceBound.Upper, 90m, 110.5m, true), view.Constraint);
    }

    [Fact]
    public void Parse_EmergencyDeficit_IsRead()
    {
        var view = ExplanationView.Parse("""{"constraint":{"isBinding":true,"bound":"upper","lowerBound":80,"upperBound":120,"isFeasible":true,"emergencyDeficit":true}}""");

        Assert.True(view.Constraint!.EmergencyDeficit);
    }

    [Fact]
    public void Parse_InteriorOptimum_IsNotBinding()
    {
        var view = ExplanationView.Parse("""{"constraint":{"isBinding":false,"bound":null,"lowerBound":90,"upperBound":110,"isFeasible":true}}""");

        Assert.False(view.Constraint!.IsBinding);
        Assert.Null(view.Constraint.Bound);
    }

    [Fact]
    public void Parse_InfeasibleRules_AreFlagged()
    {
        var view = ExplanationView.Parse("""{"constraint":{"isBinding":true,"bound":"lower","lowerBound":111.77,"upperBound":111.77,"isFeasible":false}}""");

        Assert.False(view.Constraint!.IsFeasible);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[1,2]")]
    [InlineData("{}")]
    [InlineData("""{"shap":"oops","constraint":42}""")]
    public void Parse_MissingOrMalformed_YieldsAnEmptyViewInsteadOfThrowing(string? json)
    {
        var view = ExplanationView.Parse(json);

        Assert.Empty(view.Shap);
        Assert.Null(view.Constraint);
    }

    [Fact]
    public void Parse_UnknownFeatureNames_AreKeptWithTheirRawName()
    {
        var view = ExplanationView.Parse("""{"shap":{"brand_new_feature":1.5}}""");

        Assert.Equal("brand_new_feature", view.Shap.Single().Label);
    }

    [Fact]
    public void Parse_NonNumericShapEntries_AreSkipped()
    {
        var view = ExplanationView.Parse("""{"shap":{"price":"x","stock_level":1}}""");

        Assert.Equal("stock_level", view.Shap.Single().Feature);
    }
}

public class UkTests
{
    [Fact]
    public void Formatting_UsesUkrainianConventions()
    {
        Assert.Equal("1 234,50", Uk.Price(1234.5m));
        Assert.Equal("+10,0%", Uk.Percent(0.10m));
        Assert.Equal("-2,5%", Uk.Percent(-0.025m));
    }

    [Fact]
    public void DateTime_IsShownInTheManagersTimeZone_NotTheServers()
    {
        if (Uk.DisplayZone.Id is not ("Europe/Kyiv" or "Europe/Kiev" or "FLE Standard Time")) return;   // tz data missing on this machine

        Assert.Equal("15.07.2026 15:30", Uk.DateTime(new DateTime(2026, 7, 15, 12, 30, 0, DateTimeKind.Utc)));   // summer: UTC+3
        Assert.Equal("15.01.2026 14:30", Uk.DateTime(new DateTime(2026, 1, 15, 12, 30, 0, DateTimeKind.Utc)));   // winter: UTC+2
    }

    [Fact]
    public void DateTime_TreatsAnUnspecifiedKindAsUtc_AsEfCoreMaterializesIt()
    {
        if (Uk.DisplayZone.Id is not ("Europe/Kyiv" or "Europe/Kiev" or "FLE Standard Time")) return;

        Assert.Equal("15.07.2026 15:30", Uk.DateTime(new DateTime(2026, 7, 15, 12, 30, 0, DateTimeKind.Unspecified)));
    }

    [Fact]
    public void EveryStatusAndSourceHasAUkrainianLabel()
    {
        foreach (var s in Enum.GetValues<RecommendationStatus>()) Assert.DoesNotContain(s.ToString(), Uk.Status(s));
        foreach (var s in Enum.GetValues<AuditSource>().Where(s => s != AuditSource.Dynamics)) Assert.DoesNotContain(s.ToString(), Uk.Source(s));
        Assert.Equal("Dynamics 365", Uk.Source(AuditSource.Dynamics));   // a product name: shown as is, not translated
    }

    [Fact]
    public void EveryModelFeatureHasAUkrainianLabel()
    {
        foreach (var name in PricePred.Application.Pricing.FeatureVector.Names)
            Assert.NotEqual(name, Uk.Feature(name));
    }

    [Fact]
    public void BindingMessages_ExplainWhichWayThePolicyIsLimitingTheModel()
    {
        Assert.Contains("вищу ціну", Uk.BindingMessage(PriceBound.Upper));
        Assert.Contains("нижчу ціну", Uk.BindingMessage(PriceBound.Lower));
    }
}
