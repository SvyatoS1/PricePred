using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using PricePred.Application.Administration;
using PricePred.Application.Common.Interfaces;
using PricePred.Domain.Entities;
using PricePred.Domain.Enums;
using PricePred.Domain.ValueObjects;
using PricePred.Infrastructure.Identity;
using PricePred.Infrastructure.Persistence;
using PricePred.Infrastructure.Persistence.Repositories;

namespace PricePred.Infrastructure.IntegrationTests;

/// <summary>Changing a product's rules against the real database.</summary>
[Collection(DatabaseCollection.Name)]
public class ProductRulesRepositoryTests(DatabaseFixture db)
{
    private static readonly ProductRules NewRules = new(55m, 70m, 140m, 0.20m, 0.05m, true);

    private async Task<(Product Product, Guid UserId)> SeedAsync()
    {
        await using var ctx = db.AppContext();
        var product = SyncData.Product(externalId: null);
        var user = SyncData.User();
        ctx.AddRange(product, user);
        await ctx.SaveChangesAsync();
        return (product, user.Id);
    }

    private async Task<int?> UpdateAsync(Product product, Guid userId, ProductRules rules, int expected = 1)
    {
        await using var ctx = db.AppContext();
        return await new ProductRepository(ctx).TryUpdateRulesAsync(new ProductRulesUpdate(product.Id, rules, expected, userId, DateTime.UtcNow));
    }

    [RequiresDockerFact]
    public async Task Updating_ReplacesTheRules_BumpsTheVersion_AndRecordsWhoChangedWhat()
    {
        var (product, userId) = await SeedAsync();

        Assert.Equal(2, await UpdateAsync(product, userId, NewRules));

        await using var verify = db.AppContext();
        var stored = await verify.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id);
        Assert.Equal(NewRules, ProductRules.Of(stored));
        Assert.Equal((2, 100m), (stored.RulesVersion, stored.CurrentPrice));   // the price itself is not touched

        var change = Assert.Single(await new ProductRepository(verify).GetRuleChangesAsync(product.Id));
        Assert.Equal(NewRules, change.After);
        Assert.Equal(new ProductRules(60m, 80m, 130m, 0.15m, 0.10m, true), change.Before);
        Assert.EndsWith("@test.local", change.UserEmail);
    }

    [RequiresDockerFact]
    public async Task TwoAdministratorsFromTheSameVersion_OnlyOneWins_AndOnlyOneChangeIsRecorded()
    {
        var (product, userId) = await SeedAsync();

        var results = await Task.WhenAll(
            UpdateAsync(product, userId, NewRules with { MaxPrice = 150m }),
            UpdateAsync(product, userId, NewRules with { MaxPrice = 160m }));

        Assert.Single(results, r => r == 2);
        Assert.Single(results, r => r is null);
        await using var verify = db.AppContext();
        Assert.Single(await new ProductRepository(verify).GetRuleChangesAsync(product.Id));
    }

    [RequiresDockerFact]
    public async Task AStaleVersion_ChangesNothing()
    {
        var (product, userId) = await SeedAsync();

        Assert.Null(await UpdateAsync(product, userId, NewRules, expected: 9));

        await using var verify = db.AppContext();
        Assert.Equal(130m, (await verify.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).MaxPrice);
        Assert.Empty(await new ProductRepository(verify).GetRuleChangesAsync(product.Id));
    }

    [RequiresDockerFact]
    public async Task ADecisionValidatedAgainstOldRules_IsRefused_AndChangesNothing()
    {
        var (product, userId) = await SeedAsync();
        var rec = SyncData.Recommendation(product.Id, 105m);
        await using (var ctx = db.AppContext())
            await new PriceRecommendationRepository(ctx).SaveRangeAsync(new[] { rec });
        await UpdateAsync(product, userId, NewRules);   // the rules change after the guardrail check of version 1

        await using var decide = db.AppContext();
        var result = await new PriceRecommendationRepository(decide).TryDecideAsync(new DecisionRecord(
            product.Id, rec.Id, userId, 105m, AuditSource.Model, "v", DateTime.UtcNow, ExpectedCurrentPrice: 100m, ExpectedRulesVersion: 1));

        Assert.Equal(DecisionResult.RulesChanged, result);
        await using var verify = db.AppContext();
        Assert.Equal(100m, (await verify.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).CurrentPrice);
        Assert.Equal(RecommendationStatus.PendingReview, (await verify.PriceRecommendations.AsNoTracking().SingleAsync(r => r.Id == rec.Id)).Status);
        Assert.Empty(await verify.AuditLog.Where(a => a.ProductId == product.Id).ToListAsync());
    }

    [RequiresDockerFact]
    public async Task TheRuleHistory_IsAppendOnly_ForTheRuntimeRole()
    {
        var (product, userId) = await SeedAsync();
        await UpdateAsync(product, userId, NewRules);

        await using var ctx = db.AppContext();
        var update = await Assert.ThrowsAsync<PostgresException>(() =>
            ctx.Database.ExecuteSqlInterpolatedAsync($"""UPDATE "ProductRuleChanges" SET "NewCost" = 1 WHERE "ProductId" = {product.Id}"""));
        var delete = await Assert.ThrowsAsync<PostgresException>(() =>
            ctx.Database.ExecuteSqlInterpolatedAsync($"""DELETE FROM "ProductRuleChanges" WHERE "ProductId" = {product.Id}"""));

        Assert.Equal(("42501", "42501"), (update.SqlState, delete.SqlState));   // insufficient_privilege
    }

    [RequiresDockerFact]
    public async Task TheCatalogQuery_Filters_IncludesInactive_AndEscapesWildcards()
    {
        await using var ctx = await db.CreateIsolatedOwnerContextAsync();
        Product P(string name, string category, bool active)
        {
            var p = SyncData.Product(externalId: null);
            (p.Name, p.Category, p.IsActive) = (name, category, active);
            return p;
        }
        ctx.Products.AddRange(P("Кросівки", "sports", true), P("Знижка 50%", "sports", false), P("Телефон", "electronics", true));
        await ctx.SaveChangesAsync();
        var queries = new ProductAdminQueries(ctx);

        Assert.Equal(3, (await queries.GetProductsAsync(new ProductListQuery())).Total);
        Assert.Equal(new[] { "Знижка 50%" }, (await queries.GetProductsAsync(new ProductListQuery(Activity: ProductActivityFilter.Inactive))).Items.Select(i => i.Name));
        Assert.Equal(2, (await queries.GetProductsAsync(new ProductListQuery(Activity: ProductActivityFilter.Active))).Total);
        Assert.Equal(2, (await queries.GetProductsAsync(new ProductListQuery(Category: "sports"))).Total);
        Assert.Equal(new[] { "Знижка 50%" }, (await queries.GetProductsAsync(new ProductListQuery(Search: "50%"))).Items.Select(i => i.Name));
        Assert.Empty((await queries.GetProductsAsync(new ProductListQuery(Search: "5_%"))).Items);   // a literal underscore, not a wildcard
        Assert.Equal(new[] { "electronics", "sports" }, await queries.GetCategoriesAsync());         // inactive products' categories too
    }
}

