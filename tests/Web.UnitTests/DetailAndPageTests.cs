using Bunit;
using Bunit.TestDoubles;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using PricePred.Application.Pricing;
using PricePred.Application.Recommendations;
using PricePred.Domain.Entities;
using PricePred.Domain.Enums;
using PricePred.Web.Auth;
using PricePred.Web.Components.Pages;
using PricePred.Web.Components.Recommendations;
using PricePred.Web.Dashboard;

namespace PricePred.Web.UnitTests;

internal static class Fixtures
{
    public static Product Product(Guid? id = null, decimal current = 100m) => new()
    {
        Id = id ?? Guid.NewGuid(), Name = "Кросівки", Category = "sports", Cost = 60m, CurrentPrice = current,
        MinPrice = 80m, MaxPrice = 130m, MinMarginThreshold = 0.15m, MaxPriceChangePercent = 0.10m,
    };

    public static ProductView View(Product p, bool feasible = true) => new(p,
        feasible ? new FeasibleBounds(90m, 110m, true, 70.59m, 90m, 110m) : new FeasibleBounds(111.77m, 111.77m, false, 111.76m, 90m, 110m));

    public static RecommendationView Recommendation(Guid productId, decimal price = 108m, bool binding = true,
        RecommendationStatus status = RecommendationStatus.PendingReview, string? reason = null, decimal? basePrice = 100m) =>
        new(new PriceRecommendation
        {
            Id = Guid.NewGuid(), ProductId = productId, BasePrice = basePrice, RecommendedPrice = price, PredictedDemand = 4.2f, ElasticityCoefficient = -1.25m,
            Status = status, GuardrailReason = reason, ModelVersion = "rf-v2-x", CreatedAt = DateTime.UtcNow,
        }, ExplanationView.Parse(
            "{\"shap\":{\"stock_level\":-2.5,\"seasonality\":0.7},\"constraint\":{\"isBinding\":" + (binding ? "true" : "false") +
            ",\"bound\":" + (binding ? "\"upper\"" : "null") + ",\"lowerBound\":90,\"upperBound\":110,\"isFeasible\":true}}"));

    public static PendingRecommendationItem Item(string name, decimal current = 100m, decimal rec = 108m, PriceBound? bound = PriceBound.Upper,
        RecommendationStatus status = RecommendationStatus.PendingReview) =>
        new(Guid.NewGuid(), Guid.NewGuid(), name, "sports", current, rec, 4f, -1m, status, bound, null, DateTime.UtcNow);

    public static PagedResult<PendingRecommendationItem> Page(params PendingRecommendationItem[] items) =>
        new(items, items.Length, 1, 50);
}

public class RecommendationDetailTests : BunitContext
{
    private readonly IDashboardService _dashboard = Substitute.For<IDashboardService>();
    private readonly Product _product = Fixtures.Product();
    private RecommendationView _rec = null!;
    private int _decided;

    public RecommendationDetailTests()
    {
        Services.AddSingleton(_dashboard);
        _rec = Fixtures.Recommendation(_product.Id);
        _dashboard.GetProductAsync(_product.Id, Arg.Any<CancellationToken>()).Returns(Fixtures.View(_product));
        _dashboard.GetCurrentRecommendationAsync(_product.Id, Arg.Any<CancellationToken>()).Returns(_ => _rec);
    }

    private IRenderedComponent<RecommendationDetail> Detail(int version = 0, Guid? productId = null) =>
        Render<RecommendationDetail>(p => p
            .Add(c => c.ProductId, productId ?? _product.Id).Add(c => c.Version, version)
            .Add(c => c.OnDecided, () => { _decided++; }));

    [Fact]
    public void ShowsTheProduct_ThePrices_TheChange_TheStatus_AndTheAllowedRange()
    {
        var cut = Detail();

        Assert.Equal("Кросівки", cut.Find("h2").TextContent);
        var text = cut.Find("dl.facts").TextContent;
        Assert.Contains("100,00", text);          // current
        Assert.Contains("108,00", text);          // recommended
        Assert.Contains("+8,0%", text);           // change
        Assert.Contains("Очікує перегляду", text);
        Assert.Contains("90,00 – 110,00", text);  // allowed range
    }

