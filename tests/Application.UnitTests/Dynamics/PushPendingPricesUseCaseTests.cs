using NSubstitute;
using NSubstitute.ExceptionExtensions;
using PricePred.Application.Common.Exceptions;
using PricePred.Application.Common.Interfaces;
using PricePred.Application.Dynamics;
using PricePred.Domain.Entities;
using PricePred.Domain.Enums;

namespace PricePred.Application.UnitTests.Dynamics;

public class PushPendingPricesUseCaseTests
{
    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static readonly DateTimeOffset Now = new(2026, 10, 25, 12, 0, 0, TimeSpan.Zero);
    private readonly IPricePushRepository _pushes = Substitute.For<IPricePushRepository>();
    private readonly IDynamicsClient _dynamics = Substitute.For<IDynamicsClient>();
    private readonly List<PushAttemptResult> _recorded = new();
    private readonly DynamicsSyncOptions _options = new() { MaxConsecutiveFailures = 3, MaxRetryDelay = TimeSpan.FromHours(1) };

    public PushPendingPricesUseCaseTests()
    {
        _pushes.RecordAttemptAsync(Arg.Do<PushAttemptResult>(_recorded.Add), Arg.Any<CancellationToken>()).Returns(true);
    }

    /// <summary>Every listed push can be claimed (no other run is around) unless a test says otherwise.</summary>
    private PushPendingPricesUseCase Sut(params PricePush[] due) => Sut(new FixedTime(Now), due);