/// <summary>User administration against the real database.</summary>
[Collection(DatabaseCollection.Name)]
public class UserDirectoryTests(DatabaseFixture db)
{
    private static readonly Guid Actor = Guid.NewGuid();

    private static UserDirectory Directory(AppDbContext ctx) => new(ctx, NullLogger<UserDirectory>.Instance);

    private static UserAuthenticator Authenticator(AppDbContext ctx) => new(ctx, new LoginLockoutOptions(), TimeProvider.System);

    /// <summary>The last-administrator rule counts every administrator, so these tests need a database of their own.</summary>
    private async Task<AppDbContext> IsolatedAsync() => await db.CreateIsolatedOwnerContextAsync();

    private static async Task<User> AddAsync(AppDbContext ctx, UserRole role, bool active = true, string password = "S3cret-test-password!")
    {
        var user = new User { Id = Guid.NewGuid(), Email = $"{Guid.NewGuid():N}@test.local", Role = role, IsActive = active, PasswordHash = UserAuthenticator.Hash(password) };
        ctx.Users.Add(user);
        await ctx.SaveChangesAsync();
        ctx.ChangeTracker.Clear();
        return user;
    }

    private static AppDbContext SameDatabase(AppDbContext ctx) =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(ctx.Database.GetConnectionString()!).Options);

    [RequiresDockerFact]
    public async Task Created_UserCanSignInWithTheGeneratedPassword_ATakenEmailIsRefused()
    {
        await using var ctx = await IsolatedAsync();
        var directory = Directory(ctx);

        var id = await directory.TryCreateAsync("new@shop.ua", UserRole.PricingManager, "temporary-password", Actor);
        var again = await directory.TryCreateAsync("new@shop.ua", UserRole.Administrator, "another", Actor);

        Assert.NotNull(id);
        Assert.Null(again);
        var login = await Authenticator(ctx).ValidateCredentialsAsync(" NEW@shop.ua ", "temporary-password");
        Assert.Equal((LoginOutcome.Succeeded, UserRole.PricingManager), (login.Outcome, login.User!.Role));
        Assert.Single(await directory.ListAsync());
    }

    [RequiresDockerFact]
    public async Task TheLastActiveAdministrator_CannotBeDemotedOrDeactivated()
    {
        await using var ctx = await IsolatedAsync();
        var only = await AddAsync(ctx, UserRole.Administrator);
        await AddAsync(ctx, UserRole.Administrator, active: false);   // an inactive administrator does not count
        await AddAsync(ctx, UserRole.PricingManager);
        var directory = Directory(ctx);

        Assert.Equal(UserChangeResult.LastAdministrator, await directory.ChangeRoleAsync(only.Id, UserRole.PricingManager, Actor));
        Assert.Equal(UserChangeResult.LastAdministrator, await directory.SetActiveAsync(only.Id, false, Actor));

        var stored = await ctx.Users.AsNoTracking().SingleAsync(u => u.Id == only.Id);
        Assert.Equal((UserRole.Administrator, true), (stored.Role, stored.IsActive));
    }

    [RequiresDockerFact]
    public async Task TwoAdministratorsDemotingEachOtherAtOnce_OneAlwaysRemains()
    {
        await using var ctx = await IsolatedAsync();
        for (var round = 0; round < 8; round++)
        {
            await ctx.Users.Where(u => u.Role == UserRole.Administrator).ExecuteUpdateAsync(s => s.SetProperty(u => u.Role, UserRole.PricingManager));
            var a = await AddAsync(ctx, UserRole.Administrator);
            var b = await AddAsync(ctx, UserRole.Administrator);

            async Task<UserChangeResult> DemoteAsync(Guid target, Guid actor)
            {
                await using var own = SameDatabase(ctx);
                return await Directory(own).ChangeRoleAsync(target, UserRole.PricingManager, actor);
            }

            var results = await Task.WhenAll(DemoteAsync(a.Id, b.Id), DemoteAsync(b.Id, a.Id));

            Assert.Single(results, r => r == UserChangeResult.Applied);
            Assert.Single(results, r => r == UserChangeResult.LastAdministrator);
            Assert.Equal(1, await ctx.Users.CountAsync(u => u.Role == UserRole.Administrator && u.IsActive));
        }
    }

    [RequiresDockerFact]
    public async Task ADeactivatedUser_CannotSignIn_AndTheirSessionIsNoLongerValid_UntilActivatedAgain()
    {
        await using var ctx = await IsolatedAsync();
        var user = await AddAsync(ctx, UserRole.PricingManager);
        var directory = Directory(ctx);
        var auth = Authenticator(ctx);

        await directory.SetActiveAsync(user.Id, false, Actor);
        Assert.Equal(LoginOutcome.InvalidCredentials, (await auth.ValidateCredentialsAsync(user.Email, "S3cret-test-password!")).Outcome);
        Assert.False(await auth.IsStillValidAsync(user.Id, UserRole.PricingManager, user.SecurityStamp));

        await directory.SetActiveAsync(user.Id, true, Actor);
        Assert.Equal(LoginOutcome.Succeeded, (await auth.ValidateCredentialsAsync(user.Email, "S3cret-test-password!")).Outcome);
    }

    [RequiresDockerFact]
    public async Task ResettingAPassword_EndsSessions_ClearsTheLockout_AndOnlyTheNewPasswordWorks()
    {
        await using var ctx = await IsolatedAsync();
        var user = await AddAsync(ctx, UserRole.PricingManager);
        var auth = Authenticator(ctx);
        for (var i = 0; i < 5; i++) await auth.ValidateCredentialsAsync(user.Email, "wrong");   // locked now

        Assert.Equal(UserChangeResult.Applied, await Directory(ctx).ResetPasswordAsync(user.Id, "temporary-password", Actor));

        Assert.False(await auth.IsStillValidAsync(user.Id, UserRole.PricingManager, user.SecurityStamp));
        Assert.Equal(LoginOutcome.InvalidCredentials, (await auth.ValidateCredentialsAsync(user.Email, "S3cret-test-password!")).Outcome);
        var login = await auth.ValidateCredentialsAsync(user.Email, "temporary-password");
        Assert.Equal(LoginOutcome.Succeeded, login.Outcome);
        Assert.True(await auth.IsStillValidAsync(user.Id, UserRole.PricingManager, login.User!.SecurityStamp));
    }

    [RequiresDockerFact]
    public async Task Unlocking_LetsTheUserInAgain_WithTheirOwnPassword()
    {
        await using var ctx = await IsolatedAsync();
        var user = await AddAsync(ctx, UserRole.PricingManager);
        var auth = Authenticator(ctx);
        for (var i = 0; i < 5; i++) await auth.ValidateCredentialsAsync(user.Email, "wrong");
        Assert.Equal(LoginOutcome.LockedOut, (await auth.ValidateCredentialsAsync(user.Email, "S3cret-test-password!")).Outcome);

        Assert.Equal(UserChangeResult.Applied, await Directory(ctx).UnlockAsync(user.Id, Actor));

        Assert.Equal(LoginOutcome.Succeeded, (await auth.ValidateCredentialsAsync(user.Email, "S3cret-test-password!")).Outcome);
    }

    [RequiresDockerFact]
    public async Task ChangesToAnUnknownUser_AreNotFound()
    {
        await using var ctx = await IsolatedAsync();
        var directory = Directory(ctx);
        var nobody = Guid.NewGuid();

        Assert.Equal(UserChangeResult.NotFound, await directory.ChangeRoleAsync(nobody, UserRole.Administrator, Actor));
        Assert.Equal(UserChangeResult.NotFound, await directory.SetActiveAsync(nobody, true, Actor));
        Assert.Equal(UserChangeResult.NotFound, await directory.ResetPasswordAsync(nobody, "x", Actor));
        Assert.Equal(UserChangeResult.NotFound, await directory.UnlockAsync(nobody, Actor));
    }

    [RequiresDockerFact]
    public async Task TheCommandLineRecovery_LetsALockedOutUserBackIn_AndEndsTheirOldSessions()
    {
        await using var ctx = await IsolatedAsync();
        var user = await AddAsync(ctx, UserRole.Administrator);
        var auth = Authenticator(ctx);
        for (var i = 0; i < 5; i++) await auth.ValidateCredentialsAsync(user.Email, "wrong");   // forgot it, and locked now

        var temporary = await PasswordRecovery.ResetAsync(ctx, " " + user.Email.ToUpperInvariant() + " ");

        Assert.Equal(TemporaryPassword.Length, temporary!.Length);
        Assert.False(await auth.IsStillValidAsync(user.Id, UserRole.Administrator, user.SecurityStamp));
        Assert.Equal(LoginOutcome.InvalidCredentials, (await auth.ValidateCredentialsAsync(user.Email, "S3cret-test-password!")).Outcome);
        Assert.Equal(LoginOutcome.Succeeded, (await auth.ValidateCredentialsAsync(user.Email, temporary)).Outcome);
    }

    [RequiresDockerFact]
    public async Task TheCommandLineRecovery_ForAnUnknownEmail_ChangesNothing()
    {
        await using var ctx = await IsolatedAsync();
        var user = await AddAsync(ctx, UserRole.Administrator);

        Assert.Null(await PasswordRecovery.ResetAsync(ctx, "nobody@shop.ua"));
        Assert.Null(await PasswordRecovery.ResetAsync(ctx, null));

        Assert.Equal(LoginOutcome.Succeeded, (await Authenticator(ctx).ValidateCredentialsAsync(user.Email, "S3cret-test-password!")).Outcome);
    }

    [RequiresDockerFact]
    public async Task ChangingOwnPassword_NeedsTheCurrentOne_AndWrongGuessesCountTowardsTheLockout()
    {
        await using var ctx = await IsolatedAsync();
        var user = await AddAsync(ctx, UserRole.PricingManager);
        var auth = Authenticator(ctx);

        Assert.Equal(ChangePasswordOutcome.WrongCurrentPassword, (await auth.ChangePasswordAsync(user.Id, "wrong", "a-brand-new-password")).Outcome);
        for (var i = 0; i < 3; i++) await auth.ChangePasswordAsync(user.Id, "wrong", "a-brand-new-password");
        var last = await auth.ChangePasswordAsync(user.Id, "wrong", "a-brand-new-password");

        Assert.Equal(ChangePasswordOutcome.LockedOut, last.Outcome);
        Assert.NotNull(last.LockedUntil);
        Assert.Equal(LoginOutcome.LockedOut, (await auth.ValidateCredentialsAsync(user.Email, "S3cret-test-password!")).Outcome);
    }

    [RequiresDockerFact]
    public async Task ChangingOwnPassword_GivesANewStamp_OldSessionsEnd_OnlyTheNewPasswordWorks()
    {
        await using var ctx = await IsolatedAsync();
        var user = await AddAsync(ctx, UserRole.PricingManager);
        var auth = Authenticator(ctx);

        var result = await auth.ChangePasswordAsync(user.Id, "S3cret-test-password!", "a-brand-new-password");

        Assert.Equal(ChangePasswordOutcome.Changed, result.Outcome);
        Assert.NotEqual(user.SecurityStamp, result.User!.SecurityStamp);
        Assert.False(await auth.IsStillValidAsync(user.Id, UserRole.PricingManager, user.SecurityStamp));
        Assert.True(await auth.IsStillValidAsync(user.Id, UserRole.PricingManager, result.User.SecurityStamp));
        Assert.Equal(LoginOutcome.InvalidCredentials, (await auth.ValidateCredentialsAsync(user.Email, "S3cret-test-password!")).Outcome);
        Assert.Equal(LoginOutcome.Succeeded, (await auth.ValidateCredentialsAsync(user.Email, "a-brand-new-password")).Outcome);
    }
}

