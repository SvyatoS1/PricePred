using Bunit;
using Bunit.TestDoubles;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using PricePred.Application.Administration;
using PricePred.Application.Common.Interfaces;
using PricePred.Application.Recommendations;
using PricePred.Domain.Entities;
using PricePred.Domain.Enums;
using PricePred.Domain.ValueObjects;
using PricePred.Web.Components.Admin;
using PricePred.Web.Components.Pages;
using PricePred.Web.Dashboard;

namespace PricePred.Web.UnitTests;

public class ProductRulesFormTests
{
    private static readonly ProductRules Rules = new(59.9m, 80m, 130.5m, 0.125m, 0.10m, true);

    private static ProductRulesForm Valid() => ProductRulesForm.From(Rules);

    [Fact]
    public void TheForm_ShowsPercentsAndUkrainianDecimals_AndRebuildsExactlyTheSameRules()
    {
        var form = Valid();

        Assert.Equal(("59,90", "130,50", "12,5", "10"), (form.Cost, form.MaxPrice, form.MinMarginPercent, form.MaxChangePercent));
        Assert.Equal(Rules, form.TryBuild(out var errors));
        Assert.Empty(errors);
    }

    [Fact]
    public void AStoredValueWithFourDecimals_SurvivesOpeningAndSaving()
    {
        var precise = Rules with { Cost = 59.1234m, MinMarginThreshold = 0.1234m };

        Assert.Equal(precise, ProductRulesForm.From(precise).TryBuild(out _));
    }

    [Theory]
    [InlineData("99.5", 99.5)]
    [InlineData("99,5", 99.5)]
    [InlineData("1 299,50", 1299.5)]
    [InlineData("1 299,50", 1299.5)]   // no-break space, as Ukrainian number formatting produces
    public void NumbersAreReadTheWayPeopleTypeThem(string text, double expected)
    {
        var form = Valid();
        form.MaxPrice = text;

        Assert.Equal((decimal)expected, form.TryBuild(out _)!.MaxPrice);
    }

    [Theory]
    [InlineData(nameof(ProductRulesForm.Cost), "", "Заповніть")]
    [InlineData(nameof(ProductRulesForm.Cost), "abc", "Вкажіть число")]
    [InlineData(nameof(ProductRulesForm.Cost), "-1", "від'ємною")]
    [InlineData(nameof(ProductRulesForm.Cost), "1,23456", "чотирьох знаків")]
    [InlineData(nameof(ProductRulesForm.Cost), "2000000000", "Завелике")]
    [InlineData(nameof(ProductRulesForm.MinPrice), "0", "більшою за нуль")]
    [InlineData(nameof(ProductRulesForm.MaxPrice), "50", "меншою за мінімальну")]
    [InlineData(nameof(ProductRulesForm.MinMarginPercent), "100", "від 0 до 99,99")]
    [InlineData(nameof(ProductRulesForm.MinMarginPercent), "12,345", "двох знаків")]
    [InlineData(nameof(ProductRulesForm.MaxChangePercent), "0", "більшою за 0")]
    [InlineData(nameof(ProductRulesForm.MaxChangePercent), "101", "не більшою за 100")]
    public void EachMistake_IsShownOnItsOwnField(string field, string text, string message)
    {
        var form = Valid();
        typeof(ProductRulesForm).GetProperty(field)!.SetValue(form, text);

        Assert.Null(form.TryBuild(out var errors));
        Assert.Contains(message, errors[field]);
        Assert.Single(errors);
    }
}

public class AdminTextTests
{
    [Fact]
    public void RuleDifferences_ListOnlyWhatChanged_InPlainUkrainian()
    {
        var before = new ProductRules(60m, 80m, 130m, 0.15m, 0.10m, true);
        var after = before with { MaxPrice = 140.5m, MinMarginThreshold = 0.2m, IsActive = false };

        Assert.Equal(new[]
        {
            "Максимальна ціна: 130,00 → 140,50",
            "Мінімальна маржа: 15 % → 20 %",
            "Товар деактивовано",
        }, Uk.RuleDifferences(before, after));
    }