    [Fact]
    public void BindingConstraint_ShowsThePolicyBanner_AndTheShapChart()
    {
        var cut = Detail();

        Assert.Contains("але ваша політика зміни цін обмежує її", cut.Markup);
        Assert.Equal(2, cut.FindAll("g.bar-row").Count);
    }

    [Fact]
    public void InteriorOptimum_ShowsNoPolicyBanner()
    {
        _rec = Fixtures.Recommendation(_product.Id, binding: false);

        Assert.DoesNotContain("політика зміни цін", Detail().Markup);
    }

    [Fact]
    public void WhenThePriceMovedSinceTheCalculation_TheManagerIsToldBothPrices()
    {
        _rec = Fixtures.Recommendation(_product.Id, basePrice: 92m);   // the product is at 100 now

        var notice = Detail().Find("p.banner.info").TextContent;

        Assert.Contains("Ціну товару змінено після розрахунку", notice);
        Assert.Contains("92,00", notice);
        Assert.Contains("100,00", notice);
    }

    [Theory]
    [InlineData(100.0)]   // unchanged
    [InlineData(null)]    // recommendation created before BasePrice existed
    public void WhenThePriceDidNotMove_NoPriceChangedNoticeIsShown(double? basePrice)
    {
        _rec = Fixtures.Recommendation(_product.Id, basePrice: (decimal?)basePrice);

        Assert.DoesNotContain("Ціну товару змінено після розрахунку", Detail().Markup);
    }

    [Fact]
    public void GuardrailAdjustedRecommendations_ExplainWhy()
    {
        _rec = Fixtures.Recommendation(_product.Id, status: RecommendationStatus.SystemAdjusted, reason: "Minimum margin violated");

        var markup = Detail().Markup;

        Assert.Contains("Скориговано системою", markup);
        Assert.Contains("Minimum margin violated", markup);
    }

    [Fact]
    public void Confirm_SendsTheProductAndTheShownRecommendationId_ThenShowsSuccessAndNotifiesTheParent()
    {
        _dashboard.ConfirmAsync(_product.Id, _rec.Recommendation.Id, Arg.Any<CancellationToken>())
            .Returns(new ActionResult(ActionKind.Success, NewPrice: 108m));
        var cut = Detail();
        _rec = Fixtures.Recommendation(_product.Id); // after confirming, the queue no longer has one: simulate by returning a fresh rec
        _dashboard.GetCurrentRecommendationAsync(_product.Id, Arg.Any<CancellationToken>()).Returns((RecommendationView?)null);

        cut.Find("button.primary").Click();

        cut.WaitForAssertion(() => Assert.Contains("Ціну підтверджено та застосовано", cut.Markup));
        Assert.Contains("108,00", cut.Find("div.banner.ok, p.banner.ok").TextContent);
        Assert.Equal(1, _decided);
        Assert.Contains("немає рекомендації, що очікує перегляду", cut.Markup);
    }

    [Fact]
    public void Confirm_WhenTheRecommendationWasSuperseded_ShowsTheStaleMessageWithARefreshButton_ThatReloads()
    {
        var shown = _rec.Recommendation.Id;
        _dashboard.ConfirmAsync(_product.Id, shown, Arg.Any<CancellationToken>())
            .Returns(new ActionResult(ActionKind.Stale, "Рекомендацію замінено новим перерахунком. Оновіть сторінку та повторіть дію."));
        var cut = Detail();

        cut.Find("button.primary").Click();
        cut.WaitForAssertion(() => Assert.Contains("замінено новим перерахунком", cut.Markup));
        Assert.Equal(0, _decided);

        var newer = Fixtures.Recommendation(_product.Id, price: 110m);
        _rec = newer;
        cut.Find("p.banner.error button").Click();

        cut.WaitForAssertion(() => Assert.Contains("110,00", cut.Find("dl.facts").TextContent));
        Assert.DoesNotContain("замінено новим перерахунком", cut.Find("section.detail").TextContent.Replace("з'явилася нова рекомендація", ""));
    }