/// <summary>The administration API and real session cookies over HTTP.</summary>
[Collection(DatabaseCollection.Name)]
public class AdministrationApiTests(DatabaseFixture db) : IAsyncLifetime
{
    private const string Password = "S3cret-test-password!";

    private AppDbContext _ctx = null!;
    private WebAppFactory _factory = null!;
    private User _admin = null!;
    private User _manager = null!;

    public async Task InitializeAsync()
    {
        _ctx = await db.CreateIsolatedOwnerContextAsync();
        _admin = new User { Id = Guid.NewGuid(), Email = "admin@test.local", Role = UserRole.Administrator, PasswordHash = UserAuthenticator.Hash(Password) };
        _manager = new User { Id = Guid.NewGuid(), Email = "manager@test.local", Role = UserRole.PricingManager, PasswordHash = UserAuthenticator.Hash(Password) };
        _ctx.Users.AddRange(_admin, _manager);
        await _ctx.SaveChangesAsync();
        _ctx.ChangeTracker.Clear();
        // the isolated database is owned by "postgres"; the app role has no grants there, so the app connects as the owner
        _factory = new WebAppFactory(_ctx.Database.GetConnectionString()!, useTestAuth: false);
    }

    public async Task DisposeAsync()
    {
        await _factory.DisposeAsync();
        await _ctx.DisposeAsync();
    }