    private PushPendingPricesUseCase Sut(TimeProvider time, params PricePush[] due)
    {
        _pushes.GetDueAsync(Arg.Any<DateTime>(), _options.PushBatchSize, Arg.Any<CancellationToken>()).Returns(due);
        _pushes.TryClaimAsync(Arg.Any<Guid>(), Arg.Any<DateTime>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(ci => due.FirstOrDefault(p => p.Id == ci.ArgAt<Guid>(0)));
        return new PushPendingPricesUseCase(_pushes, _dynamics, time, _options);
    }

    private sealed class SteppingTime(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now = start;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static PricePush Push(string externalId = "68719489871", decimal price = 105m, int attempts = 0) => new()
    {
        Id = Guid.NewGuid(), ProductId = Guid.NewGuid(), ExternalProductId = externalId, Price = price,
        Status = PricePushStatus.Pending, Attempts = attempts, CreatedAt = Now.UtcDateTime, NextAttemptAt = Now.UtcDateTime,
    };

    [Fact]
    public async Task DeliversEachDuePush_AndRecordsSuccess()
    {
        var a = Push("1", 10m);
        var b = Push("2", 20m);

        var result = await Sut(a, b).ExecuteAsync();

        await _dynamics.Received(1).PushRecommendedPriceAsync("1", 10m);
        await _dynamics.Received(1).PushRecommendedPriceAsync("2", 20m);
        Assert.Equal((2, 2, 0, 0), (result.Attempted, result.Delivered, result.Retrying, result.Failed));
        Assert.All(_recorded, r => Assert.Equal((PricePushStatus.Succeeded, Now.UtcDateTime, (string?)null), (r.NewStatus, r.AttemptedAt, r.Error)));
    }

    [Fact]
    public async Task NothingDue_CallsNothing()
    {
        var result = await Sut().ExecuteAsync();

        Assert.Equal(0, result.Attempted);
        await _dynamics.DidNotReceiveWithAnyArgs().PushRecommendedPriceAsync(default!, default);
    }

    [Fact]
    public async Task ATemporaryFailure_StaysPending_WithTheErrorAndABackoff()
    {
        var push = Push(attempts: 2);   // this is the third failed attempt: 4 minutes
        _dynamics.PushRecommendedPriceAsync(push.ExternalProductId, push.Price).ThrowsAsync(new DynamicsSyncException("Retail Server returned 503", isTransient: true));

        var result = await Sut(push).ExecuteAsync();

        var recorded = Assert.Single(_recorded);
        Assert.Equal(PricePushStatus.Pending, recorded.NewStatus);
        Assert.Equal(Now.UtcDateTime.AddMinutes(4), recorded.NextAttemptAt);
        Assert.Equal("Retail Server returned 503", recorded.Error);
        Assert.Equal(1, result.Retrying);
        Assert.True(Assert.Single(result.Failures).WillRetry);
    }

    [Fact]
    public async Task NetworkErrorsAndTimeouts_CountAsTemporary()
    {
        var push = Push();
        _dynamics.PushRecommendedPriceAsync(push.ExternalProductId, push.Price).ThrowsAsync(new TaskCanceledException("HttpClient timeout"));

        await Sut(push).ExecuteAsync();

        Assert.Equal(PricePushStatus.Pending, Assert.Single(_recorded).NewStatus);
        Assert.StartsWith("TaskCanceledException", _recorded[0].Error);
    }

    [Fact]
    public async Task APermanentFailure_IsParkedAsFailed_WithoutAnotherAttempt()
    {
        var push = Push();
        _dynamics.PushRecommendedPriceAsync(push.ExternalProductId, push.Price).ThrowsAsync(new DynamicsSyncException("Unknown product", isTransient: false));

        var result = await Sut(push).ExecuteAsync();

        var recorded = Assert.Single(_recorded);
        Assert.Equal((PricePushStatus.Failed, (DateTime?)null, "Unknown product"), (recorded.NewStatus, recorded.NextAttemptAt, recorded.Error));
        Assert.Equal(1, result.Failed);
        Assert.False(result.Failures[0].WillRetry);
    }

    [Fact]
    public async Task InvalidInput_IsPermanent()
    {
        var push = Push();
        _dynamics.PushRecommendedPriceAsync(push.ExternalProductId, push.Price).ThrowsAsync(new ArgumentOutOfRangeException("newPrice"));

        await Sut(push).ExecuteAsync();

        Assert.Equal(PricePushStatus.Failed, Assert.Single(_recorded).NewStatus);
    }

    [Fact]
    public async Task AfterSeveralTemporaryFailuresInARow_TheRunStops_AndLeavesTheRestUntouchedForTheNextRun()
    {
        var pushes = Enumerable.Range(0, 6).Select(i => Push(i.ToString())).ToArray();
        _dynamics.PushRecommendedPriceAsync(default!, default).ThrowsAsyncForAnyArgs(new DynamicsSyncException("down", isTransient: true));

        var result = await Sut(pushes).ExecuteAsync();

        Assert.True(result.StoppedEarly);
        Assert.Equal(3, result.Attempted);
        Assert.Equal(3, _recorded.Count);   // the other three keep their attempt count and due time
        await _dynamics.ReceivedWithAnyArgs(3).PushRecommendedPriceAsync(default!, default);
    }

    [Fact]
    public async Task ASuccessInBetween_ResetsTheFailureStreak()
    {
        var pushes = Enumerable.Range(0, 5).Select(i => Push(i.ToString())).ToArray();
        _dynamics.PushRecommendedPriceAsync(Arg.Is<string>(id => id != "2"), Arg.Any<decimal>())
            .ThrowsAsync(new DynamicsSyncException("flaky", isTransient: true));

        var result = await Sut(pushes).ExecuteAsync();

        Assert.False(result.StoppedEarly);   // 0,1 fail, 2 succeeds, 3,4 fail: never three in a row
        Assert.Equal((5, 1, 4), (result.Attempted, result.Delivered, result.Retrying));
    }

    [Fact]
    public async Task PermanentFailures_DoNotTripTheBreaker()
    {
        var pushes = Enumerable.Range(0, 5).Select(i => Push(i.ToString())).ToArray();
        _dynamics.PushRecommendedPriceAsync(default!, default).ThrowsAsyncForAnyArgs(new DynamicsSyncException("rejected", isTransient: false));

        var result = await Sut(pushes).ExecuteAsync();

        Assert.False(result.StoppedEarly);   // Dynamics is up and answering; each product has its own problem
        Assert.Equal(5, result.Failed);
    }

    [Fact]
    public async Task APushSupersededWhileItWasBeingSent_IsCountedAsSuch_NotAsDelivered()
    {
        var push = Push();
        _pushes.RecordAttemptAsync(Arg.Any<PushAttemptResult>(), Arg.Any<CancellationToken>()).Returns(false);

        var result = await Sut(push).ExecuteAsync();

        Assert.Equal((1, 0, 1), (result.Attempted, result.Delivered, result.Superseded));
    }

    [Fact]
    public async Task EachPushIsClaimedForTheClaimDuration_RightBeforeItIsSent()
    {
        var push = Push();

        await Sut(push).ExecuteAsync();

        Received.InOrder(() =>
        {
            _pushes.TryClaimAsync(push.Id, Now.UtcDateTime, Now.UtcDateTime + _options.PushClaimDuration, Arg.Any<CancellationToken>());
            _dynamics.PushRecommendedPriceAsync(push.ExternalProductId, push.Price);
        });
    }

    [Fact]
    public async Task APushThatCannotBeClaimed_IsNotSent()
    {
        // superseded since it was listed, or another run is sending it right now
        var push = Push();
        var sut = Sut(push);
        _pushes.TryClaimAsync(push.Id, Arg.Any<DateTime>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns((PricePush?)null);

        var result = await sut.ExecuteAsync();

        await _dynamics.DidNotReceiveWithAnyArgs().PushRecommendedPriceAsync(default!, default);
        Assert.Equal((0, 1), (result.Attempted, result.Superseded));
        Assert.Empty(_recorded);
    }

    [Fact]
    public async Task WhatIsSent_IsThePushAsClaimed_NotAsListed()
    {
        var listed = Push(price: 105m);
        var sut = Sut(listed);
        var claimed = Push(price: 105m);
        claimed.Id = listed.Id;
        claimed.Attempts = 4;   // e.g. another run attempted it in the meantime
        _pushes.TryClaimAsync(listed.Id, Arg.Any<DateTime>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns(claimed);
        _dynamics.PushRecommendedPriceAsync(default!, default).ThrowsAsyncForAnyArgs(new DynamicsSyncException("503", isTransient: true));

        await sut.ExecuteAsync();

        Assert.Equal(Now.UtcDateTime.AddMinutes(16), Assert.Single(_recorded).NextAttemptAt);   // backoff from the claimed count (5th failure)
    }

    [Fact]
    public async Task TheOutcomeIsRecordedEvenWhileTheHostIsShuttingDown()
    {
        using var cts = new CancellationTokenSource();
        var push = Push();
        var sut = Sut(push);
        _dynamics.PushRecommendedPriceAsync(push.ExternalProductId, push.Price).Returns(_ =>
        {
            cts.Cancel();   // shutdown begins right after Dynamics accepted the price
            return Task.CompletedTask;
        });

        await sut.ExecuteAsync(cts.Token);

        await _pushes.Received(1).RecordAttemptAsync(Arg.Is<PushAttemptResult>(r => r.NewStatus == PricePushStatus.Succeeded), CancellationToken.None);
    }

    [Fact]
    public async Task ARunStopsStartingNewSendsOnceItHasRunLongEnough()
    {
        var time = new SteppingTime(Now);
        var pushes = Enumerable.Range(0, 5).Select(i => Push(i.ToString())).ToArray();
        var sut = Sut(time, pushes);
        _dynamics.PushRecommendedPriceAsync(default!, default).ReturnsForAnyArgs(_ =>
        {
            time.Now = time.Now.AddMinutes(2);   // a slow but successful Dynamics
            return Task.CompletedTask;
        });

        var result = await sut.ExecuteAsync();

        Assert.True(result.StoppedEarly);
        Assert.Equal(3, result.Delivered);   // 0, 2 and 4 minutes in: the fourth would start at 6 > 5 minutes
    }

    [Fact]
    public async Task CancellationByTheCaller_IsNotRecordedAsAFailure()
    {
        using var cts = new CancellationTokenSource();
        var push = Push();
        _dynamics.PushRecommendedPriceAsync(push.ExternalProductId, push.Price).Returns(_ =>
        {
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        });
        var sut = Sut(push);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sut.ExecuteAsync(cts.Token));

        Assert.Empty(_recorded);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 4)]
    [InlineData(6, 32)]
    [InlineData(7, 60)]    // capped at MaxRetryDelay
    [InlineData(500, 60)]
    public void RetryDelay_DoublesPerFailedAttempt_UpToTheCap(int failedAttempts, int expectedMinutes)
    {
        var sut = new PushPendingPricesUseCase(_pushes, _dynamics, new FixedTime(Now), _options);

        Assert.Equal(TimeSpan.FromMinutes(expectedMinutes), sut.RetryDelay(failedAttempts));
    }

    [Fact]
    public void Errors_AreTruncatedToFitTheColumn()
    {
        var text = PushPendingPricesUseCase.Describe(new DynamicsSyncException(new string('x', 5000), isTransient: true));

        Assert.Equal(PushPendingPricesUseCase.MaxErrorLength, text.Length);
    }
}
