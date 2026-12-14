using Bunit;
using Bunit.TestDoubles;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using PricePred.Application.Common.Interfaces;
using PricePred.Application.Dynamics;
using PricePred.Application.Recommendations;
using PricePred.Domain.Entities;
using PricePred.Domain.Enums;
using PricePred.Web.Components.Pages;
using PricePred.Web.Components.Recommendations;
using PricePred.Web.Dashboard;

namespace PricePred.Web.UnitTests;

public class SyncStatusBarTests : BunitContext
{
    private static readonly DateTime Earlier = new(2026, 10, 25, 7, 30, 0, DateTimeKind.Utc);   // 09:30 in Kyiv
    private static readonly DateTime Later = new(2026, 10, 25, 8, 30, 0, DateTimeKind.Utc);     // 10:30 in Kyiv

    private readonly IDashboardService _dashboard = Substitute.For<IDashboardService>();
    private readonly BunitPersistentComponentState _persisted;

    public SyncStatusBarTests()
    {
        _persisted = AddBunitPersistentComponentState();
        Services.AddSingleton(_dashboard);
    }

    private void Status(DynamicsSyncRun? lastImport, DateTime? lastSuccess, PricePushSummary pushes, bool mock = true) =>
        _dashboard.GetSyncStatusAsync(Arg.Any<CancellationToken>())
            .Returns(new SyncStatusView(mock, new DynamicsSyncStatus(lastImport, lastSuccess, pushes)));

    private static DynamicsSyncRun Run(bool ok, DateTime at, string? error = null) => new() { Succeeded = ok, FinishedAt = at, Error = error };

    private IRenderedComponent<SyncStatusBar> Bar(int version = 0) => Render<SyncStatusBar>(p => p.Add(c => c.Version, version));

    [Fact]
    public void AllInOrder_SaysWhenPricesWereRead_AndThatEverythingWasDelivered_AndThatItIsTheImitation()
    {
        Status(Run(true, Later), Later, PricePushSummary.Empty);

        var text = Bar().Find("section.sync").TextContent;

        Assert.Contains("ERP (імітація)", text);
        Assert.Contains("Ціни отримано: 25.10.2026 10:30", text);
        Assert.Contains("Усі ухвалені ціни передано", text);
        Assert.Empty(Bar().FindAll(".banner"));
    }

    [Fact]
    public void AgainstARealTenant_ThereIsNoImitationLabel()
    {
        Status(Run(true, Later), Later, PricePushSummary.Empty, mock: false);

        Assert.DoesNotContain("імітація", Bar().Markup);
    }

    [Fact]
    public void AFailedImport_WarnsThatTheSystemWorksOnTheLastKnownPrices_AndHowOldTheyAre()
    {
        Status(Run(false, Later, "Retail Server timed out."), Earlier, PricePushSummary.Empty);

        var banner = Bar().Find(".banner.warn").TextContent;

        Assert.Contains("Не вдалося отримати ціни з ERP (25.10.2026 10:30)", banner);
        Assert.Contains("останніми відомими цінами, отриманими 25.10.2026 09:30", banner);
        Assert.Contains("Retail Server timed out.", banner);
    }

    [Fact]
    public void ErpPricesTheGuardrailsCorrected_AreReported_WithWhatWasCorrected_UnderTheConnectedSystemsName()
    {
        var run = Run(true, Later);
        run.Adjusted = 2;
        run.AdjustmentDetails = "sku-1: ERP 130.00 -> 110.00 (Max price change exceeded)";
        _dashboard.GetSyncStatusAsync(Arg.Any<CancellationToken>())
            .Returns(new SyncStatusView(false, new DynamicsSyncStatus(run, Later, PricePushSummary.Empty), "Odoo"));

        var banner = Bar().Find(".banner.warn").TextContent;

        Assert.Contains("Ціни з Odoo, що порушували правила товару, скориговано: 2", banner);
        Assert.Contains("передаються назад у Odoo", banner);
        Assert.Contains("sku-1: ERP 130.00 -> 110.00", banner);
    }

    [Fact]
    public void NeverImported_IsSaidPlainly()
    {
        Status(null, null, PricePushSummary.Empty);

        Assert.Contains("Ціни ще не отримувалися", Bar().Markup);
    }

    [Fact]
    public void PricesOnTheirWay_AreCounted_AndATemporaryProblemIsAWarningNotAnError()
    {
        Status(Run(true, Later), Later, new PricePushSummary(3, 0, Earlier, "ERP is unreachable"));

        var cut = Bar();

        Assert.Contains("Очікують передачі в ERP: 3", cut.Markup);
        Assert.Contains("повторні спроби відбуваються автоматично", cut.Find(".banner.warn").TextContent);
        Assert.Empty(cut.FindAll(".banner.error"));
    }