    [Fact]
    public void RuleDifferences_NameTheEmergencyDeficitAndItsCeiling()
    {
        var before = new ProductRules(60m, 80m, 130m, 0.15m, 0.10m, true);

        Assert.Equal(new[] { "Увімкнено режим аварійного дефіциту", "Стеля під час дефіциту: × 1,5 → × 2,0" },
            Uk.RuleDifferences(before, before with { IsEmergencyDeficit = true, EmergencyCeilingMultiplier = 2m }));
        Assert.Equal(new[] { "Режим аварійного дефіциту вимкнено" },
            Uk.RuleDifferences(before with { IsEmergencyDeficit = true }, before));
    }

    [Fact]
    public void EveryRole_HasAUkrainianName()
    {
        foreach (var role in Enum.GetValues<UserRole>()) Assert.NotEqual(role.ToString(), Uk.Role(role));
    }

    [Fact]
    public void AConcurrentRuleChange_HasItsOwnExplanationForManagers()
    {
        Assert.Contains("Адміністратор щойно змінив правила", DashboardService.StaleMessage(ConfirmRecommendationUseCase.ConcurrentRulesChangeReason));
    }
}

public class ProductRulesEditorTests : BunitContext
{
    private readonly IAdminService _admin = Substitute.For<IAdminService>();
    private readonly ProductListItem _item = new(
        Guid.NewGuid(), "68719489871", "Кросівки", "sports", 100m, new ProductRules(60m, 80m, 130m, 0.15m, 0.10m, true), 3);
    private int _saved;

