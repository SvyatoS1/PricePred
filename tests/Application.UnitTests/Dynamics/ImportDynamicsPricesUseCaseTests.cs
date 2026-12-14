using NSubstitute;
using NSubstitute.ExceptionExtensions;
using PricePred.Application.Common.Exceptions;
using PricePred.Application.Common.Interfaces;
using PricePred.Application.Common.Models;
using PricePred.Application.Dynamics;
using PricePred.Application.Pricing;
using PricePred.Domain.Entities;
using PricePred.Domain.Enums;

namespace PricePred.Application.UnitTests.Dynamics;

public class ImportDynamicsPricesUseCaseTests
{
    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static readonly DateTimeOffset Now = new(2026, 10, 25, 12, 0, 0, TimeSpan.Zero);
    private readonly IProductRepository _products = Substitute.For<IProductRepository>();
    private readonly IErpClient _dynamics = Substitute.For<IErpClient>();
    private readonly IDynamicsSyncRunRepository _runs = Substitute.For<IDynamicsSyncRunRepository>();
    private readonly IPricePushTrigger _trigger = Substitute.For<IPricePushTrigger>();
    private readonly List<ExternalPriceChange> _applied = new();
    private readonly ErpSyncOptions _options = new() { ImportBatchSize = 2, MaxConsecutiveFailures = 2, PushSettleWindow = TimeSpan.FromHours(2) };

    public ImportDynamicsPricesUseCaseTests()
    {
        _products.TryApplyExternalPriceAsync(Arg.Do<ExternalPriceChange>(_applied.Add), Arg.Any<CancellationToken>()).Returns(true);
    }

    private ImportDynamicsPricesUseCase Sut(params Product[] linked)
    {
        _products.GetLinkedProductsAsync(Arg.Any<CancellationToken>()).Returns(linked);
        return new ImportDynamicsPricesUseCase(_products, _dynamics, _runs, new PriceGuardrailService(), _trigger, new FixedTime(Now), _options);
    }

    /// <summary>A linked product whose rules allow almost any price: for the tests about the sync itself, not the guardrails.</summary>
    private static Product Linked(string externalId, decimal price) => new()
    {
        Id = Guid.NewGuid(), ExternalId = externalId, Name = externalId, Category = "c", CurrentPrice = price,
        Cost = 0m, MinMarginThreshold = 0m, MaxPriceChangePercent = 100m, MinPrice = 0.01m, MaxPrice = 1_000_000m, RulesVersion = 3,
    };

    /// <summary>
    /// A linked product with real rules: cost 60, minimum margin 15% (floor 70.59), at most 10% per change, corridor 50..150.
    /// </summary>
    private static Product Ruled(string externalId, decimal price, decimal maxPrice = 150m) => new()
    {
        Id = Guid.NewGuid(), ExternalId = externalId, Name = externalId, Category = "c", CurrentPrice = price,
        Cost = 60m, MinMarginThreshold = 0.15m, MaxPriceChangePercent = 0.10m, MinPrice = 50m, MaxPrice = maxPrice, RulesVersion = 7,
    };

    private void DynamicsAnswers(params (string Id, decimal Price)[] prices) =>
        _dynamics.GetActivePricesAsync(Arg.Any<IEnumerable<string>>()).Returns(ci =>
        {
            var asked = ci.Arg<IEnumerable<string>>().ToHashSet();
            return prices.Where(p => asked.Contains(p.Id)).Select(p => new ErpPriceDto(p.Id, p.Price)).ToList();
        });

