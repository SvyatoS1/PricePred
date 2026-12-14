using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using PricePred.Application.Common.Interfaces;
using PricePred.Domain.Entities;
using PricePred.Domain.Enums;
using PricePred.Infrastructure.Identity;
using PricePred.Infrastructure.Jobs;

namespace PricePred.Infrastructure.IntegrationTests;

/// <summary>Account lockout against the real Users table.</summary>
[Collection(DatabaseCollection.Name)]
public class LoginLockoutTests(DatabaseFixture db)
{
    private const string Password = "S3cret-test-password!";

    private sealed class ManualTime(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now = start;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly ManualTime _time = new(DateTimeOffset.UtcNow);
    private readonly LoginLockoutOptions _options = new() { MaxFailedLogins = 5, LockoutDuration = TimeSpan.FromMinutes(15) };

    private async Task<string> UserAsync()
    {
        var email = $"{Guid.NewGuid():N}@test.local";
        await using var ctx = db.AppContext();
        ctx.Users.Add(new User { Id = Guid.NewGuid(), Email = email, Role = UserRole.PricingManager, PasswordHash = UserAuthenticator.Hash(Password) });
        await ctx.SaveChangesAsync();
        return email;
    }

    private async Task<LoginResult> SignInAsync(string email, string password)
    {
        await using var ctx = db.AppContext();
        return await new UserAuthenticator(ctx, _options, _time).ValidateCredentialsAsync(email, password);
    }

    private async Task<User> StoredAsync(string email)
    {
        await using var ctx = db.AppContext();
        return await ctx.Users.AsNoTracking().SingleAsync(u => u.Email == email);
    }

    [RequiresDockerFact]
    public async Task TheLastAllowedWrongPassword_LocksTheAccount_AndSaysUntilWhen()
    {
        var email = await UserAsync();

        for (var i = 0; i < 4; i++) Assert.Equal(LoginOutcome.InvalidCredentials, (await SignInAsync(email, "wrong")).Outcome);
        var fifth = await SignInAsync(email, "wrong");

        Assert.Equal(LoginOutcome.LockedOut, fifth.Outcome);
        Assert.Equal(_time.Now.UtcDateTime.AddMinutes(15), fifth.LockedUntil!.Value, TimeSpan.FromSeconds(1));
        Assert.Equal(0, (await StoredAsync(email)).FailedLoginCount);   // counting starts again after the lockout
    }

    [RequiresDockerFact]
    public async Task WhileLocked_EvenTheRightPasswordIsRefused_AndTheLockIsNotExtended()
    {
        var email = await UserAsync();
        for (var i = 0; i < 5; i++) await SignInAsync(email, "wrong");
        var lockedUntil = (await StoredAsync(email)).LockoutEndsAt;

        _time.Now = _time.Now.AddMinutes(5);
        var right = await SignInAsync(email, Password);
        var wrong = await SignInAsync(email, "wrong");

        Assert.Equal((LoginOutcome.LockedOut, LoginOutcome.LockedOut), (right.Outcome, wrong.Outcome));
        Assert.Null(right.User);
        Assert.Equal(lockedUntil, (await StoredAsync(email)).LockoutEndsAt);
    }

    [RequiresDockerFact]
    public async Task OnceTheLockoutIsOver_TheRightPasswordWorks_AndClearsEverything()
    {
        var email = await UserAsync();
        for (var i = 0; i < 5; i++) await SignInAsync(email, "wrong");

        _time.Now = _time.Now.AddMinutes(16);
        var result = await SignInAsync(email, Password);

        Assert.Equal(LoginOutcome.Succeeded, result.Outcome);
        Assert.Equal(email, result.User!.Email);
        var stored = await StoredAsync(email);
        Assert.Equal((0, (DateTime?)null), (stored.FailedLoginCount, stored.LockoutEndsAt));
    }

    [RequiresDockerFact]
    public async Task ASuccessfulSignIn_ResetsTheCount_SoOnlyWrongPasswordsInARowCount()
    {
        var email = await UserAsync();
        for (var i = 0; i < 4; i++) await SignInAsync(email, "wrong");
        Assert.Equal(LoginOutcome.Succeeded, (await SignInAsync(email, Password)).Outcome);

        for (var i = 0; i < 4; i++) Assert.Equal(LoginOutcome.InvalidCredentials, (await SignInAsync(email, "wrong")).Outcome);
    }

    [RequiresDockerFact]
    public async Task ParallelGuesses_CannotSlipUnderTheLimit()
    {
        var email = await UserAsync();

        var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => SignInAsync(email, "wrong")));