    [Fact]
    public void OverrideRejectedByTheServer_ShowsTheReasonUnderTheField_NotAsASuccess()
    {
        _dashboard.OverrideAsync(_product.Id, 105m, _rec.Recommendation.Id, Arg.Any<CancellationToken>())
            .Returns(new ActionResult(ActionKind.Invalid, "Ціна не відповідає правилам товару. Дозволений діапазон: від 95,00 до 100,00.", LowerBound: 95m, UpperBound: 100m));
        var cut = Detail();

        cut.Find("input").Input("105");
        cut.Find("form").Submit();

        cut.WaitForAssertion(() => Assert.Contains("Дозволений діапазон: від 95,00 до 100,00", cut.Find("p[role=alert]").TextContent));
        Assert.Empty(cut.FindAll("p.banner.ok"));
        Assert.Equal(0, _decided);
    }

    [Fact]
    public void OverrideAccepted_ShowsSuccessAndNotifiesTheParent()
    {
        _dashboard.OverrideAsync(_product.Id, 99.5m, _rec.Recommendation.Id, Arg.Any<CancellationToken>())
            .Returns(new ActionResult(ActionKind.Success, NewPrice: 99.5m));
        var cut = Detail();

        cut.Find("input").Input("99,5");
        cut.Find("form").Submit();

        cut.WaitForAssertion(() => Assert.Contains("Власну ціну застосовано", cut.Markup));
        Assert.Equal(1, _decided);
    }

    [Fact]
    public void ClientSideValidation_StopsAnOutOfRangePrice_BeforeAnyServerCall()
    {
        var cut = Detail();

        cut.Find("input").Input("500");
        cut.Find("form").Submit();

        _dashboard.DidNotReceiveWithAnyArgs().OverrideAsync(default, default, default, default);
    }

    [Fact]
    public void NoPendingRecommendation_ShowsAnEmptyStateWithoutActions()
    {
        _dashboard.GetCurrentRecommendationAsync(_product.Id, Arg.Any<CancellationToken>()).Returns((RecommendationView?)null);

        var cut = Detail();

        Assert.Contains("немає рекомендації, що очікує перегляду", cut.Markup);
        Assert.Empty(cut.FindAll("button.primary"));
        Assert.Empty(cut.FindAll("input"));
    }

    [Fact]
    public void UnknownProduct_ShowsNotFound()
    {
        var missing = Guid.NewGuid();
        _dashboard.GetProductAsync(missing, Arg.Any<CancellationToken>()).Returns((ProductView?)null);

        Assert.Contains("Товар не знайдено", Detail(productId: missing).Markup);
    }

    [Fact]
    public void RulesThatContradictEachOther_DisableTheManualPriceField()
    {
        _dashboard.GetProductAsync(_product.Id, Arg.Any<CancellationToken>()).Returns(Fixtures.View(_product, feasible: false));

        Assert.True(Detail().Find("input").HasAttribute("disabled"));
    }

    [Fact]
    public void WhenARecalculationReplacesTheShownRecommendation_TheManagerIsToldAndSeesTheNewOne()
    {
        var cut = Detail();
        var firstId = _rec.Recommendation.Id;

        _rec = Fixtures.Recommendation(_product.Id, price: 104m);
        cut.Render(p => p.Add(c => c.ProductId, _product.Id).Add(c => c.Version, 1));

        cut.WaitForAssertion(() => Assert.Contains("з'явилася нова рекомендація", cut.Markup));
        Assert.Contains("104,00", cut.Find("dl.facts").TextContent);
        Assert.NotEqual(firstId, _rec.Recommendation.Id);
    }

    [Fact]
    public void ADatabaseErrorWhileLoading_ShowsARecoverableMessage_AndRetryWorks()
    {
        var fail = true;
        _dashboard.GetProductAsync(_product.Id, Arg.Any<CancellationToken>())
            .Returns(_ => fail ? throw new InvalidOperationException("db down") : Task.FromResult<ProductView?>(Fixtures.View(_product)));

        var cut = Detail();

        Assert.Contains("Не вдалося завантажити дані товару", cut.Find("p[role=alert]").TextContent);
        fail = false;
        cut.Find("p[role=alert] button").Click();

        cut.WaitForAssertion(() => Assert.Equal("Кросівки", cut.Find("h2").TextContent));
        Assert.Empty(cut.FindAll("p[role=alert]"));
    }