    public ProductRulesEditorTests()
    {
        Services.AddSingleton(_admin);
        _admin.GetProductAsync(_item.Id, Arg.Any<CancellationToken>()).Returns(_item);
        _admin.SaveRulesAsync(_item.Id, Arg.Any<ProductRules>(), Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(ci => new UpdateProductRulesResult(UpdateRulesOutcome.Updated, Array.Empty<RuleViolation>(), null, 4));
    }

    private IRenderedComponent<ProductRulesEditor> Editor() =>
        Render<ProductRulesEditor>(p => p.Add(c => c.ProductId, _item.Id).Add(c => c.OnSaved, () => _saved++));

    private static void Type(IRenderedComponent<ProductRulesEditor> cut, int field, string text) =>
        cut.FindAll(".form-grid input")[field].Input(text);

    private const int Cost = 0, MaxPrice = 2, MaxChange = 4;

    [Fact]
    public void Shows_TheProduct_ItsRules_TheCurrentPriceAsReadOnly_AndTheAllowedCorridor()
    {
        var cut = Editor();

        Assert.Contains("Кросівки", cut.Find("h2").TextContent);
        Assert.Equal(new[] { "60,00", "80,00", "130,00", "15", "10", "1,5" }, cut.FindAll(".form-grid input").Select(i => i.GetAttribute("value")));
        Assert.Contains("100,00", cut.Find("dl.facts").TextContent);
        Assert.Equal(6, cut.FindAll(".form-grid input").Count);                // no field for the current price
        Assert.Contains("від 90,00 до 110,00", cut.Find(".preview").TextContent);
        Assert.Equal($"/products/{_item.Id}/history", cut.Find("a.btn.link").GetAttribute("href"));
    }

    [Fact]
    public void Save_IsDisabledUntilSomethingChanges_AndUndoPutsItBack()
    {
        var cut = Editor();
        Assert.True(cut.Find("button.primary").HasAttribute("disabled"));

        Type(cut, MaxPrice, "140");
        Assert.False(cut.Find("button.primary").HasAttribute("disabled"));

        cut.Find(".form-actions button:not(.primary)").Click();
        Assert.Equal("130,00", cut.FindAll(".form-grid input")[MaxPrice].GetAttribute("value"));
        Assert.True(cut.Find("button.primary").HasAttribute("disabled"));
    }

    private const int EmergencyCeiling = 5;

    [Fact]
    public void TickingTheDeficit_WidensThePreview_AndIsSaved()
    {
        var cut = Editor();

        cut.Find("fieldset.emergency input[type=checkbox]").Change(true);
        Assert.Contains("від 80,00 до 120,00", cut.Find(".preview").TextContent);   // +/-20 % instead of 10 %

        cut.Find("form").Submit();
        _admin.Received(1).SaveRulesAsync(_item.Id, Arg.Is<ProductRules>(r => r.IsEmergencyDeficit && r.EmergencyCeilingMultiplier == 1.5m),
            3, false, Arg.Any<CancellationToken>());
    }

    [Fact]
    public void AnEmergencyCeilingOutsideOneToThree_IsShownOnItsField()
    {
        var cut = Editor();

        Type(cut, EmergencyCeiling, "3,5");

        Assert.Contains("від 1 до 3,0", cut.Find(".hint.error").TextContent);
        Assert.True(cut.Find("button.primary").HasAttribute("disabled"));
    }

    [Fact]
    public void ThePreview_FollowsTheFields_AsTheyAreTyped()
    {
        var cut = Editor();

        Type(cut, MaxChange, "20");

        Assert.Contains("від 80,00 до 120,00", cut.Find(".preview").TextContent);
    }

    [Fact]
    public void AMistake_IsShownOnItsField_AndBlocksSaving()
    {
        var cut = Editor();

        Type(cut, MaxPrice, "50");

        Assert.Contains("меншою за мінімальну", cut.Find(".hint.error").TextContent);
        Assert.Equal("true", cut.FindAll(".form-grid input")[MaxPrice].GetAttribute("aria-invalid"));
        Assert.True(cut.Find("button.primary").HasAttribute("disabled"));
        Assert.Empty(cut.FindAll(".preview"));
    }

    [Fact]
    public void Saving_SendsTheRulesAndTheVersionOnScreen_ThenReportsAndOffersARecalculation()
    {
        var cut = Editor();
        Type(cut, MaxPrice, "140");

        cut.Find("form.rules-form").Submit();

        cut.WaitForAssertion(() => Assert.Contains("Правила збережено", cut.Find(".banner.ok").TextContent));
        _admin.Received(1).SaveRulesAsync(_item.Id, _item.Rules with { MaxPrice = 140m }, 3, false, Arg.Any<CancellationToken>());
        Assert.Equal(1, _saved);
        Assert.True(cut.Find("button.primary").HasAttribute("disabled"));   // saved: nothing left to save

        _admin.QueueRecalculationAsync(Arg.Any<CancellationToken>()).Returns(true);
        cut.Find(".banner.ok button").Click();
        cut.WaitForAssertion(() => Assert.Contains("Перерахунок запущено", cut.Find(".banner.ok").TextContent));
    }

    [Fact]
    public void TheNextSave_UsesTheNewVersion()
    {
        var cut = Editor();
        Type(cut, MaxPrice, "140");
        cut.Find("form.rules-form").Submit();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".banner.ok")));

        Type(cut, MaxPrice, "150");
        cut.Find("form.rules-form").Submit();

        _admin.Received(1).SaveRulesAsync(_item.Id, Arg.Any<ProductRules>(), 4, false, Arg.Any<CancellationToken>());
    }

    [Fact]
    public void RulesThatContradictEachOther_AreExplained_AndSavingNeedsAnExplicitTick()
    {
        var cut = Editor();

        Type(cut, Cost, "95");   // margin floor 111.77 is out of reach of +10% from 100

        Assert.Contains("суперечать одне одному", cut.Find(".banner.warn").TextContent);
        Assert.True(cut.Find("button.primary").HasAttribute("disabled"));

        cut.Find(".banner.warn input[type=checkbox]").Change(true);
        Assert.False(cut.Find("button.primary").HasAttribute("disabled"));

        cut.Find("form.rules-form").Submit();
        _admin.Received(1).SaveRulesAsync(_item.Id, Arg.Is<ProductRules>(r => r.Cost == 95m), 3, true, Arg.Any<CancellationToken>());
    }

    [Fact]
    public void ACurrentPriceOutsideTheNewRange_IsPointedOut_ButNotAnError()
    {
        var cut = Editor();

        Type(cut, MaxPrice, "90");

        Assert.Contains("виходить за межі", cut.Find(".banner.info").TextContent);
    }

    [Fact]
    public void AnotherAdministratorsChange_IsReported_WithAWayToReload()
    {
        _admin.SaveRulesAsync(_item.Id, Arg.Any<ProductRules>(), Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new UpdateProductRulesResult(UpdateRulesOutcome.Conflict, Array.Empty<RuleViolation>()));
        var cut = Editor();
        Type(cut, MaxPrice, "140");
        cut.Find("form.rules-form").Submit();
        cut.WaitForAssertion(() => Assert.Contains("Інший адміністратор", cut.Find(".banner.error").TextContent));
        _admin.ClearReceivedCalls();

        cut.Find(".banner.error button").Click();

        _admin.Received(1).GetProductAsync(_item.Id, Arg.Any<CancellationToken>());
        Assert.Equal(0, _saved);
    }

    [Fact]
    public void AServerFailure_IsShown_NotThrown()
    {
        _admin.SaveRulesAsync(_item.Id, Arg.Any<ProductRules>(), Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns<UpdateProductRulesResult>(_ => throw new UnauthorizedAccessException());
        var cut = Editor();
        Type(cut, MaxPrice, "140");

        cut.Find("form.rules-form").Submit();

        cut.WaitForAssertion(() => Assert.Contains("Не вдалося зберегти", cut.Find(".banner.error").TextContent));
    }

    [Fact]
    public void AProductThatCannotBeLoaded_OffersARetry()
    {
        _admin.GetProductAsync(_item.Id, Arg.Any<CancellationToken>()).Returns<ProductListItem?>(_ => throw new InvalidOperationException("db"));

        Assert.Contains("Не вдалося завантажити", Editor().Find(".banner.error").TextContent);
    }
}