    [Fact]
    public async Task UnchangedPrices_WriteNothing_AndTheRunIsRecordedAsSuccessful()
    {
        DynamicsAnswers(("1", 10m), ("2", 20m));

        var run = await Sut(Linked("1", 10m), Linked("2", 20m)).ExecuteAsync();

        Assert.Empty(_applied);
        Assert.True(run.Succeeded);
        Assert.Equal((2, 2, 0, 0, 0), (run.Requested, run.Received, run.Updated, run.Skipped, run.Missing));
        Assert.Equal(Now.UtcDateTime, run.StartedAt);
        await _runs.Received(1).AddAsync(run, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task APriceChangedInDynamics_IsApplied_AgainstThePriceTheImportSaw_WithTheSettleWindowCutoff()
    {
        var product = Linked("1", 10m);
        DynamicsAnswers(("1", 12.5m));

        var run = await Sut(product).ExecuteAsync();

        var change = Assert.Single(_applied);
        Assert.Equal((product.Id, 10m, 12.5m), (change.ProductId, change.ExpectedCurrentPrice, change.NewPrice));
        Assert.Equal(Now.UtcDateTime.AddHours(-2), change.RecentDeliveryCutoff);
        Assert.Equal(1, run.Updated);
    }

    [Fact]
    public async Task AnErpPriceWithinTheRules_IsAppliedAsItWas_FromTheErp_AgainstTheRulesItWasCheckedWith()
    {
        DynamicsAnswers(("1", 105m));

        var run = await Sut(Ruled("1", 100m)).ExecuteAsync();

        var change = Assert.Single(_applied);
        Assert.Equal((105m, AuditSource.Dynamics, (int?)7, (string?)null),
            (change.NewPrice, change.Source, change.ExpectedRulesVersion, change.CorrectionPushExternalId));
        Assert.Equal((1, 0), (run.Updated, run.Adjusted));
        Assert.Null(run.AdjustmentDetails);
        _trigger.DidNotReceive().RequestDelivery();
    }

    [Fact]
    public async Task AnErpPriceAboveTheMaxChange_IsCorrected_RecordedAsTheGuardrails_AndSentBackToTheErp()
    {
        DynamicsAnswers(("sku-1", 130m));

        var run = await Sut(Ruled("sku-1", 100m)).ExecuteAsync();

        var change = Assert.Single(_applied);
        Assert.Equal((100m, 110m), (change.ExpectedCurrentPrice, change.NewPrice));   // +10% at most
        Assert.Equal((AuditSource.GuardrailSystem, "sku-1", (int?)7), (change.Source, change.CorrectionPushExternalId, change.ExpectedRulesVersion));
        Assert.Equal((0, 1), (run.Updated, run.Adjusted));
        Assert.True(run.Succeeded);   // the ERP was read fine: a corrected price is the system working, not a failed sync
        Assert.Contains("sku-1: ERP 130.00 -> 110.00", run.AdjustmentDetails);
        Assert.Contains(PriceGuardrailService.MaxChangeReason, run.AdjustmentDetails);
        _trigger.Received(1).RequestDelivery();
    }

    [Fact]
    public async Task AnErpPriceBelowTheMarginFloor_IsRaisedToWhatTheRulesAllow()
    {
        DynamicsAnswers(("1", 60m));   // at cost: no margin, and a 40% cut

        var run = await Sut(Ruled("1", 100m)).ExecuteAsync();

        Assert.Equal(90m, Assert.Single(_applied).NewPrice);   // the max change (-10%) binds before the margin floor (70.59)
        Assert.Contains(PriceGuardrailService.MinMarginReason, run.AdjustmentDetails);
        Assert.Contains(PriceGuardrailService.MaxChangeReason, run.AdjustmentDetails);
    }

    [Fact]
    public async Task WhenTheCorrectionIsTheCurrentPrice_OnlyThePushBackIsQueued()
    {
        DynamicsAnswers(("1", 160m));   // the product is already at its ceiling

        var run = await Sut(Ruled("1", 150m)).ExecuteAsync();

        var change = Assert.Single(_applied);
        Assert.Equal((150m, 150m, "1"), (change.ExpectedCurrentPrice, change.NewPrice, change.CorrectionPushExternalId));
        Assert.Equal(1, run.Adjusted);
        _trigger.Received(1).RequestDelivery();
    }

    [Fact]
    public async Task ContradictoryRules_LetTheMarginFloorWin_LikeEveryOtherPrice()
    {
        DynamicsAnswers(("1", 62m));   // MaxPrice 65 is below the margin floor 70.59: no price satisfies every rule

        var run = await Sut(Ruled("1", 64m, maxPrice: 65m)).ExecuteAsync();

        Assert.Equal(70.59m, Assert.Single(_applied).NewPrice);
        Assert.Contains(PriceGuardrailService.ConflictReason, run.AdjustmentDetails);
    }

    [Fact]
    public async Task ACorrectionTheRepositoryRefuses_IsSkipped_AndNothingIsSent()
    {
        _products.TryApplyExternalPriceAsync(Arg.Any<ExternalPriceChange>(), Arg.Any<CancellationToken>()).Returns(false);
        DynamicsAnswers(("1", 130m));

        var run = await Sut(Ruled("1", 100m)).ExecuteAsync();

        Assert.Equal((0, 1), (run.Adjusted, run.Skipped));
        Assert.Null(run.AdjustmentDetails);
        _trigger.DidNotReceive().RequestDelivery();
    }

    [Fact]
    public async Task ManyCorrections_AreCountedInFull_ButOnlyAFewAreDescribed()
    {
        var products = Enumerable.Range(1, 12).Select(i => Ruled($"p{i}", 100m)).ToArray();
        _dynamics.GetActivePricesAsync(Arg.Any<IEnumerable<string>>())
            .Returns(ci => ci.Arg<IEnumerable<string>>().Select(id => new ErpPriceDto(id, 200m)).ToList());

        var run = await Sut(products).ExecuteAsync();

        Assert.Equal(12, run.Adjusted);
        Assert.EndsWith("and 2 more", run.AdjustmentDetails);
        _trigger.Received(1).RequestDelivery();   // once for the whole run
    }

    [Fact]
    public async Task AProductWithUnusableRules_IsLeftAlone_AndTheOthersAreStillImported()
    {
        var broken = Ruled("bad", 100m);
        broken.MinMarginThreshold = 1.5m;   // the guardrails refuse to work with it
        var ok = Linked("ok", 10m);
        DynamicsAnswers(("bad", 101m), ("ok", 12m));

        var run = await Sut(broken, ok).ExecuteAsync();

        Assert.Equal(ok.Id, Assert.Single(_applied).ProductId);
        Assert.Equal((1, 1), (run.Updated, run.Skipped));
        Assert.Contains("bad: the product's pricing rules are invalid", run.Error);
    }

    [Fact]
    public async Task AProductTheRepositoryRefusesToTouch_IsCountedAsSkipped()
    {
        _products.TryApplyExternalPriceAsync(Arg.Any<ExternalPriceChange>(), Arg.Any<CancellationToken>()).Returns(false);
        DynamicsAnswers(("1", 12.5m));

        var run = await Sut(Linked("1", 10m)).ExecuteAsync();

        Assert.Equal((0, 1), (run.Updated, run.Skipped));
        Assert.True(run.Succeeded);   // a newer local price winning is the system working as intended, not a failure
    }

    [Fact]
    public async Task ProductsDynamicsDoesNotKnow_OrWithoutAUsablePrice_AreMissing_AndUntouched()
    {
        DynamicsAnswers(("2", 0m), ("3", 30m));

        var run = await Sut(Linked("1", 10m), Linked("2", 20m), Linked("3", 30m)).ExecuteAsync();

        Assert.Empty(_applied);
        Assert.Equal((3, 2, 2), (run.Requested, run.Received, run.Missing));
    }

    [Fact]
    public async Task AnswersForIdsThatWereNotAsked_OrRepeated_AreIgnored()
    {
        _dynamics.GetActivePricesAsync(Arg.Any<IEnumerable<string>>()).Returns(new[]
        {
            new ErpPriceDto("1", 11m), new ErpPriceDto("1", 99m), new ErpPriceDto("stranger", 5m),
        });

        var run = await Sut(Linked("1", 10m)).ExecuteAsync();

        Assert.Equal(11m, Assert.Single(_applied).NewPrice);   // the first answer for "1" counts
        Assert.Equal(1, run.Received);
    }

    [Fact]
    public async Task PricesAreRoundedToTheStoredPrecision_SoNoiseBelowItIsNotAChange()
    {
        DynamicsAnswers(("1", 10.00004m));

        await Sut(Linked("1", 10m)).ExecuteAsync();

        Assert.Empty(_applied);
    }

    [Fact]
    public async Task ProductsAreRequestedInBatches()
    {
        DynamicsAnswers();

        await Sut(Linked("1", 1m), Linked("2", 2m), Linked("3", 3m), Linked("4", 4m), Linked("5", 5m)).ExecuteAsync();

        await _dynamics.Received(3).GetActivePricesAsync(Arg.Any<IEnumerable<string>>());   // 2 + 2 + 1
    }

    [Fact]
    public async Task DynamicsUnreachable_NothingIsThrown_ProductsKeepTheirPrices_AndTheFailureIsRecorded()
    {
        _dynamics.GetActivePricesAsync(Arg.Any<IEnumerable<string>>()).ThrowsAsync(new ErpSyncException("Retail Server timed out.", isTransient: true));

        var run = await Sut(Linked("1", 1m), Linked("2", 2m), Linked("3", 3m), Linked("4", 4m), Linked("5", 5m), Linked("6", 6m)).ExecuteAsync();

        Assert.False(run.Succeeded);
        Assert.Empty(_applied);
        Assert.Equal(0, run.Missing);   // not "missing": they were never answered
        Assert.Contains("3 of 3 batches", run.Error);
        Assert.Contains("Retail Server timed out.", run.Error);
        // two failures in a row: the third batch is not even tried
        await _dynamics.Received(2).GetActivePricesAsync(Arg.Any<IEnumerable<string>>());
        await _runs.Received(1).AddAsync(Arg.Is<DynamicsSyncRun>(r => !r.Succeeded), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task OneFailedBatch_DoesNotStopTheOthers_ButTheRunIsNotASuccess()
    {
        var calls = 0;
        _dynamics.GetActivePricesAsync(Arg.Any<IEnumerable<string>>()).Returns(ci =>
        {
            if (++calls == 1) throw new HttpRequestException("connection reset");
            return ci.Arg<IEnumerable<string>>().Select(id => new ErpPriceDto(id, 50m)).ToList();
        });

        var run = await Sut(Linked("1", 1m), Linked("2", 2m), Linked("3", 3m)).ExecuteAsync();

        Assert.False(run.Succeeded);
        Assert.Equal(1, run.Updated);   // product 3, from the second batch
        Assert.Contains("1 of 2 batches", run.Error);
        Assert.Contains("HttpRequestException", run.Error);
    }

    [Fact]
    public async Task NoLinkedProducts_IsASuccessfulEmptyRun_WithoutCallingDynamics()
    {
        var run = await Sut().ExecuteAsync();

        Assert.True(run.Succeeded);
        Assert.Equal(0, run.Requested);
        await _dynamics.DidNotReceiveWithAnyArgs().GetActivePricesAsync(default!);
    }
}

public class DynamicsSyncStatusQueryTests
{
    private readonly IPricePushRepository _pushes = Substitute.For<IPricePushRepository>();
    private readonly IDynamicsSyncRunRepository _runs = Substitute.For<IDynamicsSyncRunRepository>();

    [Fact]
    public async Task AFailedLatestImport_ReportsTheLastSuccessfulOneAsTheAgeOfTheData()
    {
        var success = new DynamicsSyncRun { Id = 1, Succeeded = true, FinishedAt = new DateTime(2026, 10, 25, 9, 30, 0, DateTimeKind.Utc) };
        var failure = new DynamicsSyncRun { Id = 2, Succeeded = false, FinishedAt = new DateTime(2026, 10, 25, 10, 30, 0, DateTimeKind.Utc), Error = "down" };
        _runs.GetLatestAsync(Arg.Any<CancellationToken>()).Returns(failure);
        _runs.GetLatestSuccessfulAsync(Arg.Any<CancellationToken>()).Returns(success);
        _pushes.GetSummaryAsync(Arg.Any<CancellationToken>()).Returns(new PricePushSummary(2, 1, null, "x"));

        var status = await new DynamicsSyncStatusQuery(_pushes, _runs).GetAsync();

        Assert.True(status.ImportIsFailing);
        Assert.Equal(success.FinishedAt, status.LastSuccessfulImportAt);
        Assert.Equal((2, 1), (status.Pushes.Pending, status.Pushes.Failed));
    }

    [Fact]
    public async Task NeverImported_IsNotAFailure()
    {
        _pushes.GetSummaryAsync(Arg.Any<CancellationToken>()).Returns(PricePushSummary.Empty);

        var status = await new DynamicsSyncStatusQuery(_pushes, _runs).GetAsync();

        Assert.False(status.ImportIsFailing);
        Assert.Null(status.LastSuccessfulImportAt);
    }
}

public class RetryFailedPushesUseCaseTests
{
    private readonly IPricePushRepository _pushes = Substitute.For<IPricePushRepository>();
    private readonly IPricePushTrigger _trigger = Substitute.For<IPricePushTrigger>();

    [Fact]
    public async Task RequeuesFailedPushes_AndAsksForDelivery()
    {
        _pushes.RetryFailedAsync(Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns(3);

        Assert.Equal(3, await new RetryFailedPushesUseCase(_pushes, _trigger, TimeProvider.System).ExecuteAsync());
        _trigger.Received(1).RequestDelivery();
    }

    [Fact]
    public async Task NothingToRetry_TriggersNothing()
    {
        Assert.Equal(0, await new RetryFailedPushesUseCase(_pushes, _trigger, TimeProvider.System).ExecuteAsync());
        _trigger.DidNotReceive().RequestDelivery();
    }
}