    [Fact]
    public void ADatabaseErrorWhileConfirming_ShowsAMessage_InsteadOfCrashingTheCircuit()
    {
        _dashboard.ConfirmAsync(_product.Id, _rec.Recommendation.Id, Arg.Any<CancellationToken>())
            .Returns<ActionResult>(_ => throw new InvalidOperationException("db down"));
        var cut = Detail();

        cut.Find("button.primary").Click();

        cut.WaitForAssertion(() => Assert.Contains("помилку сервера", cut.Find("p.banner.error").TextContent));
        Assert.False(cut.Find("button.primary").HasAttribute("disabled"));   // usable again
        Assert.Equal(0, _decided);
    }

    [Fact]
    public void WhileADecisionIsInFlight_BothActionsAreLocked_SoADoubleClickCannotRaceItself()
    {
        var gate = new TaskCompletionSource<ActionResult>();
        _dashboard.ConfirmAsync(_product.Id, _rec.Recommendation.Id, Arg.Any<CancellationToken>()).Returns(_ => gate.Task);
        var cut = Detail();

        cut.Find("button.primary").Click();

        Assert.True(cut.Find("button.primary").HasAttribute("disabled"));
        Assert.True(cut.Find(".price-editor input").HasAttribute("disabled"));
        gate.SetResult(new ActionResult(ActionKind.Success, NewPrice: 108m));
        cut.WaitForAssertion(() => Assert.Equal(1, _decided));
        _dashboard.Received(1).ConfirmAsync(_product.Id, Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void ALinkToTheReadOnlyHistoryIsAlwaysOffered()
    {
        Assert.Equal($"/products/{_product.Id}/history", Detail().Find("a.btn.link").GetAttribute("href"));
    }
}

public class RecommendationsPageTests : BunitContext
{
    private readonly IDashboardService _dashboard = Substitute.For<IDashboardService>();
    private readonly RecalculationEvents _events = new();
    private readonly PendingRecommendationItem _shoes = Fixtures.Item("Кросівки");
    private readonly PendingRecommendationItem _phone = Fixtures.Item("Телефон", 50m, 52.5m, bound: null, status: RecommendationStatus.SystemAdjusted);

    private readonly BunitPersistentComponentState _persisted;

    public RecommendationsPageTests()
    {
        _persisted = AddBunitPersistentComponentState();
        Services.AddSingleton(_dashboard);
        Services.AddSingleton(_events);
        _dashboard.GetCategoriesAsync(Arg.Any<CancellationToken>()).Returns(new[] { "electronics", "sports" });
        _dashboard.GetPendingAsync(Arg.Any<PendingQuery>(), Arg.Any<CancellationToken>()).Returns(_ => Fixtures.Page(_shoes, _phone));
        _dashboard.GetProductAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(ci => Fixtures.View(Fixtures.Product(ci.Arg<Guid>())));
        _dashboard.GetCurrentRecommendationAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(ci => Fixtures.Recommendation(ci.Arg<Guid>()));
    }

    [Fact]
    public void ListsTheQueue_WithCurrentRecommendedAndChangeColumns_AndTheLimitBadge()
    {
        var cut = Render<Recommendations>();

        var rows = cut.FindAll("table.selectable tbody tr");
        Assert.Equal(2, rows.Count);
        Assert.Contains("Кросівки", rows[0].TextContent);
        Assert.Contains("100,00", rows[0].TextContent);
        Assert.Contains("108,00", rows[0].TextContent);
        Assert.Contains("+8,0%", rows[0].TextContent);
        Assert.Contains("верхня межа", rows[0].TextContent);
        Assert.DoesNotContain("межа", rows[1].TextContent);
        Assert.Contains("Скориговано системою", rows[1].TextContent);
        Assert.Contains("Знайдено: 2", cut.Find("p.count").TextContent);
    }

    [Fact]
    public void AnInteractiveInstance_ReusesTheStatePrerenderingPersisted_WithoutRequeryingOrFlickering()
    {
        var first = Render<Recommendations>();            // the server-render pass: loads from the service and registers for persisting
        Assert.Equal(2, first.FindAll("table.selectable tbody tr").Count);
        _persisted.TriggerOnPersisting();                 // ...which writes its data into the page state
        _dashboard.ClearReceivedCalls();

        var second = Render<Recommendations>();           // the interactive instance that takes over

        Assert.Equal(2, second.FindAll("table.selectable tbody tr").Count);   // rows are there on the very first render
        _dashboard.DidNotReceiveWithAnyArgs().GetPendingAsync(default!, default);
        _dashboard.DidNotReceiveWithAnyArgs().GetCategoriesAsync(default);
    }

    [Fact]
    public void NothingIsSelectedInitially_ASelectionHintIsShown()
    {
        var cut = Render<Recommendations>();

        Assert.Contains("Виберіть товар у списку", cut.Find("aside.side").TextContent);
        Assert.Empty(cut.FindAll("section.detail"));
    }

    [Fact]
    public void ClickingARow_OpensTheDetailPanelForThatProduct()
    {
        var cut = Render<Recommendations>();

        cut.FindAll("table.selectable tbody tr")[0].Click();

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("section.detail")));
        Assert.Contains("selected", cut.FindAll("table.selectable tbody tr")[0].ClassList);
        _dashboard.Received().GetProductAsync(_shoes.ProductId, Arg.Any<CancellationToken>());
        Assert.Equal("true", cut.FindAll("button.rowbtn")[0].GetAttribute("aria-pressed"));
        Assert.Equal("false", cut.FindAll("button.rowbtn")[1].GetAttribute("aria-pressed"));
    }

