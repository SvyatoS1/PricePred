using NSubstitute;
using PricePred.Application.Common.Interfaces;
using PricePred.Application.Pricing;
using PricePred.Application.Recommendations;
using PricePred.Domain.Entities;
using PricePred.Domain.Enums;

namespace PricePred.Application.UnitTests.Recommendations;

public class OverrideRecommendationUseCaseTests
{
    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static readonly DateTimeOffset Now = new(2026, 3, 10, 9, 0, 0, TimeSpan.Zero);
    private readonly IProductRepository _products = Substitute.For<IProductRepository>();
    private readonly IPriceRecommendationRepository _recommendations = Substitute.For<IPriceRecommendationRepository>();
    private readonly IPricePushTrigger _pushTrigger = Substitute.For<IPricePushTrigger>();
    private readonly Guid _userId = Guid.NewGuid();

    // corridor for current price 100 / cost 60 / +-10%: [90, 110]
    private readonly Product _product = new()
    {
        Id = Guid.NewGuid(), Cost = 60m, CurrentPrice = 100m, MinPrice = 80m, MaxPrice = 130m,
        MinMarginThreshold = 0.15m, MaxPriceChangePercent = 0.10m,
    };

    private readonly PriceRecommendation _pending = new() { Id = Guid.NewGuid(), RecommendedPrice = 108m, ModelVersion = "rf-v2-test" };

    private OverrideRecommendationUseCase Sut(
        PriceRecommendation? pending = null, DecisionResult decision = DecisionResult.Applied, bool hasPending = true)
    {
        _pending.ProductId = _product.Id;
        _products.GetByIdAsync(_product.Id, Arg.Any<CancellationToken>()).Returns(_product);
        _recommendations.GetPendingForProductAsync(_product.Id).Returns(hasPending ? pending ?? _pending : null);
        _recommendations.TryDecideAsync(Arg.Any<DecisionRecord>(), Arg.Any<CancellationToken>()).Returns(decision);
        return new OverrideRecommendationUseCase(_products, _recommendations, new PriceGuardrailService(), new FixedTime(Now), _pushTrigger);
    }

