using NSubstitute;
using PricePred.Application.Administration;
using PricePred.Application.Common.Interfaces;
using PricePred.Application.Recommendations;
using PricePred.Application.Pricing;
using PricePred.Domain.Entities;
using PricePred.Domain.Enums;
using PricePred.Domain.ValueObjects;

namespace PricePred.Application.UnitTests.Administration;

public class ProductRulesTests
{
    private static readonly ProductRules Valid = new(60m, 80m, 130m, 0.15m, 0.10m, true);

    [Fact]
    public void ValidRules_HaveNoViolations()
    {
        Assert.Empty(Valid.Validate());
    }

    [Theory]
    [InlineData(-1, 80, 130, 0.15, 0.10, RuleViolation.CostNegative)]
    [InlineData(60, 0, 130, 0.15, 0.10, RuleViolation.MinPriceNotPositive)]
    [InlineData(60, 140, 130, 0.15, 0.10, RuleViolation.MaxPriceBelowMinPrice)]
    [InlineData(60, 80, 130, 1.00, 0.10, RuleViolation.MinMarginOutOfRange)]
    [InlineData(60, 80, 130, -0.01, 0.10, RuleViolation.MinMarginOutOfRange)]
    [InlineData(60, 80, 130, 0.15, 0, RuleViolation.MaxChangeOutOfRange)]
    [InlineData(60, 80, 130, 0.15, 1.01, RuleViolation.MaxChangeOutOfRange)]
    [InlineData(60, 80, 2000000000, 0.15, 0.10, RuleViolation.AmountTooLarge)]
    [InlineData(60.12345, 80, 130, 0.15, 0.10, RuleViolation.TooManyDecimals)]
    [InlineData(60, 80, 130, 0.123456, 0.10, RuleViolation.TooManyDecimals)]
    public void EachBrokenRule_IsNamed(double cost, double min, double max, double margin, double change, RuleViolation expected)
    {
        var rules = new ProductRules((decimal)cost, (decimal)min, (decimal)max, (decimal)margin, (decimal)change, true);

        Assert.Contains(expected, rules.Validate());
    }

    [Theory]
    [InlineData(0, 80, 80, 0, 1)]         // the extremes the database allows
    [InlineData(60.1234, 80, 130, 0.9999, 0.0001)]
    public void ValuesAtTheEdgesOfTheDatabaseConstraints_AreAccepted(double cost, double min, double max, double margin, double change)
    {
        Assert.Empty(new ProductRules((decimal)cost, (decimal)min, (decimal)max, (decimal)margin, (decimal)change, true).Validate());
    }

    [Fact]
    public void RulesOfAProduct_RoundTrip_AndCompareByValueWhateverTheScale()
    {
        var product = new Product();
        Valid.ApplyTo(product);

        Assert.Equal(Valid, ProductRules.Of(product));
        Assert.Equal(Valid, Valid with { Cost = 60.0000m, MinMarginThreshold = 0.1500m });   // the database returns scale 4
    }
}

public class UpdateProductRulesUseCaseTests
{
    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static readonly DateTimeOffset Now = new(2026, 11, 3, 9, 0, 0, TimeSpan.Zero);
    private readonly IProductRepository _products = Substitute.For<IProductRepository>();
    private readonly Guid _userId = Guid.NewGuid();

    // cost 60, current 100, +-10% -> allowed [90, 110]
    private readonly Product _product = new()
    {
        Id = Guid.NewGuid(), Cost = 60m, CurrentPrice = 100m, MinPrice = 80m, MaxPrice = 130m,
        MinMarginThreshold = 0.15m, MaxPriceChangePercent = 0.10m, RulesVersion = 7,
    };

    private UpdateProductRulesUseCase Sut()
    {
        _products.GetByIdAsync(_product.Id, Arg.Any<CancellationToken>()).Returns(_product);
        _products.TryUpdateRulesAsync(Arg.Any<ProductRulesUpdate>(), Arg.Any<CancellationToken>()).Returns(8);
        return new UpdateProductRulesUseCase(_products, new FixedTime(Now));
    }

