using PricePred.Application.Recommendations;
using PricePred.Web.Dashboard;

namespace PricePred.Web.UnitTests;

public class StaleMessageTests
{
    [Fact]
    public void EachConflictReason_MapsToItsOwnUkrainianExplanation()
    {
        var superseded = DashboardService.StaleMessage(ConfirmRecommendationUseCase.SupersededReason);
        var guardrails = DashboardService.StaleMessage(ConfirmRecommendationUseCase.GuardrailsReason);
        var priceMoved = DashboardService.StaleMessage(ConfirmRecommendationUseCase.PriceChangedReason);
        var rulesConflict = DashboardService.StaleMessage(ConfirmRecommendationUseCase.RulesConflictReason);

        Assert.Equal(4, new[] { superseded, guardrails, priceMoved, rulesConflict }.Distinct().Count());
        Assert.Contains("замінено новим перерахунком", superseded);
        Assert.Contains("дані товару змінилися", guardrails);
        Assert.Contains("Ціну товару змінено після розрахунку", priceMoved);
        Assert.Contains("суперечать одне одному", rulesConflict);
    }

    [Fact]
    public void AnUnknownReason_FallsBackToTheRefreshAdvice()
    {
        Assert.Contains("Оновіть сторінку", DashboardService.StaleMessage(null));
        Assert.Contains("Оновіть сторінку", DashboardService.StaleMessage("something new"));
    }
}