public class AdminProductsPageTests : BunitContext
{
    private readonly IAdminService _admin = Substitute.For<IAdminService>();
    private static readonly ProductRules Rules = new(60m, 80m, 130m, 0.15m, 0.10m, true);
    private readonly ProductListItem _shoes = new(Guid.NewGuid(), null, "Кросівки", "sports", 100m, Rules, 1);
    private readonly ProductListItem _phone = new(Guid.NewGuid(), null, "Телефон", "electronics", 500m, Rules with { IsActive = false }, 1);
    private readonly BunitPersistentComponentState _persisted;

    public AdminProductsPageTests()
    {
        _persisted = AddBunitPersistentComponentState();
        Services.AddSingleton(_admin);
        _admin.GetProductCategoriesAsync(Arg.Any<CancellationToken>()).Returns(new[] { "electronics", "sports" });
        _admin.GetProductsAsync(Arg.Any<ProductListQuery>(), Arg.Any<CancellationToken>())
            .Returns(_ => new PagedResult<ProductListItem>(new[] { _shoes, _phone }, 2, 1, 50));
        _admin.GetProductAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(ci => ci.Arg<Guid>() == _shoes.Id ? _shoes : _phone);
    }

    [Fact]
    public void ListsTheCatalog_WithRangeMarginAndChange_AndMarksInactiveProducts()
    {
        var rows = Render<AdminProducts>().FindAll("table.selectable tbody tr");

        Assert.Equal(2, rows.Count);
        Assert.Contains("80,00 – 130,00", rows[0].TextContent);
        Assert.Contains("15 %", rows[0].TextContent);
        Assert.Contains("10 %", rows[0].TextContent);
        Assert.DoesNotContain("Неактивний", rows[0].TextContent);
        Assert.Contains("Неактивний", rows[1].TextContent);
    }

    [Fact]
    public void SelectingAProduct_OpensItsRules()
    {
        var cut = Render<AdminProducts>();
        Assert.Contains("Виберіть товар у списку", cut.Find("aside.side").TextContent);

        cut.FindAll("button.rowbtn")[0].Click();

        cut.WaitForAssertion(() => Assert.Contains("Кросівки", cut.Find("aside.side h2").TextContent));
    }

    [Fact]
    public void Filters_AreSentToTheServer_FromPageOne()
    {
        var cut = Render<AdminProducts>();
        _admin.ClearReceivedCalls();

        cut.Find("#category").Change("sports");
        cut.Find("#activity").Change(nameof(ProductActivityFilter.Inactive));

        _admin.Received().GetProductsAsync(
            Arg.Is<ProductListQuery>(q => q.Category == "sports" && q.Activity == ProductActivityFilter.Inactive && q.Page == 1), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void AfterSaving_TheListIsRefreshed()
    {
        _admin.SaveRulesAsync(Arg.Any<Guid>(), Arg.Any<ProductRules>(), Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new UpdateProductRulesResult(UpdateRulesOutcome.Updated, Array.Empty<RuleViolation>(), null, 2));
        var cut = Render<AdminProducts>();
        cut.FindAll("button.rowbtn")[0].Click();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("form.rules-form")));
        _admin.ClearReceivedCalls();

        cut.FindAll(".form-grid input")[2].Input("140");
        cut.Find("form.rules-form").Submit();

        cut.WaitForAssertion(() => _admin.Received().GetProductsAsync(Arg.Any<ProductListQuery>(), Arg.Any<CancellationToken>()));
    }