    private HttpClient NewClient() => _factory.CreateClient(new WebApplicationFactoryClientOptions
    {
        AllowAutoRedirect = false, HandleCookies = true, BaseAddress = new Uri("https://localhost"),
    });

    private async Task<HttpClient> SignedInAsync(string email, string password = Password)
    {
        var client = NewClient();
        (await client.PostAsJsonAsync("/api/auth/login", new { email, password })).EnsureSuccessStatusCode();
        return client;
    }

    private async Task<Product> AddProductAsync()
    {
        var product = SyncData.Product(externalId: null);
        _ctx.Products.Add(product);
        await _ctx.SaveChangesAsync();
        _ctx.ChangeTracker.Clear();
        return product;
    }

    private static object RulesBody(int version = 1, decimal maxPrice = 140m, decimal cost = 60m, bool confirm = false,
        bool deficit = false, decimal ceiling = 1.5m) => new
    {
        cost, minPrice = 80m, maxPrice, minMarginThreshold = 0.15m, maxPriceChangePercent = 0.10m, isActive = true,
        isEmergencyDeficit = deficit, emergencyCeilingMultiplier = ceiling,
        expectedRulesVersion = version, confirmInfeasible = confirm,
    };

    // ---------------------------------------------------------------- who may do what
    [RequiresDockerFact]
    public async Task AdminRoutes_AreClosedToAnonymousAndManagers()
    {
        using var anonymous = NewClient();
        using var manager = await SignedInAsync(_manager.Email);
        var routes = new[] { "/api/admin/users", "/api/admin/products" };

        foreach (var route in routes)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(route)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await manager.GetAsync(route)).StatusCode);
        }
        Assert.Equal(HttpStatusCode.Forbidden, (await manager.PostAsJsonAsync("/api/admin/users", new { email = "x@shop.ua", role = "Administrator" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await manager.PutAsJsonAsync($"/api/admin/products/{Guid.NewGuid()}/rules", RulesBody())).StatusCode);

        // The pages too, and a browser gets an explanation rather than its own bare error page; an API client gets no HTML.
        foreach (var page in new[] { "/admin/users", "/admin/products" })
        {
            var refused = await manager.GetAsync(page);
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Contains("Access denied", await refused.Content.ReadAsStringAsync());
        }
        Assert.Empty(await (await manager.GetAsync("/api/admin/users")).Content.ReadAsStringAsync());
    }

    // ---------------------------------------------------------------- sessions follow the database
    [RequiresDockerFact]
    public async Task DeactivatingAUser_EndsTheirSessionOnTheNextRequest()
    {
        using var admin = await SignedInAsync(_admin.Email);
        using var manager = await SignedInAsync(_manager.Email);
        Assert.Equal(HttpStatusCode.OK, (await manager.GetAsync("/api/dynamics/status")).StatusCode);

        var off = await admin.PutAsJsonAsync($"/api/admin/users/{_manager.Id}/active", new { isActive = false });

        Assert.Equal(HttpStatusCode.NoContent, off.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await manager.GetAsync("/api/dynamics/status")).StatusCode);
    }

    [RequiresDockerFact]
    public async Task ChangingARole_EndsTheOldSession_TheNewRoleAppliesAfterSigningInAgain()
    {
        using var admin = await SignedInAsync(_admin.Email);
        using var manager = await SignedInAsync(_manager.Email);

        await admin.PutAsJsonAsync($"/api/admin/users/{_manager.Id}/role", new { role = "Administrator" });

        Assert.Equal(HttpStatusCode.Unauthorized, (await manager.GetAsync("/api/admin/users")).StatusCode);
        using var again = await SignedInAsync(_manager.Email);
        Assert.Equal(HttpStatusCode.OK, (await again.GetAsync("/api/admin/users")).StatusCode);
    }

    [RequiresDockerFact]
    public async Task ResettingAPassword_EndsTheSession_AndHandsBackATemporaryPasswordOnce()
    {
        using var admin = await SignedInAsync(_admin.Email);
        using var manager = await SignedInAsync(_manager.Email);

        var reset = await admin.PostAsync($"/api/admin/users/{_manager.Id}/reset-password", null);

        Assert.Equal(HttpStatusCode.OK, reset.StatusCode);
        Assert.Contains("no-store", reset.Headers.CacheControl!.ToString());
        var temporary = (await reset.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("temporaryPassword").GetString()!;
        Assert.Equal(HttpStatusCode.Unauthorized, (await manager.GetAsync("/api/dynamics/status")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await NewClient().PostAsJsonAsync("/api/auth/login", new { email = _manager.Email, password = Password })).StatusCode);
        using var signedIn = await SignedInAsync(_manager.Email, temporary);
        Assert.Equal(HttpStatusCode.OK, (await signedIn.GetAsync("/api/dynamics/status")).StatusCode);
    }

    [RequiresDockerFact]
    public async Task ChangingOwnPassword_KeepsThisSession_EndsTheOthers()
    {
        using var thisDevice = await SignedInAsync(_manager.Email);
        using var otherDevice = await SignedInAsync(_manager.Email);

        var change = await thisDevice.PostAsJsonAsync("/api/auth/password", new { currentPassword = Password, newPassword = "a-brand-new-password" });

        Assert.Equal(HttpStatusCode.NoContent, change.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await thisDevice.GetAsync("/api/dynamics/status")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await otherDevice.GetAsync("/api/dynamics/status")).StatusCode);
    }

    [RequiresDockerFact]
    public async Task ChangingOwnPassword_ExplainsWhatIsWrong()
    {
        using var client = await SignedInAsync(_manager.Email);

        var wrong = await client.PostAsJsonAsync("/api/auth/password", new { currentPassword = "wrong", newPassword = "a-brand-new-password" });
        var weak = await client.PostAsJsonAsync("/api/auth/password", new { currentPassword = Password, newPassword = "short" });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, wrong.StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, weak.StatusCode);
    }

    // ---------------------------------------------------------------- users
    [RequiresDockerFact]
    public async Task CreatingAUser_ReturnsATemporaryPasswordThatWorks()
    {
        using var admin = await SignedInAsync(_admin.Email);

        var created = await admin.PostAsJsonAsync("/api/admin/users", new { email = "New.Person@Shop.ua", role = "PricingManager" });

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var body = await created.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("new.person@shop.ua", body.GetProperty("email").GetString());
        using var person = await SignedInAsync("new.person@shop.ua", body.GetProperty("temporaryPassword").GetString()!);
        Assert.Equal(HttpStatusCode.OK, (await person.GetAsync("/api/dynamics/status")).StatusCode);

        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync("/api/admin/users", new { email = "new.person@shop.ua", role = "PricingManager" })).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await admin.PostAsJsonAsync("/api/admin/users", new { email = "nonsense", role = "PricingManager" })).StatusCode);
    }

    [RequiresDockerFact]
    public async Task MissingFields_AreRefused_NeverDefaultedToSomethingDangerous()
    {
        using var admin = await SignedInAsync(_admin.Email);

        // without the required marker these would mean "role 0 = Administrator" and "isActive = false"
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/admin/users", new { email = "x@shop.ua" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync($"/api/admin/users/{_manager.Id}/role", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync($"/api/admin/users/{_manager.Id}/active", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync($"/api/admin/products/{Guid.NewGuid()}/rules", new { maxPrice = 140m })).StatusCode);
    }

    [RequiresDockerFact]
    public async Task AdministratorsCannotChangeThemselves_AndUserListShowsEveryone()
    {
        using var admin = await SignedInAsync(_admin.Email);

        Assert.Equal(HttpStatusCode.Conflict, (await admin.PutAsJsonAsync($"/api/admin/users/{_admin.Id}/role", new { role = "PricingManager" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PutAsJsonAsync($"/api/admin/users/{_admin.Id}/active", new { isActive = false })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsync($"/api/admin/users/{_admin.Id}/reset-password", null)).StatusCode);

        var users = (await admin.GetFromJsonAsync<JsonElement[]>("/api/admin/users"))!;
        Assert.Equal(new[] { _admin.Email, _manager.Email }, users.Select(u => u.GetProperty("email").GetString()));
        Assert.DoesNotContain("asswordHash", string.Join("", users.Select(u => u.ToString())));
    }

    // ---------------------------------------------------------------- product rules
    [RequiresDockerFact]
    public async Task EmergencyDeficit_WidensTheCorridor_IsRecordedInTheHistory_AndMustBeSentExplicitly()
    {
        var product = await AddProductAsync();
        using var admin = await SignedInAsync(_admin.Email);

        var saved = await admin.PutAsJsonAsync($"/api/admin/products/{product.Id}/rules", RulesBody(maxPrice: 105m, deficit: true, ceiling: 1.2m));

        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var body = await saved.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(120m, body.GetProperty("allowedUpper").GetDecimal());   // +20 %, under the ceiling 126 (not MaxPrice 105)

        var detail = await admin.GetFromJsonAsync<JsonElement>($"/api/products/{product.Id}");
        Assert.True(detail.GetProperty("isEmergencyDeficit").GetBoolean());
        Assert.Equal(1.2m, detail.GetProperty("emergencyCeilingMultiplier").GetDecimal());

        var change = Assert.Single((await admin.GetFromJsonAsync<JsonElement[]>($"/api/products/{product.Id}/rule-changes"))!);
        Assert.False(change.GetProperty("before").GetProperty("isEmergencyDeficit").GetBoolean());
        Assert.True(change.GetProperty("after").GetProperty("isEmergencyDeficit").GetBoolean());

        // leaving the flag out must not silently switch an emergency off
        var missing = await admin.PutAsJsonAsync($"/api/admin/products/{product.Id}/rules", new
        {
            cost = 60m, minPrice = 80m, maxPrice = 105m, minMarginThreshold = 0.15m, maxPriceChangePercent = 0.10m, isActive = true,
            emergencyCeilingMultiplier = 1.2m, expectedRulesVersion = 2,
        });
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);

        var outOfRange = await admin.PutAsJsonAsync($"/api/admin/products/{product.Id}/rules", RulesBody(version: 2, deficit: true, ceiling: 4m));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, outOfRange.StatusCode);
        Assert.Contains("EmergencyCeilingOutOfRange", await outOfRange.Content.ReadAsStringAsync());
    }

    [RequiresDockerFact]
    public async Task SavingRules_AppliesThem_ReportsTheCorridor_AndTheHistoryNamesTheAdministrator()
    {
        var product = await AddProductAsync();
        using var admin = await SignedInAsync(_admin.Email);
        using var manager = await SignedInAsync(_manager.Email);

        var saved = await admin.PutAsJsonAsync($"/api/admin/products/{product.Id}/rules", RulesBody());

        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var body = await saved.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal((2, true, 90m, 110m), (body.GetProperty("rulesVersion").GetInt32(), body.GetProperty("changed").GetBoolean(),
            body.GetProperty("allowedLower").GetDecimal(), body.GetProperty("allowedUpper").GetDecimal()));

        var history = await manager.GetFromJsonAsync<JsonElement[]>($"/api/products/{product.Id}/rule-changes");   // managers may read why rules changed
        var change = Assert.Single(history!);
        Assert.Equal(_admin.Email, change.GetProperty("userEmail").GetString());
        Assert.Equal(140m, change.GetProperty("after").GetProperty("maxPrice").GetDecimal());
        Assert.Equal(130m, change.GetProperty("before").GetProperty("maxPrice").GetDecimal());
    }

    [RequiresDockerFact]
    public async Task SavingRules_RefusesInvalidStaleAndContradictoryOnes_AndChangesNothing()
    {
        var product = await AddProductAsync();
        using var admin = await SignedInAsync(_admin.Email);

        var invalid = await admin.PutAsJsonAsync($"/api/admin/products/{product.Id}/rules", RulesBody(maxPrice: 70m));
        var stale = await admin.PutAsJsonAsync($"/api/admin/products/{product.Id}/rules", RulesBody(version: 9));
        var contradictory = await admin.PutAsJsonAsync($"/api/admin/products/{product.Id}/rules", RulesBody(cost: 95m));
        var missing = await admin.PutAsJsonAsync($"/api/admin/products/{Guid.NewGuid()}/rules", RulesBody());

        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
        Assert.Contains("MaxPriceBelowMinPrice", (await invalid.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("violations").ToString());
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, contradictory.StatusCode);
        Assert.Contains("confirmInfeasible", (await contradictory.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("reason").GetString());
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        await using var verify = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(_ctx.Database.GetConnectionString()!).Options);
        Assert.Equal(1, (await verify.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).RulesVersion);

        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"/api/admin/products/{product.Id}/rules", RulesBody(cost: 95m, confirm: true))).StatusCode);
    }

    [RequiresDockerFact]
    public async Task TheCatalog_IsPagedAndFiltered()
    {
        await AddProductAsync();
        var second = await AddProductAsync();
        await _ctx.Products.Where(p => p.Id == second.Id).ExecuteUpdateAsync(s => s.SetProperty(p => p.IsActive, false));
        using var admin = await SignedInAsync(_admin.Email);

        var all = await admin.GetFromJsonAsync<JsonElement>("/api/admin/products");
        var inactive = await admin.GetFromJsonAsync<JsonElement>("/api/admin/products?activity=Inactive");

        Assert.Equal(2, all.GetProperty("total").GetInt32());
        Assert.Equal(second.Id, inactive.GetProperty("items")[0].GetProperty("id").GetGuid());
    }
}