    [Fact]
    public void FailedPushes_AreAnAlertWithTheError_AndCanBeRetried()
    {
        Status(Run(true, Later), Later, new PricePushSummary(0, 2, Earlier, "Unknown product 68719489871"));
        _dashboard.RetryFailedPushesAsync(Arg.Any<CancellationToken>()).Returns(2);
        var cut = Bar();

        var alert = cut.Find(".banner.error[role=alert]");
        Assert.Contains("Не вдалося передати в ERP цін: 2", alert.TextContent);
        Assert.Contains("Unknown product 68719489871", alert.TextContent);

        Status(Run(true, Later), Later, new PricePushSummary(2, 0, Earlier, null));
        cut.Find(".banner.error button").Click();

        cut.WaitForAssertion(() => Assert.Contains("знову поставлено в чергу на передачу: 2", cut.Markup));
        _dashboard.Received(1).RetryFailedPushesAsync(Arg.Any<CancellationToken>());
        Assert.Empty(cut.FindAll(".banner.error"));   // reloaded: now they are pending again
    }

    [Fact]
    public void AStatusThatCannotBeLoaded_NeverBreaksThePage()
    {
        _dashboard.GetSyncStatusAsync(Arg.Any<CancellationToken>()).Returns<SyncStatusView>(_ => throw new InvalidOperationException("db down"));

        Assert.Contains("Стан синхронізації зараз недоступний", Bar().Markup);
    }

    [Fact]
    public void ANullStatus_IsTreatedAsUnavailable()
    {
        _dashboard.GetSyncStatusAsync(Arg.Any<CancellationToken>()).Returns((SyncStatusView)null!);

        Assert.Contains("Стан синхронізації зараз недоступний", Bar().Markup);
    }

