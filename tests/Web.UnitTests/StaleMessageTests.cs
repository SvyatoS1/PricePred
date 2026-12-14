using PricePred.Application.Recommendations;
using PricePred.Web.Dashboard;

namespace PricePred.Web.UnitTests;

public class StaleMessageTests
{
    [Fact]
    public void EachConflictReason_MapsToItsOwnExplanation()
    {
        var superseded = DashboardService.StaleMessage(ConfirmRecommendationUseCase.SupersededReason);
        var guardrails = DashboardService.StaleMessage(ConfirmRecommendationUseCase.GuardrailsReason);
        var priceMoved = DashboardService.StaleMessage(ConfirmRecommendationUseCase.PriceChangedReason);
        var rulesConflict = DashboardService.StaleMessage(ConfirmRecommendationUseCase.RulesConflictReason);

        Assert.Equal(4, new[] { superseded, guardrails, priceMoved, rulesConflict }.Distinct().Count());
        Assert.Contains("replaced by a new recalculation", superseded);
        Assert.Contains("the product data changed", guardrails);
        Assert.Contains("price changed after the recommendation was calculated", priceMoved);
        Assert.Contains("contradict each other", rulesConflict);
    }

    [Fact]
    public void AnUnknownReason_FallsBackToTheRefreshAdvice()
    {
        Assert.Contains("Reload the page", DashboardService.StaleMessage(null));
        Assert.Contains("Reload the page", DashboardService.StaleMessage("something new"));
    }
}