    [Fact]
    public void ALoadFailure_IsAnAlert_NotAnUnhandledException()
    {
        _admin.GetProductsAsync(Arg.Any<ProductListQuery>(), Arg.Any<CancellationToken>()).Returns<PagedResult<ProductListItem>>(_ => throw new InvalidOperationException("db"));

        Assert.Contains("Не вдалося завантажити товари", Render<AdminProducts>().Find("[role=alert]").TextContent);
    }

    [Fact]
    public void TheInteractiveInstance_ReusesThePrerenderedList()
    {
        Render<AdminProducts>();
        _persisted.TriggerOnPersisting();
        _admin.ClearReceivedCalls();

        var second = Render<AdminProducts>();

        Assert.Equal(2, second.FindAll("table.selectable tbody tr").Count);
        _admin.DidNotReceiveWithAnyArgs().GetProductsAsync(default!, default);
    }
}

public class AdminUsersPageTests : BunitContext
{
    private readonly IAdminService _admin = Substitute.For<IAdminService>();
    private readonly UserListItem _me = new(Guid.NewGuid(), "admin@shop.ua", UserRole.Administrator, true, null);
    private readonly UserListItem _manager = new(Guid.NewGuid(), "manager@shop.ua", UserRole.PricingManager, true, null);
    private readonly UserListItem _inactive = new(Guid.NewGuid(), "gone@shop.ua", UserRole.PricingManager, false, null);
    private readonly UserListItem _locked = new(Guid.NewGuid(), "locked@shop.ua", UserRole.PricingManager, true, DateTime.UtcNow.AddMinutes(10));

    public AdminUsersPageTests()
    {
        AddBunitPersistentComponentState();
        Services.AddSingleton(_admin);
        _admin.GetCurrentUserIdAsync().Returns(_me.Id);
        _admin.GetUsersAsync(Arg.Any<CancellationToken>()).Returns(new[] { _me, _manager, _inactive, _locked });
    }

    private static IEnumerable<AngleSharp.Dom.IElement> Rows(IRenderedComponent<AdminUsers> cut) => cut.FindAll("tbody tr");

    private AngleSharp.Dom.IElement Row(IRenderedComponent<AdminUsers> cut, UserListItem user) =>
        Rows(cut).Single(r => r.TextContent.Contains(user.Email));

    private static void ClickIn(AngleSharp.Dom.IElement row, string text)
    {
        var button = row.QuerySelectorAll("button").Single(b => b.TextContent.Contains(text));
        button.Click();
    }

    [Fact]
    public void Lists_EveryoneWithRoleAndState()
    {
        var cut = Render<AdminUsers>();

        Assert.Equal(4, Rows(cut).Count());
        Assert.Contains("Активний", Row(cut, _manager).TextContent);
        Assert.Contains("Деактивований", Row(cut, _inactive).TextContent);
        Assert.Contains("Заблоковано до", Row(cut, _locked).TextContent);
        Assert.Equal("PricingManager", Row(cut, _manager).QuerySelector("select")!.GetAttribute("value"));
    }

    [Fact]
    public void YourOwnRow_HasNoWayToLockYourselfOut()
    {
        var row = Row(Render<AdminUsers>(), _me);

        Assert.Contains("це ви", row.TextContent);
        Assert.True(row.QuerySelector("select")!.HasAttribute("disabled"));
        Assert.Empty(row.QuerySelectorAll("button"));
        Assert.Equal("/account/password", row.QuerySelector("a")!.GetAttribute("href"));
    }

