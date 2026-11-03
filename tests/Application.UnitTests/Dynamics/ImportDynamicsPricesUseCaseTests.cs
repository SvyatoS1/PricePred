using NSubstitute;
using NSubstitute.ExceptionExtensions;
using PricePred.Application.Common.Exceptions;
using PricePred.Application.Common.Interfaces;
using PricePred.Application.Common.Models;
using PricePred.Application.Dynamics;
using PricePred.Domain.Entities;

namespace PricePred.Application.UnitTests.Dynamics;

public class ImportDynamicsPricesUseCaseTests
{
    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static readonly DateTimeOffset Now = new(2026, 10, 25, 12, 0, 0, TimeSpan.Zero);
    private readonly IProductRepository _products = Substitute.For<IProductRepository>();
    private readonly IDynamicsClient _dynamics = Substitute.For<IDynamicsClient>();
    private readonly IDynamicsSyncRunRepository _runs = Substitute.For<IDynamicsSyncRunRepository>();
    private readonly List<ExternalPriceChange> _applied = new();
    private readonly DynamicsSyncOptions _options = new() { ImportBatchSize = 2, MaxConsecutiveFailures = 2, PushSettleWindow = TimeSpan.FromHours(2) };

    public ImportDynamicsPricesUseCaseTests()
    {
        _products.TryApplyExternalPriceAsync(Arg.Do<ExternalPriceChange>(_applied.Add), Arg.Any<CancellationToken>()).Returns(true);
    }

    private ImportDynamicsPricesUseCase Sut(params LinkedProductPrice[] linked)
    {
        _products.GetLinkedPricesAsync(Arg.Any<CancellationToken>()).Returns(linked);
        return new ImportDynamicsPricesUseCase(_products, _dynamics, _runs, new FixedTime(Now), _options);
    }

    private static LinkedProductPrice Linked(string externalId, decimal price) => new(Guid.NewGuid(), externalId, price);

    private void DynamicsAnswers(params (string Id, decimal Price)[] prices) =>
        _dynamics.GetActivePricesAsync(Arg.Any<IEnumerable<string>>()).Returns(ci =>
        {
            var asked = ci.Arg<IEnumerable<string>>().ToHashSet();
            return prices.Where(p => asked.Contains(p.Id)).Select(p => new DynamicsPriceDto(p.Id, p.Price)).ToList();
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
        Assert.Equal((product.ProductId, 10m, 12.5m), (change.ProductId, change.ExpectedCurrentPrice, change.NewPrice));
        Assert.Equal(Now.UtcDateTime.AddHours(-2), change.RecentDeliveryCutoff);
        Assert.Equal(1, run.Updated);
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
            new DynamicsPriceDto("1", 11m), new DynamicsPriceDto("1", 99m), new DynamicsPriceDto("stranger", 5m),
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
        _dynamics.GetActivePricesAsync(Arg.Any<IEnumerable<string>>()).ThrowsAsync(new DynamicsSyncException("Retail Server timed out.", isTransient: true));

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
            return ci.Arg<IEnumerable<string>>().Select(id => new DynamicsPriceDto(id, 50m)).ToList();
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