/// <summary>The server-rendered admin and account pages over HTTP.</summary>
[Collection(DatabaseCollection.Name)]
public partial class AdministrationPageTests(DatabaseFixture db) : IAsyncLifetime
{
    private const string Password = "S3cret-test-password!";

    private AppDbContext _ctx = null!;
    private WebAppFactory _factory = null!;

    public async Task InitializeAsync()
    {
        _ctx = await db.CreateIsolatedOwnerContextAsync();
        _ctx.Users.AddRange(
            new User { Id = Guid.NewGuid(), Email = "admin@test.local", Role = UserRole.Administrator, PasswordHash = UserAuthenticator.Hash(Password) },
            new User { Id = Guid.NewGuid(), Email = "manager@test.local", Role = UserRole.PricingManager, PasswordHash = UserAuthenticator.Hash(Password) });
        var product = SyncData.Product(externalId: null);
        product.Name = "Кросівки Test";
        _ctx.Products.Add(product);
        await _ctx.SaveChangesAsync();
        _factory = new WebAppFactory(_ctx.Database.GetConnectionString()!, useTestAuth: false);
    }

    public async Task DisposeAsync()
    {
        await _factory.DisposeAsync();
        await _ctx.DisposeAsync();
    }

    private HttpClient NewClient() => _factory.CreateClient(new WebApplicationFactoryClientOptions
    {
        AllowAutoRedirect = false, HandleCookies = true, BaseAddress = new Uri("https://localhost"),
    });