        // 12 guesses with a limit of 5: at least two lockouts were reached, and the account is locked now
        Assert.Contains(results, r => r.Outcome == LoginOutcome.LockedOut);
        Assert.Equal(LoginOutcome.LockedOut, (await SignInAsync(email, Password)).Outcome);
    }

    [RequiresDockerFact]
    public async Task UnknownEmails_AreSimplyInvalid()
    {
        for (var i = 0; i < 6; i++)
            Assert.Equal(LoginOutcome.InvalidCredentials, (await SignInAsync("nobody-" + Guid.NewGuid() + "@test.local", "x")).Outcome);
    }

    [RequiresDockerFact]
    public async Task TheApi_AnswersALockedAccountWith429AndRetryAfter()
    {
        var email = await UserAsync();
        await using var factory = new WebAppFactory(db.AppConnectionString, useTestAuth: false,
            settings: new Dictionary<string, string> { ["Auth:MaxFailedLogins"] = "2" });
        using var client = factory.CreateClient();

        var first = await client.PostAsJsonAsync("/api/auth/login", new { email, password = "wrong" });
        var second = await client.PostAsJsonAsync("/api/auth/login", new { email, password = "wrong" });
        var right = await client.PostAsJsonAsync("/api/auth/login", new { email, password = Password });

        Assert.Equal(HttpStatusCode.Unauthorized, first.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, second.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, right.StatusCode);
        Assert.InRange(right.Headers.RetryAfter!.Delta!.Value.TotalMinutes, 14, 15.01);
        Assert.Contains("Too many failed sign-in attempts", (await right.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("reason").GetString());
    }
}

/// <summary>Secure-by-default authorization and the administrators' job endpoints.</summary>
[Collection(DatabaseCollection.Name)]
public class AuthorizationTests(DatabaseFixture db)
{
    [RequiresDockerFact]
    public async Task OnlyTheDeliberatelyPublicEndpoints_AllowAnonymousAccess()
    {
        await using var factory = new WebAppFactory(db.AppConnectionString, useTestAuth: false);
        using var _ = factory.CreateClient();   // builds the app and its endpoints

        var anonymous = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Where(e => e.Metadata.GetMetadata<IAllowAnonymous>() is not null)
            .Select(e => e.RoutePattern.RawText!.TrimStart('/'))
            .ToHashSet();

        // Everything else (every page, API route, the SignalR hubs and the Blazor circuit) falls under the fallback policy,
        // which lets through only Blazor's client script and start-up list (see AnUnannotatedRoute_IsClosedByDefault...).
        Assert.Equal(new HashSet<string> { "login", "Error", "api/auth/login", "auth/logout", "health" }, anonymous);
    }

    [RequiresDockerFact]
    public async Task AnUnannotatedRoute_IsClosedByDefault_AndTheErrorPageIsOpen()
    {
        await using var factory = new WebAppFactory(db.AppConnectionString, useTestAuth: false);
        using var client = factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/dynamics/status")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/recommendations/pending")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health")).StatusCode);
        // the login page needs Blazor's script and start-up list; the circuit itself stays closed
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/_framework/blazor.web.js")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/_blazor/initializers")).StatusCode);
        Assert.NotEqual(HttpStatusCode.OK, (await client.PostAsync("/_blazor/negotiate?negotiateVersion=1", null)).StatusCode);
        Assert.NotEqual(HttpStatusCode.OK, (await client.PostAsync("/_framework/blazor.web.js", null)).StatusCode);
        var error = await client.GetAsync("/Error");
        Assert.Equal(HttpStatusCode.OK, error.StatusCode);
        Assert.Contains("An error occurred", await error.Content.ReadAsStringAsync());
    }

    [RequiresDockerFact]
    public async Task JobEndpoints_AreForAdministratorsOnly()
    {
        await using var factory = new WebAppFactory(db.AppConnectionString);
        using var anonymous = factory.CreateClient();
        using var manager = factory.CreateClientFor(Guid.NewGuid(), "PricingManager");

        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsync("/api/admin/jobs/recalculate", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await manager.PostAsync("/api/admin/jobs/recalculate", null)).StatusCode);
    }

    [RequiresDockerFact]
    public async Task JobEndpoints_WithoutABackgroundJobServer_SaySo()
    {
        await using var factory = new WebAppFactory(db.AppConnectionString);   // Hangfire is disabled in tests
        using var admin = factory.CreateClientFor(Guid.NewGuid(), "Administrator");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await admin.PostAsync("/api/admin/jobs/recalculate", null)).StatusCode);
    }

    [RequiresDockerFact]
    public async Task JobEndpoints_QueueTheRequestedJob()
    {
        var jobs = Substitute.For<IBackgroundJobClient>();
        jobs.Create(Arg.Any<Job>(), Arg.Any<IState>()).Returns("42");
        await using var factory = new WebAppFactory(db.AppConnectionString, services: s => s.AddSingleton(jobs));
        using var admin = factory.CreateClientFor(Guid.NewGuid(), "Administrator");

        var recalc = await admin.PostAsync("/api/admin/jobs/recalculate", null);
        var import = await admin.PostAsync("/api/admin/jobs/dynamics-import", null);
        var push = await admin.PostAsync("/api/admin/jobs/dynamics-push", null);

        Assert.All(new[] { recalc, import, push }, r => Assert.Equal(HttpStatusCode.Accepted, r.StatusCode));
        Assert.Equal("42", (await recalc.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("jobId").GetString());
        jobs.Received(1).Create(Arg.Is<Job>(j => j.Type == typeof(PriceRecalculationJob)), Arg.Any<IState>());
        jobs.Received(1).Create(Arg.Is<Job>(j => j.Type == typeof(DynamicsPriceImportJob)), Arg.Any<IState>());
        jobs.Received(1).Create(Arg.Is<Job>(j => j.Type == typeof(DynamicsPushJob)), Arg.Any<IState>());
    }
}