    [Fact]
    public void AddingAUser_ShowsTheTemporaryPasswordOnce_AndClearsTheForm()
    {
        _admin.CreateUserAsync("new@shop.ua", UserRole.PricingManager, Arg.Any<CancellationToken>())
            .Returns(new CreateUserResult(CreateUserOutcome.Created, Guid.NewGuid(), "TempPass12345678"));
        var cut = Render<AdminUsers>();

        cut.Find("#new-email").Input("New@Shop.ua".ToLowerInvariant());
        cut.Find("form.filters").Submit();

        cut.WaitForAssertion(() => Assert.Contains("TempPass12345678", cut.Find("code.secret").TextContent));
        Assert.Contains("new@shop.ua", cut.Find(".banner.ok").TextContent);
        Assert.Equal("", cut.Find("#new-email").GetAttribute("value"));

        cut.Find(".banner.ok button").Click();
        Assert.Empty(cut.FindAll("code.secret"));
    }

    [Theory]
    [InlineData(CreateUserOutcome.EmailTaken, "вже є")]
    [InlineData(CreateUserOutcome.InvalidEmail, "Некоректна адреса")]
    public void AddingAUser_ExplainsWhyNot(CreateUserOutcome outcome, string message)
    {
        _admin.CreateUserAsync(Arg.Any<string>(), Arg.Any<UserRole>(), Arg.Any<CancellationToken>()).Returns(new CreateUserResult(outcome));
        var cut = Render<AdminUsers>();

        cut.Find("#new-email").Input("someone@shop.ua");
        cut.Find("form.filters").Submit();

        cut.WaitForAssertion(() => Assert.Contains(message, cut.Find(".hint.error").TextContent));
        Assert.Empty(cut.FindAll("code.secret"));
    }

    [Fact]
    public void ChangingARole_IsSent_AndTheListReloads()
    {
        _admin.ChangeRoleAsync(_manager.Id, UserRole.Administrator, Arg.Any<CancellationToken>()).Returns(ManageUserOutcome.Applied);
        var cut = Render<AdminUsers>();
        _admin.ClearReceivedCalls();

        Row(cut, _manager).QuerySelector("select")!.Change(nameof(UserRole.Administrator));

        cut.WaitForAssertion(() => Assert.Contains("Адміністратор", cut.Find(".banner.ok").TextContent));
        _admin.Received(1).ChangeRoleAsync(_manager.Id, UserRole.Administrator, Arg.Any<CancellationToken>());
        _admin.Received(1).GetUsersAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public void ARefusedChange_SaysWhy()
    {
        _admin.ChangeRoleAsync(_manager.Id, UserRole.Administrator, Arg.Any<CancellationToken>()).Returns(ManageUserOutcome.LastAdministrator);
        var cut = Render<AdminUsers>();

        Row(cut, _manager).QuerySelector("select")!.Change(nameof(UserRole.Administrator));

        cut.WaitForAssertion(() => Assert.Contains("хоча б один активний адміністратор", cut.Find(".banner.error").TextContent));
    }

    [Fact]
    public void Deactivating_AsksFirst_AndCancellingDoesNothing()
    {
        var cut = Render<AdminUsers>();

        ClickIn(Row(cut, _manager), "Деактивувати");
        Assert.Contains("сесії користувача завершаться", Row(cut, _manager).TextContent);
        ClickIn(Row(cut, _manager), "Скасувати");

        _admin.DidNotReceiveWithAnyArgs().SetActiveAsync(default, default, default);
        Assert.NotEmpty(Row(cut, _manager).QuerySelectorAll("button"));
    }

    [Fact]
    public void Deactivating_OnceConfirmed_IsDone()
    {
        _admin.SetActiveAsync(_manager.Id, false, Arg.Any<CancellationToken>()).Returns(ManageUserOutcome.Applied);
        var cut = Render<AdminUsers>();

        ClickIn(Row(cut, _manager), "Деактивувати");
        ClickIn(Row(cut, _manager), "Підтвердити");

        cut.WaitForAssertion(() => Assert.Contains("деактивовано", cut.Find(".banner.ok").TextContent));
        _admin.Received(1).SetActiveAsync(_manager.Id, false, Arg.Any<CancellationToken>());
    }

    [Fact]
    public void ResettingAPassword_AsksFirst_ThenShowsTheNewOneOnce()
    {
        _admin.ResetPasswordAsync(_manager.Id, Arg.Any<CancellationToken>()).Returns(new ResetPasswordResult(ManageUserOutcome.Applied, "NewTemp123456789"));
        var cut = Render<AdminUsers>();

        ClickIn(Row(cut, _manager), "Скинути пароль");
        _admin.DidNotReceiveWithAnyArgs().ResetPasswordAsync(default, default);
        ClickIn(Row(cut, _manager), "Підтвердити");

        cut.WaitForAssertion(() => Assert.Contains("NewTemp123456789", cut.Find("code.secret").TextContent));
        Assert.Contains("manager@shop.ua", cut.Find(".banner.ok").TextContent);
    }

    [Fact]
    public void AnInactiveUser_CanBeActivated_ALockedOneUnlocked()
    {
        _admin.SetActiveAsync(_inactive.Id, true, Arg.Any<CancellationToken>()).Returns(ManageUserOutcome.Applied);
        _admin.UnlockAsync(_locked.Id, Arg.Any<CancellationToken>()).Returns(ManageUserOutcome.Applied);
        var cut = Render<AdminUsers>();

        ClickIn(Row(cut, _inactive), "Активувати");
        cut.WaitForAssertion(() => _admin.Received(1).SetActiveAsync(_inactive.Id, true, Arg.Any<CancellationToken>()));

        ClickIn(Row(cut, _locked), "Розблокувати");
        cut.WaitForAssertion(() => _admin.Received(1).UnlockAsync(_locked.Id, Arg.Any<CancellationToken>()));
    }

    [Fact]
    public void AServerFailure_IsShown_NotThrown()
    {
        _admin.UnlockAsync(_locked.Id, Arg.Any<CancellationToken>()).Returns<ManageUserOutcome>(_ => throw new UnauthorizedAccessException());
        var cut = Render<AdminUsers>();

        ClickIn(Row(cut, _locked), "Розблокувати");

        cut.WaitForAssertion(() => Assert.Contains("помилку сервера", cut.Find(".banner.error").TextContent));
    }

    [Fact]
    public void ALoadFailure_IsAnAlert()
    {
        _admin.GetUsersAsync(Arg.Any<CancellationToken>()).Returns<IReadOnlyList<UserListItem>>(_ => throw new InvalidOperationException("db"));

        Assert.Contains("Не вдалося завантажити користувачів", Render<AdminUsers>().Find("[role=alert]").TextContent);
    }
}

public class RuleHistoryInPageTests : BunitContext
{
    private readonly IDashboardService _dashboard = Substitute.For<IDashboardService>();
    private readonly Product _product = Fixtures.Product();

