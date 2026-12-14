using Bunit;
using PricePred.Domain.Enums;
using PricePred.Web.Components.Recommendations;
using PricePred.Web.Dashboard;

namespace PricePred.Web.UnitTests;

public class ShapChartTests : BunitContext
{
    private static readonly IReadOnlyList<ShapBar> Bars = new[]
    {
        new ShapBar("stock_level", "Stock level", -2.5),
        new ShapBar("seasonality", "Seasonality", 0.7),
        new ShapBar("price", "Price", 0.1),
    };

    private IRenderedComponent<ShapChart> Chart(IReadOnlyList<ShapBar>? bars = null) =>
        Render<ShapChart>(p => p.Add(c => c.Bars, bars ?? Bars));

    [Fact]
    public void NoBars_ShowsAnExplanatoryMessageInsteadOfAnEmptyChart()
    {
        var cut = Chart(Array.Empty<ShapBar>());

        Assert.Contains("No explanation is available for this product", cut.Markup);
        Assert.Empty(cut.FindAll("svg"));
    }

    [Fact]
    public void RendersOneRowPerBar_InTheGivenOrder_WithReadableLabels()
    {
        var cut = Chart();

        var labels = cut.FindAll("g.bar-row text.lbl").Select(t => t.TextContent).ToList();
        Assert.Equal(new[] { "Stock level", "Seasonality", "Price" }, labels);
    }

    [Fact]
    public void PositiveAndNegativeImpactsUseTheTwoDivergingClasses()
    {
        var cut = Chart();

        Assert.Equal(new[] { "neg", "pos", "pos" }, cut.FindAll("path.mark").Select(p => p.ClassList.Single(c => c is "pos" or "neg")));
    }

    [Fact]
    public void ValuesAreLabelledAtTheBarTipWithAnExplicitSign()
    {
        var cut = Chart();

        Assert.Equal(new[] { "−2.50", "+0.70", "+0.10" }, cut.FindAll("g.bar-row text.val").Select(t => t.TextContent));
    }