    [Fact]
    public void ANewVersionFromTheParent_ReloadsTheStatus()
    {
        Status(Run(true, Later), Later, PricePushSummary.Empty);
        var cut = Bar(version: 1);
        _dashboard.ClearReceivedCalls();

        cut.Render(p => p.Add(c => c.Version, 2));

        _dashboard.Received(1).GetSyncStatusAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public void WhilePricesAreOnTheirWay_TheStripRefreshesItself_AndStopsOnceTheyAreDelivered()
    {
        Status(Run(true, Later), Later, new PricePushSummary(1, 0, Earlier, null));
        var cut = Render<SyncStatusBar>(p => p.Add(c => c.PollInterval, TimeSpan.FromMilliseconds(20)));

        Status(Run(true, Later), Later, PricePushSummary.Empty);   // delivered meanwhile

        cut.WaitForAssertion(() => Assert.Contains("Усі ухвалені ціни передано", cut.Markup), TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void LoadsThatFinishOutOfOrder_NeverShowTheOlderAnswer()
    {
        var slowFirst = new TaskCompletionSource<SyncStatusView>();
        var calls = 0;
        _dashboard.GetSyncStatusAsync(Arg.Any<CancellationToken>()).Returns(_ => ++calls == 1
            ? slowFirst.Task
            : Task.FromResult(new SyncStatusView(true, new DynamicsSyncStatus(Run(true, Later), Later, new PricePushSummary(1, 0, Later, null)))));
        var cut = Bar(version: 1);

        cut.Render(p => p.Add(c => c.Version, 2));   // a decision: the newer load answers first ("1 waiting")
        cut.InvokeAsync(() => slowFirst.SetResult(new SyncStatusView(true, new DynamicsSyncStatus(Run(true, Earlier), Earlier, PricePushSummary.Empty))));

        cut.WaitForAssertion(() => Assert.Contains("Очікують передачі в ERP: 1", cut.Markup));
        Assert.DoesNotContain("Усі ухвалені ціни передано", cut.Markup);
    }

    [Fact]
    public void AStatusThatFailedToLoad_RecoversByItself()
    {
        var calls = 0;
        _dashboard.GetSyncStatusAsync(Arg.Any<CancellationToken>()).Returns(_ => ++calls == 1
            ? Task.FromException<SyncStatusView>(new InvalidOperationException("db restarting"))
            : Task.FromResult(new SyncStatusView(true, new DynamicsSyncStatus(Run(true, Later), Later, PricePushSummary.Empty))));

        var cut = Render<SyncStatusBar>(p => p.Add(c => c.PollInterval, TimeSpan.FromMilliseconds(20)));

        cut.WaitForAssertion(() => Assert.Contains("Ціни отримано", cut.Markup), TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void TheInteractiveInstance_ReusesThePrerenderedStatus()
    {
        Status(Run(true, Later), Later, PricePushSummary.Empty);
        Bar();
        _persisted.TriggerOnPersisting();
        _dashboard.ClearReceivedCalls();

        var second = Bar();

        Assert.Contains("Ціни отримано", second.Markup);
        _dashboard.DidNotReceiveWithAnyArgs().GetSyncStatusAsync(default);
    }
}

public class SyncInPagesTests : BunitContext
{
    private readonly IDashboardService _dashboard = Substitute.For<IDashboardService>();
    private readonly Product _product = Fixtures.Product();

    public SyncInPagesTests()
    {
        AddBunitPersistentComponentState();
        Services.AddSingleton(_dashboard);
        _dashboard.GetProductAsync(_product.Id, Arg.Any<CancellationToken>()).Returns(_ => Fixtures.View(_product));
        _dashboard.GetAuditAsync(_product.Id, Arg.Any<CancellationToken>()).Returns(new[]
        {
            new AuditLogItem(3, DateTime.UtcNow, 108m, 104m, AuditSource.Dynamics, null, null, null),
        });
        _dashboard.GetRecommendationHistoryAsync(_product.Id, Arg.Any<CancellationToken>()).Returns(Array.Empty<PriceRecommendation>());
    }

    private static PricePush Push(PricePushStatus status, decimal price, string? error = null, int attempts = 1) => new()
    {
        Id = Guid.NewGuid(), ExternalProductId = "68719489871", Price = price, Status = status, Attempts = attempts,
        CreatedAt = DateTime.UtcNow, NextAttemptAt = DateTime.UtcNow, LastAttemptAt = DateTime.UtcNow, LastError = error,
    };

    [Fact]
    public void History_ShowsWhatWasSentToDynamics_WithStateAttemptsAndError()
    {
        _product.ExternalId = "68719489871";
        _dashboard.GetPushesAsync(_product.Id, Arg.Any<CancellationToken>()).Returns(new[]
        {
            Push(PricePushStatus.Failed, 110m, "Unknown product", attempts: 2),
            Push(PricePushStatus.Succeeded, 108m),
            Push(PricePushStatus.Superseded, 105m, attempts: 0),
        });

        var cut = Render<ProductHistory>(p => p.Add(c => c.ProductId, _product.Id));
        var section = cut.Find("section[aria-labelledby=sync-title]");
        var rows = section.QuerySelectorAll("tbody tr");

        Assert.Contains("68719489871", section.TextContent);
        Assert.Equal(3, rows.Length);
        Assert.Contains("Помилка передачі", rows[0].TextContent);
        Assert.Contains("Unknown product", rows[0].TextContent);
        Assert.Contains("Передано", rows[1].TextContent);
        Assert.Contains("Замінено новішою ціною", rows[2].TextContent);
    }

    [Fact]
    public void History_OfAnUnlinkedProduct_SaysNothingIsSent()
    {
        _product.ExternalId = null;

        var cut = Render<ProductHistory>(p => p.Add(c => c.ProductId, _product.Id));

        Assert.Contains("не пов'язаний з ERP", cut.Find("section[aria-labelledby=sync-title]").TextContent);
    }

    [Fact]
    public void History_PriceChangesImportedFromDynamics_AreAttributedToIt()
    {
        var cut = Render<ProductHistory>(p => p.Add(c => c.ProductId, _product.Id));

        Assert.Contains("ERP", cut.Find("section[aria-labelledby=audit-title] tbody tr").TextContent);
    }

    [Fact]
    public void ADecisionWhosePriceWasQueued_SaysItWillReachDynamics()
    {
        var rec = Fixtures.Recommendation(_product.Id);
        _dashboard.GetCurrentRecommendationAsync(_product.Id, Arg.Any<CancellationToken>()).Returns(rec);
        _dashboard.ConfirmAsync(_product.Id, rec.Recommendation.Id, Arg.Any<CancellationToken>())
            .Returns(new ActionResult(ActionKind.Success, NewPrice: 108m, DynamicsPushQueued: true));
        var cut = Render<RecommendationDetail>(p => p.Add(c => c.ProductId, _product.Id));

        cut.Find("button.primary").Click();

        cut.WaitForAssertion(() => Assert.Contains("Її буде передано в ERP.", cut.Find(".banner.ok").TextContent));
    }
}

public class SyncTextTests
{
    [Fact]
    public void EveryPushStatus_HasItsOwnUkrainianName()
    {
        var names = Enum.GetValues<PricePushStatus>().Select(Uk.PushStatus).ToList();

        Assert.Equal(names.Count, names.Distinct().Count());
        Assert.DoesNotContain(names, n => Enum.GetNames<PricePushStatus>().Contains(n));   // none falls back to the raw enum name
    }

    [Fact]
    public void PriceChangesFromDynamics_AreLabelledAsSuch()
    {
        Assert.Equal("ERP", Uk.Source(AuditSource.Dynamics));
    }

    [Fact]
    public void AConcurrentPriceChange_HasItsOwnExplanation()
    {
        var text = DashboardService.StaleMessage(ConfirmRecommendationUseCase.ConcurrentPriceChangeReason);

        Assert.Contains("імпортом цін з ERP", text);
        Assert.NotEqual(DashboardService.StaleMessage(ConfirmRecommendationUseCase.SupersededReason), text);
    }
}