    private async Task<HttpClient> SignedInAsync(string email)
    {
        var client = NewClient();
        (await client.PostAsJsonAsync("/api/auth/login", new { email, password = Password })).EnsureSuccessStatusCode();
        return client;
    }

    [System.Text.RegularExpressions.GeneratedRegex("""<input[^>]*name="(?<name>[^"]+)"[^>]*value="(?<value>[^"]*)"[^>]*>""", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex HiddenInputs();

    /// <summary>The last form's hidden fields: the header's logout form comes first and has its own antiforgery token.</summary>
    private static Dictionary<string, string> HiddenFields(string html) =>
        HiddenInputs().Matches(html)
            .Where(m => m.Value.Contains("type=\"hidden\"", StringComparison.OrdinalIgnoreCase))
            .GroupBy(m => m.Groups["name"].Value)
            .ToDictionary(g => g.Key, g => WebUtility.HtmlDecode(g.Last().Groups["value"].Value));

    private static async Task<HttpResponseMessage> SubmitPasswordFormAsync(HttpClient client, string current, string next, string repeat)
    {
        var form = HiddenFields(await client.GetStringAsync("/account/password"));
        form["Input.Current"] = current;
        form["Input.New"] = next;
        form["Input.Repeat"] = repeat;
        return await client.PostAsync("/account/password", new FormUrlEncodedContent(form));
    }

    [RequiresDockerFact]
    public async Task AdminPages_RenderForAdministrators_WithTheCatalogAndTheUsers()
    {
        using var admin = await SignedInAsync("admin@test.local");

        var products = await admin.GetStringAsync("/admin/products");
        var users = await admin.GetStringAsync("/admin/users");

        Assert.Contains("Кросівки Test", products);
        Assert.Contains("Select a product in the list", products);
        Assert.Contains("manager@test.local", users);
        Assert.Contains(">you</span>", users);
    }

    [RequiresDockerFact]
    public async Task TheNavigation_OffersAdministrationToAdministratorsOnly()
    {
        using var admin = await SignedInAsync("admin@test.local");
        using var manager = await SignedInAsync("manager@test.local");

        Assert.Contains("href=\"/admin/users\"", await admin.GetStringAsync("/"));
        var managerPage = await manager.GetStringAsync("/");
        Assert.DoesNotContain("/admin/", managerPage);
        Assert.DoesNotContain("/hangfire", managerPage);
        Assert.Contains("/account/password", managerPage);
    }

    [RequiresDockerFact]
    public async Task TheAccountPage_NeedsASession()
    {
        using var anonymous = NewClient();

        var response = await anonymous.GetAsync("/account/password");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains("/login", response.Headers.Location!.OriginalString);
    }

    [RequiresDockerFact]
    public async Task ChangingThePassword_OnThePage_KeepsTheUserSignedIn_AndConfirms()
    {
        using var client = await SignedInAsync("manager@test.local");

        var response = await SubmitPasswordFormAsync(client, Password, "a-brand-new-password", "a-brand-new-password");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains("Password changed.", await client.GetStringAsync(response.Headers.Location!.OriginalString));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/dynamics/status")).StatusCode);   // the fresh cookie works
    }

    [RequiresDockerFact]
    public async Task ThePasswordPage_ExplainsMistakes()
    {
        using var client = await SignedInAsync("manager@test.local");

        var wrong = await (await SubmitPasswordFormAsync(client, "wrong", "a-brand-new-password", "a-brand-new-password")).Content.ReadAsStringAsync();
        var mismatch = await (await SubmitPasswordFormAsync(client, Password, "a-brand-new-password", "something-different")).Content.ReadAsStringAsync();
        var weak = await (await SubmitPasswordFormAsync(client, Password, "short", "short")).Content.ReadAsStringAsync();

        Assert.Contains("The current password is incorrect.", wrong);
        Assert.Contains("The passwords do not match.", mismatch);
        Assert.Contains("at least 12 characters", weak);
    }
}