    public RuleHistoryInPageTests()
    {
        AddBunitPersistentComponentState();
        Services.AddSingleton(_dashboard);
        _dashboard.GetProductAsync(_product.Id, Arg.Any<CancellationToken>()).Returns(Fixtures.View(_product));
        _dashboard.GetAuditAsync(_product.Id, Arg.Any<CancellationToken>()).Returns(Array.Empty<AuditLogItem>());
        _dashboard.GetRecommendationHistoryAsync(_product.Id, Arg.Any<CancellationToken>()).Returns(Array.Empty<PriceRecommendation>());
    }

    [Fact]
    public void TheHistoryPage_ShowsWhoChangedTheRulesAndWhat()
    {
        var before = new ProductRules(60m, 80m, 130m, 0.15m, 0.10m, true);
        _dashboard.GetRuleChangesAsync(_product.Id, Arg.Any<CancellationToken>()).Returns(new[]
        {
            new ProductRuleChangeItem(1, DateTime.UtcNow, "admin@shop.ua", before, before with { MaxPrice = 140m }),
        });

        var section = Render<ProductHistory>(p => p.Add(c => c.ProductId, _product.Id)).Find("section[aria-labelledby=rules-title]");

        Assert.Contains("admin@shop.ua", section.TextContent);
        Assert.Contains("Максимальна ціна: 130,00 → 140,00", section.TextContent);
        Assert.Empty(section.QuerySelectorAll("button"));
    }

    [Fact]
    public void NoChangesYet_IsSaidPlainly()
    {
        _dashboard.GetRuleChangesAsync(_product.Id, Arg.Any<CancellationToken>()).Returns(Array.Empty<ProductRuleChangeItem>());

        Assert.Contains("ще не змінювалися", Render<ProductHistory>(p => p.Add(c => c.ProductId, _product.Id)).Markup);
    }
}