    [Fact]
    public void TheNameButton_IsTheKeyboardWayToOpenTheDetail()
    {
        var cut = Render<Recommendations>();

        cut.FindAll("button.rowbtn")[1].Click();

        cut.WaitForAssertion(() => _dashboard.Received().GetProductAsync(_phone.ProductId, Arg.Any<CancellationToken>()));
    }

    [Fact]
    public void ChangingFilters_RequeriesWithThoseFiltersFromPageOne()
    {
        var cut = Render<Recommendations>();
        _dashboard.ClearReceivedCalls();

        cut.Find("#category").Change("sports");
        cut.Find("#sort").Change(nameof(PendingSort.Name));
        cut.Find("input[type=checkbox]").Change(true);

        _dashboard.Received().GetPendingAsync(
            Arg.Is<PendingQuery>(q => q.Category == "sports" && q.Sort == PendingSort.Name && q.OnlyConstraintBinding && q.Page == 1),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public void Search_IsAppliedOnSubmit()
    {
        var cut = Render<Recommendations>();
        _dashboard.ClearReceivedCalls();

        cut.Find("#search").Change("кросівки");
        cut.Find("form.filters").Submit();

        _dashboard.Received().GetPendingAsync(Arg.Is<PendingQuery>(q => q.Search == "кросівки"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void Paging_RequestsTheNextAndPreviousPage()
    {
        _dashboard.GetPendingAsync(Arg.Any<PendingQuery>(), Arg.Any<CancellationToken>())
            .Returns(ci => new PagedResult<PendingRecommendationItem>(new[] { _shoes }, 120, ci.Arg<PendingQuery>().Page, 50));
        var cut = Render<Recommendations>();
        Assert.True(cut.FindAll("nav.pager button")[0].HasAttribute("disabled"));   // first page: no "back"

        cut.FindAll("nav.pager button")[1].Click();
        _dashboard.Received().GetPendingAsync(Arg.Is<PendingQuery>(q => q.Page == 2), Arg.Any<CancellationToken>());
        Assert.Contains("Сторінка 2 з 3", cut.Find("nav.pager").TextContent);

        cut.FindAll("nav.pager button")[0].Click();
        _dashboard.Received().GetPendingAsync(Arg.Is<PendingQuery>(q => q.Page == 1), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void EmptyQueue_ShowsAFriendlyMessage()
    {
        _dashboard.GetPendingAsync(Arg.Any<PendingQuery>(), Arg.Any<CancellationToken>()).Returns(Fixtures.Page());

        Assert.Contains("Немає рекомендацій, що очікують перегляду", Render<Recommendations>().Markup);
    }

    [Fact]
    public void AFailingCategoryFilter_DoesNotPreventTheQueueFromLoading()
    {
        _dashboard.GetCategoriesAsync(Arg.Any<CancellationToken>()).Returns<IReadOnlyList<string>>(_ => throw new InvalidOperationException("db"));

        var cut = Render<Recommendations>();

        Assert.Equal(2, cut.FindAll("table.selectable tbody tr").Count);
        Assert.Single(cut.FindAll("#category option"));   // just "all categories"
    }

    [Fact]
    public async Task WhenThePageWeAreOnEmptiesOut_ThePageStepsBack_AndThePagerStaysAvailable()
    {
        var shrunk = false;
        _dashboard.GetPendingAsync(Arg.Any<PendingQuery>(), Arg.Any<CancellationToken>()).Returns(ci =>
        {
            var q = ci.Arg<PendingQuery>();
            // 120 items = 3 pages, until the user is on page 3 and its rows get decided: now only 60 remain = 2 pages
            var total = shrunk ? 60 : 120;
            var items = q.Page * 50 > total + 49 ? Array.Empty<PendingRecommendationItem>() : new[] { _shoes };
            return new PagedResult<PendingRecommendationItem>(items, total, q.Page, 50);
        });
        var cut = Render<Recommendations>();
        cut.FindAll("nav.pager button")[1].Click();                       // page 2
        cut.FindAll("nav.pager button")[1].Click();                       // page 3
        Assert.Contains("Сторінка 3 з 3", cut.Find("nav.pager").TextContent);
        _dashboard.ClearReceivedCalls();

        shrunk = true;
        await _events.RaiseAsync(1);                                      // a reload that stays on the current page (recalculation / decision)

        cut.WaitForAssertion(() => Assert.Contains("Сторінка 2 з 2", cut.Find("nav.pager").TextContent));
        Assert.Single(cut.FindAll("table.selectable tbody tr"));          // real rows, not the empty-state message
        Assert.DoesNotContain("Немає рекомендацій", cut.Markup);
    }

    [Fact]
    public void AnEmptyPageBeyondTheEnd_StillShowsThePager_SoTheUserIsNeverStranded()
    {
        _dashboard.GetPendingAsync(Arg.Any<PendingQuery>(), Arg.Any<CancellationToken>())
            .Returns(new PagedResult<PendingRecommendationItem>(Array.Empty<PendingRecommendationItem>(), 120, 1, 50));

        var cut = Render<Recommendations>();

        Assert.Contains("Немає рекомендацій", cut.Markup);
        Assert.NotEmpty(cut.FindAll("nav.pager"));
    }

    [Fact]
    public void ALoadFailure_IsShownAsAnAlert_NotAsAnUnhandledException()
    {
        _dashboard.GetPendingAsync(Arg.Any<PendingQuery>(), Arg.Any<CancellationToken>()).Returns<PagedResult<PendingRecommendationItem>>(_ => throw new InvalidOperationException("db down"));

        var cut = Render<Recommendations>();

        Assert.Contains("Не вдалося завантажити рекомендації", cut.Find("[role=alert]").TextContent);
    }

    [Fact]
    public async Task ARecalculation_RefreshesTheListWithoutAPageReload_AndSaysSo()
    {
        var cut = Render<Recommendations>();
        var fresh = Fixtures.Item("Новий товар");
        _dashboard.GetPendingAsync(Arg.Any<PendingQuery>(), Arg.Any<CancellationToken>()).Returns(Fixtures.Page(fresh));

        await _events.RaiseAsync(42);

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("Новий товар", cut.Find("table.selectable").TextContent);
            Assert.Contains("оновлено рекомендацій — 42", cut.Markup);
        });
    }

    [Fact]
    public async Task ARecalculation_AlsoRefreshesTheOpenDetail()
    {
        var cut = Render<Recommendations>();
        cut.FindAll("button.rowbtn")[0].Click();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("section.detail")));
        _dashboard.ClearReceivedCalls();

        await _events.RaiseAsync(1);

        cut.WaitForAssertion(() => _dashboard.Received().GetCurrentRecommendationAsync(_shoes.ProductId, Arg.Any<CancellationToken>()));
    }

    [Fact]
    public async Task DisposedPages_StopListening()
    {
        var cut = Render<Recommendations>();
        _dashboard.ClearReceivedCalls();

        await DisposeComponentsAsync();
        await _events.RaiseAsync(1);

        await _dashboard.DidNotReceiveWithAnyArgs().GetPendingAsync(default!, default);
        Assert.NotNull(cut);
    }
}

public class ProductHistoryPageTests : BunitContext
{
    private readonly IDashboardService _dashboard = Substitute.For<IDashboardService>();
    private readonly Product _product = Fixtures.Product();

    public ProductHistoryPageTests()
    {
        AddBunitPersistentComponentState();
        Services.AddSingleton(_dashboard);
        _dashboard.GetProductAsync(_product.Id, Arg.Any<CancellationToken>()).Returns(Fixtures.View(_product));
        _dashboard.GetAuditAsync(_product.Id, Arg.Any<CancellationToken>()).Returns(new[]
        {
            new AuditLogItem(2, DateTime.UtcNow, 105m, 108m, AuditSource.Manager, "rf-v2-x", Guid.NewGuid(), "manager@pricepred.local"),
            new AuditLogItem(1, DateTime.UtcNow.AddDays(-1), 100m, 105m, AuditSource.Model, null, null, null),
        });
        _dashboard.GetRecommendationHistoryAsync(_product.Id, Arg.Any<CancellationToken>()).Returns(new[]
        {
            new PriceRecommendation { Id = Guid.NewGuid(), BasePrice = 100m, RecommendedPrice = 108m, DecidedPrice = 108m, Status = RecommendationStatus.Confirmed, CreatedAt = DateTime.UtcNow, DecidedAt = DateTime.UtcNow },
            new PriceRecommendation { Id = Guid.NewGuid(), RecommendedPrice = 104m, Status = RecommendationStatus.Superseded, CreatedAt = DateTime.UtcNow.AddHours(-3), DecidedAt = DateTime.UtcNow.AddHours(-2), ConstraintBound = PriceBound.Upper },
        });
    }

    private IRenderedComponent<ProductHistory> Page(Guid? id = null) =>
        Render<ProductHistory>(p => p.Add(c => c.ProductId, id ?? _product.Id));

    [Fact]
    public void ShowsTheAuditLogNewestFirst_WithSourceUserAndModelVersion_AndSaysItIsReadOnly()
    {
        var cut = Page();

        Assert.Contains("Журнал лише для читання", cut.Markup);
        var rows = cut.FindAll("section[aria-labelledby=audit-title] tbody tr");
        Assert.Equal(2, rows.Count);
        Assert.Contains("108,00", rows[0].TextContent);
        Assert.Contains("Менеджер", rows[0].TextContent);
        Assert.Contains("manager@pricepred.local", rows[0].TextContent);
        Assert.Contains("rf-v2-x", rows[0].TextContent);
        Assert.Contains("Модель", rows[1].TextContent);
        Assert.Contains("+2,9%", rows[0].TextContent);   // 105 -> 108
    }

    [Fact]
    public void ShowsEveryRecommendationIncludingSupersededOnes_WithTheAppliedPriceAndTheBasePrice()
    {
        var cut = Page();
        var rows = cut.FindAll("section[aria-labelledby=recs-title] tbody tr");

        Assert.Equal(2, rows.Count);
        Assert.Contains("Базова ціна", cut.Find("section[aria-labelledby=recs-title] thead").TextContent);
        Assert.Contains("100,00", rows[0].TextContent);   // base price of the first recommendation
        Assert.Contains("—", rows[1].TextContent);        // the second one predates BasePrice
        Assert.Contains("Підтверджено", rows[0].TextContent);
        Assert.Contains("108,00", rows[0].TextContent);
        Assert.Contains("Замінено новою", rows[1].TextContent);
        Assert.Contains("верхня межа", rows[1].TextContent);
    }

    [Fact]
    public void AuditLogHasNoEditOrDeleteControls()
    {
        var cut = Page();

        Assert.Empty(cut.FindAll("section[aria-labelledby=audit-title] button"));
        Assert.Empty(cut.FindAll("section[aria-labelledby=audit-title] input"));
    }

    [Fact]
    public void EmptyHistories_ShowFriendlyMessages()
    {
        _dashboard.GetAuditAsync(_product.Id, Arg.Any<CancellationToken>()).Returns(Array.Empty<AuditLogItem>());
        _dashboard.GetRecommendationHistoryAsync(_product.Id, Arg.Any<CancellationToken>()).Returns(Array.Empty<PriceRecommendation>());

        var markup = Page().Markup;

        Assert.Contains("Змін цін ще не було.", markup);
        Assert.Contains("Рекомендацій ще не було.", markup);
    }

    [Fact]
    public void UnknownProduct_ShowsNotFound()
    {
        var missing = Guid.NewGuid();
        _dashboard.GetProductAsync(missing, Arg.Any<CancellationToken>()).Returns((ProductView?)null);

        Assert.Contains("Товар не знайдено", Page(missing).Markup);
    }

    [Fact]
    public void ADatabaseError_ShowsAMessage_InsteadOfCrashingTheCircuit()
    {
        _dashboard.GetAuditAsync(_product.Id, Arg.Any<CancellationToken>()).Returns<IReadOnlyList<AuditLogItem>>(_ => throw new InvalidOperationException("db"));

        Assert.Contains("Не вдалося завантажити історію", Page().Find("[role=alert]").TextContent);
    }

    [Fact]
    public void ALinkBackToTheQueueIsOffered()
    {
        Assert.Equal("/", Page().Find("p > a").GetAttribute("href"));
    }
}

public class RecalculationEventsTests
{
    [Fact]
    public async Task Raise_CallsEverySubscriberWithTheCount()
    {
        var events = new RecalculationEvents();
        var seen = new List<int>();
        events.Subscribe(n => { seen.Add(n); return Task.CompletedTask; });
        events.Subscribe(n => { seen.Add(n * 10); return Task.CompletedTask; });

        await events.RaiseAsync(3);

        Assert.Equal(new[] { 3, 30 }, seen.Order());
    }

    [Fact]
    public async Task DisposingASubscription_StopsDelivery()
    {
        var events = new RecalculationEvents();
        var calls = 0;
        var sub = events.Subscribe(_ => { calls++; return Task.CompletedTask; });

        await events.RaiseAsync(1);
        sub.Dispose();
        await events.RaiseAsync(1);

        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task AFailingSubscriber_NeverPreventsTheOthersFromBeingNotified()
    {
        var events = new RecalculationEvents();
        var reached = false;
        events.Subscribe(_ => throw new InvalidOperationException("circuit closed"));
        events.Subscribe(_ => Task.FromException(new ObjectDisposedException("x")));
        events.Subscribe(_ => { reached = true; return Task.CompletedTask; });

        await events.RaiseAsync(1);

        Assert.True(reached);
    }

    [Fact]
    public async Task RaisingWithNoSubscribers_IsFine()
    {
        await new RecalculationEvents().RaiseAsync(5);
    }
}

public class AuthPrincipalTests
{
    [Theory]
    [InlineData("/", "/")]
    [InlineData("/products/abc/history", "/products/abc/history")]
    [InlineData("/?x=1", "/?x=1")]
    public void SafeReturnUrl_KeepsLocalPaths(string url, string expected) => Assert.Equal(expected, AuthPrincipal.SafeReturnUrl(url));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("https://evil.example/phish")]
    [InlineData("//evil.example")]
    [InlineData("/\\evil.example")]
    [InlineData("javascript:alert(1)")]
    [InlineData("evil.example/x")]
    [InlineData("/redirect?to=http://evil.example")]
    [InlineData("/\t/evil.example")]     // browsers strip the tab: becomes //evil.example
    [InlineData("/\n/evil.example")]
    [InlineData("/\r/evil.example")]
    [InlineData("/ok\\..\\evil")]
    [InlineData("/a\u0000b")]
    public void SafeReturnUrl_RejectsAnythingThatCouldLeaveTheSite(string? url)
    {
        Assert.Equal("/", AuthPrincipal.SafeReturnUrl(url));
    }
}