    private ProductRules Rules(decimal maxPrice = 140m, bool active = true, decimal cost = 60m, decimal minPrice = 80m) =>
        new(cost, minPrice, maxPrice, 0.15m, 0.10m, active);

    private UpdateProductRulesCommand Command(ProductRules rules, int version = 7, bool confirm = false) =>
        new(_product.Id, rules, version, confirm, _userId);

    [Fact]
    public async Task ValidNewRules_AreSaved_AgainstTheVersionOnScreen_AndReportTheCorridor()
    {
        var result = await Sut().ExecuteAsync(Command(Rules()));

        Assert.Equal(UpdateRulesOutcome.Updated, result.Outcome);
        Assert.Equal(8, result.RulesVersion);
        Assert.Equal((90m, 110m, true), (result.Preview!.Bounds.Lower, result.Preview.Bounds.Upper, result.Preview.Bounds.IsFeasible));
        await _products.Received(1).TryUpdateRulesAsync(
            Arg.Is<ProductRulesUpdate>(u => u.ProductId == _product.Id && u.Rules == Rules(140m, true, 60m, 80m) && u.ExpectedRulesVersion == 7
                && u.UserId == _userId && u.ChangedAt == Now.UtcDateTime),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task InvalidRules_NameTheViolations_AndAreNotSaved()
    {
        var result = await Sut().ExecuteAsync(Command(Rules(maxPrice: 70m)));

        Assert.Equal(UpdateRulesOutcome.Invalid, result.Outcome);
        Assert.Contains(RuleViolation.MaxPriceBelowMinPrice, result.Violations);
        await _products.DidNotReceiveWithAnyArgs().TryUpdateRulesAsync(default!, default);
    }

    [Fact]
    public async Task IdenticalRules_WriteNothing_SoTheHistoryOnlyHoldsRealChanges()
    {
        var result = await Sut().ExecuteAsync(Command(ProductRules.Of(_product)));

        Assert.Equal(UpdateRulesOutcome.Unchanged, result.Outcome);
        Assert.Equal(7, result.RulesVersion);
        await _products.DidNotReceiveWithAnyArgs().TryUpdateRulesAsync(default!, default);
    }

    [Fact]
    public async Task AVersionThatMovedOn_IsAConflict_WithoutTryingToSave()
    {
        var result = await Sut().ExecuteAsync(Command(Rules(), version: 6));

        Assert.Equal(UpdateRulesOutcome.Conflict, result.Outcome);
        await _products.DidNotReceiveWithAnyArgs().TryUpdateRulesAsync(default!, default);
    }

    [Fact]
    public async Task LosingTheRaceAtSaveTime_IsAConflictToo()
    {
        var sut = Sut();
        _products.TryUpdateRulesAsync(Arg.Any<ProductRulesUpdate>(), Arg.Any<CancellationToken>()).Returns((int?)null);

        Assert.Equal(UpdateRulesOutcome.Conflict, (await sut.ExecuteAsync(Command(Rules()))).Outcome);
    }

    [Fact]
    public async Task RulesThatContradictEachOther_NeedAnExplicitConfirmation()
    {
        // margin floor 95 / 0.85 = 111.77 cannot be reached within +10% of 100
        var infeasible = Rules(cost: 95m);

        var refused = await Sut().ExecuteAsync(Command(infeasible));
        var confirmed = await Sut().ExecuteAsync(Command(infeasible, confirm: true));

        Assert.Equal(UpdateRulesOutcome.NeedsConfirmation, refused.Outcome);
        Assert.False(refused.Preview!.Bounds.IsFeasible);
        Assert.Equal(UpdateRulesOutcome.Updated, confirmed.Outcome);
        await _products.Received(1).TryUpdateRulesAsync(Arg.Any<ProductRulesUpdate>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DeactivatingAProduct_NeverNeedsThatConfirmation()
    {
        var result = await Sut().ExecuteAsync(Command(Rules(cost: 95m, active: false)));

        Assert.Equal(UpdateRulesOutcome.Updated, result.Outcome);
    }

    [Fact]
    public async Task AnUnknownProduct_IsNotFound()
    {
        var sut = Sut();

        Assert.Equal(UpdateRulesOutcome.NotFound, (await sut.ExecuteAsync(new UpdateProductRulesCommand(Guid.NewGuid(), Rules(), 1, false, _userId))).Outcome);
    }

    [Theory]
    [InlineData(100, 80, 130, false, false)]
    [InlineData(150, 80, 130, true, false)]     // current price above the new maximum
    [InlineData(75, 80, 130, true, false)]      // below the new minimum
    [InlineData(65, 60, 130, false, true)]      // inside the range, but below the margin floor of 60 / 0.85 = 70.59
    public void ThePreview_WarnsAboutThePriceAsItIsToday(decimal current, decimal min, decimal max, bool outside, bool marginTooLow)
    {
        var preview = RulesPreview.For(new ProductRules(60m, min, max, 0.15m, 0.10m, true), current);

        Assert.Equal((outside, marginTooLow), (preview.CurrentPriceOutsideRange, preview.CurrentMarginBelowFloor));
    }
}

public class DecisionsAgainstChangedRulesTests
{
    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private readonly IProductRepository _products = Substitute.For<IProductRepository>();
    private readonly IPriceRecommendationRepository _recommendations = Substitute.For<IPriceRecommendationRepository>();
    private readonly IPricePushTrigger _trigger = Substitute.For<IPricePushTrigger>();
    private readonly Guid _userId = Guid.NewGuid();
    private readonly Product _product = new()
    {
        Id = Guid.NewGuid(), Cost = 60m, CurrentPrice = 100m, MinPrice = 80m, MaxPrice = 130m,
        MinMarginThreshold = 0.15m, MaxPriceChangePercent = 0.10m, RulesVersion = 4,
    };

    public DecisionsAgainstChangedRulesTests()
    {
        _products.GetByIdAsync(_product.Id, Arg.Any<CancellationToken>()).Returns(_product);
        _recommendations.GetPendingForProductAsync(_product.Id).Returns(new PriceRecommendation
        {
            Id = Guid.NewGuid(), ProductId = _product.Id, RecommendedPrice = 105m, Status = RecommendationStatus.PendingReview,
        });
    }

    [Fact]
    public async Task Confirm_ValidatesAgainstAVersionOfTheRules_AndARaceIsAConflictThatSaysSo()
    {
        _recommendations.TryDecideAsync(Arg.Any<DecisionRecord>(), Arg.Any<CancellationToken>()).Returns(DecisionResult.RulesChanged);
        var sut = new ConfirmRecommendationUseCase(_products, _recommendations, new PriceGuardrailService(), new FixedTime(DateTimeOffset.UtcNow), _trigger);

        var result = await sut.ExecuteAsync(new ConfirmRecommendationCommand(_product.Id, null, _userId));

        Assert.Equal((ConfirmOutcome.Conflict, ConfirmRecommendationUseCase.ConcurrentRulesChangeReason), (result.Outcome, result.Reason));
        await _recommendations.Received(1).TryDecideAsync(Arg.Is<DecisionRecord>(d => d.ExpectedRulesVersion == 4), Arg.Any<CancellationToken>());
        _trigger.DidNotReceive().RequestDelivery();
    }

    [Fact]
    public async Task Override_ValidatesAgainstAVersionOfTheRules_AndARaceIsAConflictThatSaysSo()
    {
        _recommendations.TryDecideAsync(Arg.Any<DecisionRecord>(), Arg.Any<CancellationToken>()).Returns(DecisionResult.RulesChanged);
        var sut = new OverrideRecommendationUseCase(_products, _recommendations, new PriceGuardrailService(), new FixedTime(DateTimeOffset.UtcNow), _trigger);

        var result = await sut.ExecuteAsync(new OverrideRecommendationCommand(_product.Id, 95m, null, _userId));

        Assert.Equal((OverrideOutcome.Conflict, ConfirmRecommendationUseCase.ConcurrentRulesChangeReason), (result.Outcome, result.Reason));
        await _recommendations.Received(1).TryDecideAsync(Arg.Is<DecisionRecord>(d => d.ExpectedRulesVersion == 4), Arg.Any<CancellationToken>());
    }
}

public class ManageUsersUseCaseTests
{
    private readonly IUserDirectory _users = Substitute.For<IUserDirectory>();
    private readonly Guid _actor = Guid.NewGuid();
    private readonly ManageUsersUseCase _sut;

    public ManageUsersUseCaseTests() => _sut = new ManageUsersUseCase(_users);

    [Fact]
    public async Task Create_NormalizesTheEmail_AndGeneratesThePassword()
    {
        var id = Guid.NewGuid();
        _users.TryCreateAsync("new.user@shop.ua", UserRole.PricingManager, Arg.Any<string>(), _actor, Arg.Any<CancellationToken>()).Returns(id);

        var result = await _sut.CreateAsync("  New.User@Shop.UA ", UserRole.PricingManager, _actor);

        Assert.Equal((CreateUserOutcome.Created, id), (result.Outcome, result.UserId));
        Assert.Equal(TemporaryPassword.Length, result.TemporaryPassword!.Length);
        await _users.Received(1).TryCreateAsync("new.user@shop.ua", UserRole.PricingManager, result.TemporaryPassword, _actor, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-an-email")]
    [InlineData("a@localhost")]
    [InlineData("Name <a@shop.ua>")]
    [InlineData("two@at@shop.ua")]
    public async Task Create_RefusesAnInvalidEmail_WithoutTouchingTheDatabase(string email)
    {
        var result = await _sut.CreateAsync(email, UserRole.PricingManager, _actor);

        Assert.Equal(CreateUserOutcome.InvalidEmail, result.Outcome);
        await _users.DidNotReceiveWithAnyArgs().TryCreateAsync(default!, default, default!, default, default);
    }

    [Fact]
    public async Task Create_ATakenEmail_IsSaidSo_AndNoPasswordLeaves()
    {
        _users.TryCreateAsync(Arg.Any<string>(), Arg.Any<UserRole>(), Arg.Any<string>(), _actor, Arg.Any<CancellationToken>()).Returns((Guid?)null);

        var result = await _sut.CreateAsync("a@shop.ua", UserRole.PricingManager, _actor);

        Assert.Equal(CreateUserOutcome.EmailTaken, result.Outcome);
        Assert.Null(result.TemporaryPassword);
    }

    [Fact]
    public async Task AdministratorsCannotDemoteDeactivateOrResetThemselves()
    {
        Assert.Equal(ManageUserOutcome.OwnAccount, await _sut.ChangeRoleAsync(_actor, UserRole.PricingManager, _actor));
        Assert.Equal(ManageUserOutcome.OwnAccount, await _sut.SetActiveAsync(_actor, false, _actor));
        Assert.Equal(ManageUserOutcome.OwnAccount, (await _sut.ResetPasswordAsync(_actor, _actor)).Outcome);

        Assert.Empty(_users.ReceivedCalls());
    }

    [Theory]
    [InlineData(UserChangeResult.Applied, ManageUserOutcome.Applied)]
    [InlineData(UserChangeResult.NotFound, ManageUserOutcome.NotFound)]
    [InlineData(UserChangeResult.LastAdministrator, ManageUserOutcome.LastAdministrator)]
    public async Task TheDirectorysAnswer_IsPassedOn(UserChangeResult answer, ManageUserOutcome expected)
    {
        var target = Guid.NewGuid();
        _users.ChangeRoleAsync(target, UserRole.PricingManager, _actor, Arg.Any<CancellationToken>()).Returns(answer);
        _users.SetActiveAsync(target, false, _actor, Arg.Any<CancellationToken>()).Returns(answer);

        Assert.Equal(expected, await _sut.ChangeRoleAsync(target, UserRole.PricingManager, _actor));
        Assert.Equal(expected, await _sut.SetActiveAsync(target, false, _actor));
    }

    [Fact]
    public async Task ResetPassword_ReturnsTheGeneratedPassword_OnlyWhenItWasApplied()
    {
        var target = Guid.NewGuid();
        _users.ResetPasswordAsync(target, Arg.Any<string>(), _actor, Arg.Any<CancellationToken>()).Returns(UserChangeResult.Applied);
        _users.ResetPasswordAsync(Guid.Empty, Arg.Any<string>(), _actor, Arg.Any<CancellationToken>()).Returns(UserChangeResult.NotFound);

        var applied = await _sut.ResetPasswordAsync(target, _actor);
        var missing = await _sut.ResetPasswordAsync(Guid.Empty, _actor);

        Assert.Equal(TemporaryPassword.Length, applied.TemporaryPassword!.Length);
        await _users.Received(1).ResetPasswordAsync(target, applied.TemporaryPassword, _actor, Arg.Any<CancellationToken>());
        Assert.Equal((ManageUserOutcome.NotFound, (string?)null), (missing.Outcome, missing.TemporaryPassword));
    }

    [Fact]
    public async Task AnAdministratorMayUnlockTheirOwnAccount_ItChangesNoPrivileges()
    {
        _users.UnlockAsync(_actor, _actor, Arg.Any<CancellationToken>()).Returns(UserChangeResult.Applied);

        Assert.Equal(ManageUserOutcome.Applied, await _sut.UnlockAsync(_actor, _actor));
    }

    [Fact]
    public void TemporaryPasswords_AreRandom_AndHaveNoLookAlikes()
    {
        var passwords = Enumerable.Range(0, 200).Select(_ => TemporaryPassword.Generate()).ToList();

        Assert.Equal(200, passwords.Distinct().Count());
        Assert.All(passwords, p =>
        {
            Assert.Equal(TemporaryPassword.Length, p.Length);
            Assert.DoesNotContain(p, c => "0O1lI".Contains(c));
        });
    }
}

public class ChangeOwnPasswordUseCaseTests
{
    private readonly IUserAuthenticator _authenticator = Substitute.For<IUserAuthenticator>();
    private readonly Guid _userId = Guid.NewGuid();
    private const string Email = "user@shop.ua";

    private ChangeOwnPasswordUseCase Sut() => new(_authenticator);

    [Theory]
    [InlineData("", ChangePasswordOutcome.TooShort)]
    [InlineData("short", ChangePasswordOutcome.TooShort)]
    [InlineData("eleven-char", ChangePasswordOutcome.TooShort)]
    [InlineData("the-current-password", ChangePasswordOutcome.TooObvious)]
    [InlineData("USER@shop.ua", ChangePasswordOutcome.TooObvious)]    // the account's own email, in any capitalisation
    public async Task AWeakNewPassword_IsRefusedBeforeTheCurrentOneIsEvenChecked(string next, ChangePasswordOutcome expected)
    {
        var result = await Sut().ExecuteAsync(_userId, Email, "the-current-password", next);

        Assert.Equal(expected, result.Outcome);
        await _authenticator.DidNotReceiveWithAnyArgs().ChangePasswordAsync(default, default!, default!, default);
    }

    [Fact]
    public async Task TheAccountsOwnEmail_IsNotAPassword()
    {
        var result = await Sut().ExecuteAsync(_userId, "long.user@shop.ua", "the-current-password", "LONG.USER@shop.ua");

        Assert.Equal(ChangePasswordOutcome.TooObvious, result.Outcome);
    }

    [Fact]
    public async Task AnAbsurdlyLongPassword_IsRefused_HashingItWouldBeWastedWork()
    {
        var result = await Sut().ExecuteAsync(_userId, Email, "the-current-password", new string('x', ChangeOwnPasswordUseCase.MaxLength + 1));

        Assert.Equal(ChangePasswordOutcome.TooLong, result.Outcome);
    }

    [Fact]
    public async Task AGoodPassword_GoesToTheAuthenticator()
    {
        var expected = new ChangePasswordResult(ChangePasswordOutcome.Changed);
        _authenticator.ChangePasswordAsync(_userId, "the-current-password", "a-brand-new-password", Arg.Any<CancellationToken>()).Returns(expected);

        Assert.Same(expected, await Sut().ExecuteAsync(_userId, Email, "the-current-password", "a-brand-new-password"));
    }
}