    [Fact]
    public void BarLengthsAreProportionalToTheValues()
    {
        var cut = Chart(new[] { new ShapBar("a", "A", 2.0), new ShapBar("b", "B", 1.0) });

        var tips = cut.FindAll("path.mark").Select(p => TipX(p.GetAttribute("d")!)).ToList();
        var zero = double.Parse(cut.Find("line.axis").GetAttribute("x1")!, System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(2.0, (tips[0] - zero) / (tips[1] - zero), precision: 1);
    }

    [Fact]
    public void ZeroValuedBars_DrawNoMarkButStillShowTheirLabelAndValue()
    {
        var cut = Chart(new[] { new ShapBar("a", "A", 0.0), new ShapBar("b", "B", 1.0) });

        Assert.Single(cut.FindAll("path.mark"));
        Assert.Contains("0.00", cut.Markup);
    }

    [Fact]
    public void BarPath_IsSquareAtTheBaselineAndRoundedAtTheDataEnd()
    {
        Assert.Equal("M100,10 H146 Q150,10 150,14 V24 Q150,28 146,28 H100 Z", Invoke(100, 10, 18, 50));
        Assert.Equal("M100,10 H54 Q50,10 50,14 V24 Q50,28 54,28 H100 Z", Invoke(100, 10, 18, -50));
    }

    [Fact]
    public void BarPath_VeryShortBars_ShrinkTheCornerRadiusInsteadOfOverlapping()
    {
        Assert.Equal("M100,10 H101 Q102,10 102,11 V27 Q102,28 101,28 H100 Z", Invoke(100, 10, 18, 2));
    }

    [Fact]
    public void FocusingARow_ShowsItsValueAndDirectionInTheReadout_AndBlurClearsIt()
    {
        var cut = Chart();
        Assert.Contains("Hover over", cut.Find("p.readout").TextContent);

        cut.FindAll("g.bar-row")[0].Focus();
        Assert.Contains("Stock level", cut.Find("p.readout").TextContent);
        Assert.Contains("lowers the demand forecast", cut.Find("p.readout").TextContent);
        Assert.Contains("active", cut.FindAll("g.bar-row")[0].ClassList);

        cut.FindAll("g.bar-row")[0].Blur();
        Assert.Contains("Hover over", cut.Find("p.readout").TextContent);
    }

    [Fact]
    public void HoveringARow_ShowsTheSameReadoutAsKeyboardFocus()
    {
        var cut = Chart();

        cut.FindAll("g.bar-row")[1].MouseEnter();
        Assert.Contains("raises the demand forecast", cut.Find("p.readout").TextContent);

        cut.FindAll("g.bar-row")[1].MouseLeave();
        Assert.Contains("Hover over", cut.Find("p.readout").TextContent);
    }

    [Fact]
    public void EveryRowIsKeyboardReachable_AndTheSvgHasAnAccessibleSummary()
    {
        var cut = Chart();

        Assert.All(cut.FindAll("g.bar-row"), g => Assert.Equal("0", g.GetAttribute("tabindex")));
        var svg = cut.Find("svg");
        Assert.Equal("img", svg.GetAttribute("role"));
        Assert.Contains("Stock level", svg.GetAttribute("aria-label"));
    }

    [Fact]
    public void TheTableView_IsAvailableWithoutHovering_AndTogglesBack()
    {
        var cut = Chart();
        Assert.Empty(cut.FindAll("table"));

        var toggle = cut.Find("button.link");
        Assert.Equal("false", toggle.GetAttribute("aria-expanded"));
        toggle.Click();

        var rows = cut.FindAll("table.shap-table tbody tr");
        Assert.Equal(3, rows.Count);
        Assert.Contains("lowers the demand forecast", rows[0].TextContent);
        Assert.Equal("true", cut.Find("button.link").GetAttribute("aria-expanded"));

        cut.Find("button.link").Click();
        Assert.Empty(cut.FindAll("table"));
    }

    [Fact]
    public void LegendNamesBothDirections_SoColorIsNeverTheOnlyCue()
    {
        var legend = Chart().Find("div.legend").TextContent;

        Assert.Contains("raises the demand forecast", legend);
        Assert.Contains("lowers the demand forecast", legend);
    }

    [Fact]
    public void ChangingTheBars_ClearsTheActiveSelection()
    {
        var cut = Chart();
        cut.FindAll("g.bar-row")[0].Focus();

        cut.Render(p => p.Add(c => c.Bars, new[] { new ShapBar("price", "Price", 1.0) }));

        Assert.Contains("Hover over", cut.Find("p.readout").TextContent);
    }

    private static string Invoke(double x0, double y, double h, double len) =>
        (string)typeof(ShapChart).GetMethod("BarPath", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
            .Invoke(null, new object[] { x0, y, h, len })!;

    private static double TipX(string d)
    {
        // "M{x0},{y} H{bend} Q{tip},{y} ..." -> tip x
        var q = d.Split('Q')[1].Split(',')[0];
        return double.Parse(q, System.Globalization.CultureInfo.InvariantCulture);
    }
}

public class ConstraintBannerTests : BunitContext
{
    private IRenderedComponent<ConstraintBanner> Banner(ConstraintInfo? info) =>
        Render<ConstraintBanner>(p => p.Add(c => c.Info, info));

    [Fact]
    public void UpperBoundBinding_SaysTheModelWantedMoreButPolicyLimitsIt()
    {
        var cut = Banner(new ConstraintInfo(true, PriceBound.Upper, 90m, 110m, true));

        Assert.Contains("The system would choose a higher price, but your price change policy limits it.", cut.Markup);
        Assert.Contains("90.00", cut.Markup);
        Assert.Contains("110.00", cut.Markup);
    }

    [Fact]
    public void EmergencyDeficit_IsExplained_AlongsideTheBindingLimit()
    {
        var cut = Banner(new ConstraintInfo(true, PriceBound.Upper, 80m, 120m, true, EmergencyDeficit: true));

        Assert.Contains("emergency shortage mode", cut.Markup);
        Assert.Contains("The system would choose a higher price", cut.Markup);
        Assert.DoesNotContain("shortage", Banner(new ConstraintInfo(true, PriceBound.Upper, 90m, 110m, true)).Markup);
    }

    [Fact]
    public void LowerBoundBinding_SaysTheModelWantedLess()
    {
        Assert.Contains("lower price", Banner(new ConstraintInfo(true, PriceBound.Lower, 90m, 110m, true)).Markup);
    }

    [Fact]
    public void InfeasibleRules_ShowAWarningThatTheRulesContradictEachOther()
    {
        var cut = Banner(new ConstraintInfo(true, PriceBound.Lower, 111.77m, 111.77m, false));

        Assert.Contains("contradict each other", cut.Markup);
        Assert.Contains("warn", cut.Find("div.banner").ClassList);
    }

    [Theory]
    [InlineData(false)]   // interior optimum
    [InlineData(true)]
    public void NothingIsShown_WhenThePolicyIsNotLimitingTheModel(bool nullInfo)
    {
        var cut = Banner(nullInfo ? null : new ConstraintInfo(false, null, 90m, 110m, true));

        Assert.Empty(cut.FindAll("div.banner"));
    }
}

public class StatusBadgeTests : BunitContext
{
    [Theory]
    [InlineData(RecommendationStatus.PendingReview, "Awaiting review", "pending")]
    [InlineData(RecommendationStatus.SystemAdjusted, "Adjusted by the system", "adjusted")]
    [InlineData(RecommendationStatus.Confirmed, "Confirmed", "done")]
    [InlineData(RecommendationStatus.ManuallyAdjusted, "Manually adjusted", "done")]
    [InlineData(RecommendationStatus.Superseded, "Replaced by a newer one", "muted-badge")]
    public void ShowsAnIconAndALabel_NotJustAColor(RecommendationStatus status, string label, string css)
    {
        var cut = Render<StatusBadge>(p => p.Add(c => c.Status, status));

        var badge = cut.Find("span.badge");
        Assert.Contains(label, badge.TextContent);
        Assert.Contains(css, badge.ClassList);
        Assert.Equal("true", badge.QuerySelector("span")!.GetAttribute("aria-hidden"));   // the icon is decorative; the text carries the meaning
    }
}

public class PriceEditorTests : BunitContext
{
    private decimal? _submitted;

    private IRenderedComponent<PriceEditor> Editor(bool disabled = false, bool busy = false, string? serverError = null) =>
        Render<PriceEditor>(p => p
            .Add(c => c.Lower, 90m).Add(c => c.Upper, 110m).Add(c => c.Disabled, disabled).Add(c => c.Busy, busy)
            .Add(c => c.ServerError, serverError)
            .Add(c => c.OnSubmit, (decimal v) => _submitted = v));

    [Fact]
    public void Initially_ShowsTheAllowedRange_AndCannotBeSubmitted()
    {
        var cut = Editor();

        Assert.Contains("90.00 to 110.00", cut.Find("p.hint").TextContent);
        Assert.True(cut.Find("button[type=submit]").HasAttribute("disabled"));
        Assert.Equal("false", cut.Find("input").GetAttribute("aria-invalid"));
    }

    [Theory]
    [InlineData("abc", "must be a number")]
    [InlineData("89.99", "Allowed range")]
    [InlineData("110,01", "Allowed range")]
    [InlineData("99.999", "two decimal places")]
    [InlineData("0", "greater than zero")]
    public void InvalidInput_ShowsAFriendlyErrorAndKeepsSubmitDisabled(string text, string expected)
    {
        var cut = Editor();

        cut.Find("input").Input(text);

        Assert.Contains(expected, cut.Find("p.hint").TextContent);
        Assert.Equal("true", cut.Find("input").GetAttribute("aria-invalid"));
        Assert.True(cut.Find("button[type=submit]").HasAttribute("disabled"));
        Assert.Contains("error", cut.Find("p.hint").ClassList);
    }

    [Fact]
    public void ClearingTheField_AsksForAPrice()
    {
        var cut = Editor();
        cut.Find("input").Input("100");

        cut.Find("input").Input("");

        Assert.Contains("Enter a price", cut.Find("p.hint").TextContent);
    }

    [Theory]
    [InlineData("100", 100)]
    [InlineData("99,90", 99.90)]
    [InlineData("90", 90)]
    [InlineData("110", 110)]
    public void ValidInput_EnablesSubmit_AndSubmitsTheParsedPrice(string text, double expected)
    {
        var cut = Editor();

        cut.Find("input").Input(text);
        Assert.False(cut.Find("button[type=submit]").HasAttribute("disabled"));
        cut.Find("form").Submit();

        Assert.Equal((decimal)expected, _submitted);
    }

    [Fact]
    public void SubmittingAnInvalidValue_NeverReachesTheCallback()
    {
        var cut = Editor();
        cut.Find("input").Input("500");

        cut.Find("form").Submit();

        Assert.Null(_submitted);
    }

    [Fact]
    public void DisabledOrBusy_LocksTheFieldAndTheButton()
    {
        foreach (var cut in new[] { Editor(disabled: true), Editor(busy: true) })
        {
            Assert.True(cut.Find("input").HasAttribute("disabled"));
            Assert.True(cut.Find("button[type=submit]").HasAttribute("disabled"));
        }
    }

    [Fact]
    public void TheServersOwnRejection_IsShownAsAnAlertUnderTheField()
    {
        var cut = Editor(serverError: "The price does not meet the product's rules.");

        var alert = cut.Find("p[role=alert]");
        Assert.Contains("The price does not meet the product's rules.", alert.TextContent);
    }
}
