using NSubstitute;
using PricePred.Application.Common.Interfaces;
using PricePred.Application.Pricing;
using PricePred.Application.Recommendations;
using PricePred.Domain.Entities;
using PricePred.Domain.Enums;

namespace PricePred.Application.UnitTests.Recommendations;

public class ConfirmRecommendationUseCaseTests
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

    private readonly Product _product = new()
    {
        Id = Guid.NewGuid(), Cost = 60m, CurrentPrice = 100m, MinPrice = 80m, MaxPrice = 130m,
        MinMarginThreshold = 0.15m, MaxPriceChangePercent = 0.10m,
    };

    private ConfirmRecommendationUseCase Sut(PriceRecommendation? pending, DecisionResult decision = DecisionResult.Applied)
    {
        _products.GetByIdAsync(_product.Id, Arg.Any<CancellationToken>()).Returns(_product);
        _recommendations.GetPendingForProductAsync(_product.Id).Returns(pending);
        _recommendations.TryDecideAsync(Arg.Any<DecisionRecord>(), Arg.Any<CancellationToken>()).Returns(decision);
        return new ConfirmRecommendationUseCase(_products, _recommendations, new PriceGuardrailService(), new FixedTime(Now), _pushTrigger);
    }

    private PriceRecommendation Pending(decimal price = 105m, RecommendationStatus status = RecommendationStatus.PendingReview, decimal? basePrice = null) => new()
    {
        Id = Guid.NewGuid(), ProductId = _product.Id, RecommendedPrice = price, Status = status, ModelVersion = "rf-v2-test", BasePrice = basePrice,
    };

    [Fact]
    public async Task Confirm_WithOnlyProductId_ConfirmsTheCurrentPendingRecommendation()
    {
        var pending = Pending();

        var result = await Sut(pending).ExecuteAsync(new(_product.Id, null, _userId));

        Assert.Equal(ConfirmOutcome.Confirmed, result.Outcome);
        Assert.Equal(pending.Id, result.RecommendationId);
        Assert.Equal(105m, result.NewPrice);
        await _recommendations.Received(1).TryDecideAsync(
            Arg.Is<DecisionRecord>(c => c.RecommendationId == pending.Id && c.ProductId == _product.Id && c.UserId == _userId
                && c.NewPrice == 105m && c.Source == AuditSource.Model && c.ModelVersion == "rf-v2-test" && c.DecidedAt == Now.UtcDateTime),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Confirm_WithMatchingRecommendationId_Succeeds()
    {
        var pending = Pending();

        var result = await Sut(pending).ExecuteAsync(new(_product.Id, pending.Id, _userId));

        Assert.Equal(ConfirmOutcome.Confirmed, result.Outcome);
    }

    [Fact]
    public async Task Confirm_WithStaleRecommendationId_IsAConflictAndConfirmsNothing()
    {
        var sut = Sut(Pending());

        var result = await sut.ExecuteAsync(new(_product.Id, Guid.NewGuid(), _userId));

        Assert.Equal(ConfirmOutcome.Conflict, result.Outcome);
        Assert.Equal(ConfirmRecommendationUseCase.SupersededReason, result.Reason);
        await _recommendations.DidNotReceiveWithAnyArgs().TryDecideAsync(default!, default);
    }

    [Fact]
    public async Task Confirm_NoPendingRecommendation_IsNotFound()
    {
        var result = await Sut(pending: null).ExecuteAsync(new(_product.Id, null, _userId));

        Assert.Equal(ConfirmOutcome.NotFound, result.Outcome);
        await _recommendations.DidNotReceiveWithAnyArgs().TryDecideAsync(default!, default);
    }

    [Fact]
    public async Task Confirm_NoPendingRecommendation_StaysNotFoundEvenIfAnIdIsSupplied()
    {
        var result = await Sut(pending: null).ExecuteAsync(new(_product.Id, Guid.NewGuid(), _userId));

        Assert.Equal(ConfirmOutcome.NotFound, result.Outcome);
    }

    [Fact]
    public async Task Confirm_UnknownProduct_IsNotFound()
    {
        var sut = Sut(Pending());
        _products.GetByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns((Product?)null);

        var result = await sut.ExecuteAsync(new(Guid.NewGuid(), null, _userId));

        Assert.Equal(ConfirmOutcome.NotFound, result.Outcome);
    }

    [Fact]
    public async Task Confirm_RecommendationSupersededBetweenReadAndWrite_IsAConflict()
    {
        _product.ExternalId = "68719489871";

        var result = await Sut(Pending(), DecisionResult.NotAwaitingReview).ExecuteAsync(new(_product.Id, null, _userId));

        Assert.Equal(ConfirmOutcome.Conflict, result.Outcome);
        Assert.Equal(ConfirmRecommendationUseCase.SupersededReason, result.Reason);
        _pushTrigger.DidNotReceive().RequestDelivery();
    }

    [Fact]
    public async Task Confirm_ProductPriceChangedWhileSaving_IsAConflictThatSaysSo_AndNothingIsSent()
    {
        _product.ExternalId = "68719489871";

        var result = await Sut(Pending(), DecisionResult.PriceChanged).ExecuteAsync(new(_product.Id, null, _userId));

        Assert.Equal(ConfirmOutcome.Conflict, result.Outcome);
        Assert.Equal(ConfirmRecommendationUseCase.ConcurrentPriceChangeReason, result.Reason);
        Assert.False(result.DynamicsPushQueued);
        _pushTrigger.DidNotReceive().RequestDelivery();
    }

    [Fact]
    public async Task Confirm_TellsTheRepositoryWhichPriceTheGuardrailsWereCheckedAgainst()
    {
        await Sut(Pending()).ExecuteAsync(new(_product.Id, null, _userId));

        await _recommendations.Received(1).TryDecideAsync(
            Arg.Is<DecisionRecord>(d => d.ExpectedCurrentPrice == 100m), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Confirm_LinkedProductWhosePriceChanges_QueuesThePriceForDynamics_AndAsksForDeliveryNow()
    {
        _product.ExternalId = "68719489871";

        var result = await Sut(Pending(price: 105m)).ExecuteAsync(new(_product.Id, null, _userId));

        Assert.True(result.DynamicsPushQueued);
        await _recommendations.Received(1).TryDecideAsync(
            Arg.Is<DecisionRecord>(d => d.PushToExternalId == "68719489871" && d.NewPrice == 105m), Arg.Any<CancellationToken>());
        _pushTrigger.Received(1).RequestDelivery();
    }

    [Fact]
    public async Task Confirm_ProductNotLinkedToDynamics_QueuesNothing()
    {
        _product.ExternalId = null;

        var result = await Sut(Pending(price: 105m)).ExecuteAsync(new(_product.Id, null, _userId));

        Assert.Equal(ConfirmOutcome.Confirmed, result.Outcome);
        Assert.False(result.DynamicsPushQueued);
        await _recommendations.Received(1).TryDecideAsync(Arg.Is<DecisionRecord>(d => d.PushToExternalId == null), Arg.Any<CancellationToken>());
        _pushTrigger.DidNotReceive().RequestDelivery();
    }

    [Fact]
    public async Task Confirm_KeepingTheCurrentPrice_LeavesDynamicsAlone()
    {
        _product.ExternalId = "68719489871";

        var result = await Sut(Pending(price: 100m)).ExecuteAsync(new(_product.Id, null, _userId));

        Assert.False(result.DynamicsPushQueued);
        await _recommendations.Received(1).TryDecideAsync(Arg.Is<DecisionRecord>(d => d.PushToExternalId == null), Arg.Any<CancellationToken>());
        _pushTrigger.DidNotReceive().RequestDelivery();
    }

    [Fact]
    public async Task Confirm_ProductChangedSoThePriceViolatesTheGuardrailsNow_IsAConflict()
    {
        // 130 is +30% from the current price of 100 (cap 10%): must never be persisted as a price
        var result = await Sut(Pending(price: 130m)).ExecuteAsync(new(_product.Id, null, _userId));

        Assert.Equal(ConfirmOutcome.Conflict, result.Outcome);
        Assert.Equal(ConfirmRecommendationUseCase.GuardrailsReason, result.Reason);
        await _recommendations.DidNotReceiveWithAnyArgs().TryDecideAsync(default!, default);
    }

    [Fact]
    public async Task Confirm_ThePriceMovedSinceTheCalculation_ButTheRecommendationStillFitsTheNewRules_IsAccepted()
    {
        // calculated from 98; the product is at 100 now. 105 is within +10% of the CURRENT price: validated against the fresh price, not the base
        var pending = Pending(price: 105m, basePrice: 98m);

        var result = await Sut(pending).ExecuteAsync(new(_product.Id, null, _userId));

        Assert.Equal(ConfirmOutcome.Confirmed, result.Outcome);
        await _recommendations.Received(1).TryDecideAsync(Arg.Is<DecisionRecord>(d => d.NewPrice == 105m), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Confirm_ThePriceMovedAndTheRecommendationNoLongerFits_ExplainsThatThePriceChanged()
    {
        // calculated from 120 (so 130 was +8%); the product is at 100 now: 130 is +30%
        var pending = Pending(price: 130m, basePrice: 120m);

        var result = await Sut(pending).ExecuteAsync(new(_product.Id, null, _userId));

        Assert.Equal(ConfirmOutcome.Conflict, result.Outcome);
        Assert.Equal(ConfirmRecommendationUseCase.PriceChangedReason, result.Reason);
        await _recommendations.DidNotReceiveWithAnyArgs().TryDecideAsync(default!, default);
    }

    [Fact]
    public async Task Confirm_RulesFailWithoutThePriceHavingMoved_KeepsTheGenericGuardrailMessage()
    {
        var pending = Pending(price: 130m, basePrice: 100m);   // same base as today: the recommendation itself was never valid

        var result = await Sut(pending).ExecuteAsync(new(_product.Id, null, _userId));

        Assert.Equal(ConfirmRecommendationUseCase.GuardrailsReason, result.Reason);
    }

    [Fact]
    public async Task Confirm_OldRecommendationsWithoutABasePrice_BehaveAsBefore()
    {
        var pending = Pending(price: 130m, basePrice: null);

        Assert.Equal(ConfirmRecommendationUseCase.GuardrailsReason, (await Sut(pending).ExecuteAsync(new(_product.Id, null, _userId))).Reason);
    }

    [Fact]
    public async Task Confirm_RulesThatContradictEachOther_SaysSoInsteadOfBlamingChangedData()
    {
        // margin floor 95 / 0.85 = 111.77 cannot fit inside the +10% cap from 100
        _product.Cost = 95m;
        var pending = Pending(price: 111.77m, status: RecommendationStatus.SystemAdjusted);

        var result = await Sut(pending).ExecuteAsync(new(_product.Id, null, _userId));

        Assert.Equal(ConfirmOutcome.Conflict, result.Outcome);
        Assert.Equal(ConfirmRecommendationUseCase.RulesConflictReason, result.Reason);
        await _recommendations.DidNotReceiveWithAnyArgs().TryDecideAsync(default!, default);
    }

    [Fact]
    public async Task Confirm_PersistsThePriceRoundedToTheCent_WhatIsAuditedIsWhatIsApplied()
    {
        var pending = Pending(price: 105.456m);

        var result = await Sut(pending).ExecuteAsync(new(_product.Id, null, _userId));

        Assert.Equal(105.46m, result.NewPrice);
        await _recommendations.Received(1).TryDecideAsync(Arg.Is<DecisionRecord>(d => d.NewPrice == 105.46m), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Confirm_DeactivatedProduct_IsNotActionable()
    {
        _product.IsActive = false;

        var result = await Sut(Pending()).ExecuteAsync(new(_product.Id, null, _userId));

        Assert.Equal(ConfirmOutcome.NotFound, result.Outcome);
        await _recommendations.DidNotReceiveWithAnyArgs().TryDecideAsync(default!, default);
    }

    [Fact]
    public async Task Confirm_GuardrailAdjustedRecommendation_RecordsGuardrailSystemAsTheSource()
    {
        var pending = Pending(price: 105m, status: RecommendationStatus.SystemAdjusted);

        await Sut(pending).ExecuteAsync(new(_product.Id, null, _userId));

        await _recommendations.Received(1).TryDecideAsync(
            Arg.Is<DecisionRecord>(c => c.Source == AuditSource.GuardrailSystem), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Confirm_NullCommand_Throws()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(() => Sut(null).ExecuteAsync(null!));
    }
}