    [Fact]
    public async Task Override_PriceInsideTheAllowedRange_IsAppliedAsManuallyAdjustedFromTheManager()
    {
        var result = await Sut().ExecuteAsync(new(_product.Id, 95.5m, null, _userId));

        Assert.Equal(OverrideOutcome.Applied, result.Outcome);
        Assert.Equal(95.5m, result.NewPrice);
        await _recommendations.Received(1).TryDecideAsync(
            Arg.Is<DecisionRecord>(d => d.RecommendationId == _pending.Id && d.NewPrice == 95.5m && d.Outcome == RecommendationStatus.ManuallyAdjusted
                && d.Source == AuditSource.Manager && d.UserId == _userId && d.ModelVersion == "rf-v2-test" && d.DecidedAt == Now.UtcDateTime),
            Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(89.99)]   // below the -10% band
    [InlineData(110.01)]  // above the +10% band
    [InlineData(40)]      // far below the margin floor
    public async Task Override_PriceBreakingTheRules_IsRejectedWithTheAllowedRangeAndNothingIsPersisted(double price)
    {
        var result = await Sut().ExecuteAsync(new(_product.Id, (decimal)price, null, _userId));

        Assert.Equal(OverrideOutcome.InvalidPrice, result.Outcome);
        Assert.Equal(90m, result.LowerBound);
        Assert.Equal(110m, result.UpperBound);
        Assert.False(string.IsNullOrWhiteSpace(result.Reason));
        await _recommendations.DidNotReceiveWithAnyArgs().TryDecideAsync(default!, default);
    }

    [Theory]
    [InlineData(90)]
    [InlineData(110)]
    public async Task Override_PriceExactlyOnABound_IsAllowed(double price)
    {
        var result = await Sut().ExecuteAsync(new(_product.Id, (decimal)price, null, _userId));

        Assert.Equal(OverrideOutcome.Applied, result.Outcome);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task Override_NonPositivePrice_IsInvalid(double price)
    {
        var result = await Sut().ExecuteAsync(new(_product.Id, (decimal)price, null, _userId));

        Assert.Equal(OverrideOutcome.InvalidPrice, result.Outcome);
        Assert.Equal(OverrideRecommendationUseCase.NotPositiveReason, result.Reason);
    }

    [Fact]
    public async Task Override_StaleRecommendationId_IsAConflict()
    {
        var result = await Sut().ExecuteAsync(new(_product.Id, 95m, Guid.NewGuid(), _userId));

        Assert.Equal(OverrideOutcome.Conflict, result.Outcome);
        await _recommendations.DidNotReceiveWithAnyArgs().TryDecideAsync(default!, default);
    }

    [Fact]
    public async Task Override_MatchingRecommendationId_Succeeds()
    {
        var result = await Sut().ExecuteAsync(new(_product.Id, 95m, _pending.Id, _userId));

        Assert.Equal(OverrideOutcome.Applied, result.Outcome);
    }

    [Fact]
    public async Task Override_NothingPending_IsNotFound()
    {
        var result = await Sut(hasPending: false).ExecuteAsync(new(_product.Id, 95m, null, _userId));

        Assert.Equal(OverrideOutcome.NotFound, result.Outcome);
    }

    [Fact]
    public async Task Override_SupersededBetweenReadAndWrite_IsAConflict()
    {
        var result = await Sut(decision: DecisionResult.NotAwaitingReview).ExecuteAsync(new(_product.Id, 95m, null, _userId));

        Assert.Equal(OverrideOutcome.Conflict, result.Outcome);
        Assert.Equal(ConfirmRecommendationUseCase.SupersededReason, result.Reason);
    }

    [Fact]
    public async Task Override_ProductPriceChangedWhileSaving_IsAConflictThatSaysSo_AndNothingIsSent()
    {
        _product.ExternalId = "68719489871";

        var result = await Sut(decision: DecisionResult.PriceChanged).ExecuteAsync(new(_product.Id, 95m, null, _userId));

        Assert.Equal(OverrideOutcome.Conflict, result.Outcome);
        Assert.Equal(ConfirmRecommendationUseCase.ConcurrentPriceChangeReason, result.Reason);
        _pushTrigger.DidNotReceive().RequestDelivery();
    }

    [Fact]
    public async Task Override_LinkedProduct_QueuesTheManagersPriceForDynamics_ValidatedAgainstTheCurrentPrice()
    {
        _product.ExternalId = "68719489871";

        var result = await Sut().ExecuteAsync(new(_product.Id, 95.5m, null, _userId));

        Assert.True(result.DynamicsPushQueued);
        await _recommendations.Received(1).TryDecideAsync(
            Arg.Is<DecisionRecord>(d => d.PushToExternalId == "68719489871" && d.ExpectedCurrentPrice == 100m && d.NewPrice == 95.5m),
            Arg.Any<CancellationToken>());
        _pushTrigger.Received(1).RequestDelivery();
    }

    [Fact]
    public async Task Override_ToTheSamePrice_OrForAnUnlinkedProduct_SendsNothing()
    {
        _product.ExternalId = "68719489871";
        Assert.False((await Sut().ExecuteAsync(new(_product.Id, 100m, null, _userId))).DynamicsPushQueued);

        _product.ExternalId = null;
        Assert.False((await Sut().ExecuteAsync(new(_product.Id, 95m, null, _userId))).DynamicsPushQueued);

        _pushTrigger.DidNotReceive().RequestDelivery();
    }

    [Fact]
    public async Task Override_DeactivatedProduct_IsNotActionable()
    {
        _product.IsActive = false;

        var result = await Sut().ExecuteAsync(new(_product.Id, 95m, null, _userId));

        Assert.Equal(OverrideOutcome.NotFound, result.Outcome);
        await _recommendations.DidNotReceiveWithAnyArgs().TryDecideAsync(default!, default);
    }

    [Fact]
    public async Task Override_UnknownProduct_IsNotFound()
    {
        var sut = Sut();
        _products.GetByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns((Product?)null);

        Assert.Equal(OverrideOutcome.NotFound, (await sut.ExecuteAsync(new(Guid.NewGuid(), 95m, null, _userId))).Outcome);
    }

    [Fact]
    public async Task Override_PricesWithMoreThanTwoDecimals_AreRoundedToTheCentBeforeBeingApplied()
    {
        var result = await Sut().ExecuteAsync(new(_product.Id, 95.555m, null, _userId));

        Assert.Equal(95.56m, result.NewPrice);
    }

    [Fact]
    public async Task Override_NullCommand_Throws()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(() => Sut().ExecuteAsync(null!));
    }
}
