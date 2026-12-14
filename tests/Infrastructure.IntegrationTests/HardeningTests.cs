using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using PricePred.Domain.Entities;
using PricePred.Domain.Enums;
using PricePred.Infrastructure.Identity;

namespace PricePred.Infrastructure.IntegrationTests;

/// <summary>Brute-force throttling, a persistent Data Protection key ring, and DB-backed session revalidation.</summary>
[Collection(DatabaseCollection.Name)]
public class HardeningTests(DatabaseFixture db)
{
    private static WebApplicationFactoryClientOptions Https() =>
        new() { AllowAutoRedirect = false, HandleCookies = true, BaseAddress = new Uri("https://localhost") };

    // ---------------------------------------------------------------- login throttling
    [RequiresDockerFact]
    public async Task TooManyLoginAttempts_AreAnsweredWith429_ForTheJsonApi()
    {
        await using var factory = new WebAppFactory(db.AppConnectionString, useTestAuth: false,
            new Dictionary<string, string> { ["Auth:LoginAttemptsPerMinute"] = "3" });
        using var client = factory.CreateClient(Https());

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 5; i++)
            statuses.Add((await client.PostAsJsonAsync("/api/auth/login", new { email = "nobody@test.local", password = "x" })).StatusCode);

        Assert.Equal(new[] { 401, 401, 401, 429, 429 }, statuses.Select(s => (int)s));
    }

    [RequiresDockerFact]
    public async Task TheBrowserLoginFormIsThrottledToo_ButTheLoginPageItselfIsNot()
    {
        await using var factory = new WebAppFactory(db.AppConnectionString, useTestAuth: false,
            new Dictionary<string, string> { ["Auth:LoginAttemptsPerMinute"] = "2" });
        using var client = factory.CreateClient(Https());

        var form = new FormUrlEncodedContent(new Dictionary<string, string> { ["_handler"] = "login" });
        var results = new List<HttpStatusCode>();
        for (var i = 0; i < 4; i++) results.Add((await client.PostAsync("/login", form)).StatusCode);

        Assert.Equal(HttpStatusCode.TooManyRequests, results[3]);
        Assert.Equal(HttpStatusCode.TooManyRequests, results[2]);
        for (var i = 0; i < 10; i++)
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/login")).StatusCode);   // viewing the page is never limited
    }

    [RequiresDockerFact]
    public async Task OnlyLoginRoutesAreThrottled_OtherApiCallsAreNot()
    {
        await using var factory = new WebAppFactory(db.AppConnectionString, useTestAuth: false,
            new Dictionary<string, string> { ["Auth:LoginAttemptsPerMinute"] = "1" });
        using var client = factory.CreateClient(Https());

        for (var i = 0; i < 6; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync($"/api/products/{Guid.NewGuid()}/recommendation")).StatusCode);   // 401, never 429
    }

    // ---------------------------------------------------------------- data protection keys
    [RequiresDockerFact]
    public async Task WhenAKeysPathIsConfigured_TheDataProtectionKeyRingIsPersistedThere()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            await using (var factory = new WebAppFactory(db.AppConnectionString, useTestAuth: false,
                             new Dictionary<string, string> { ["DataProtection:KeysPath"] = dir }))
            {
                using var client = factory.CreateClient(Https());
                (await client.GetAsync("/login")).EnsureSuccessStatusCode();   // issues an antiforgery token => needs a key
            }

            var keys = Directory.GetFiles(dir, "key-*.xml");
            Assert.NotEmpty(keys);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [RequiresDockerFact]
    public async Task ASecondInstanceSharingTheKeyRing_AcceptsTheFirstInstancesAuthCookie()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        const string email = "keyring@test.local";
        const string password = "S3cret-test-password!";
        await using (var ctx = db.AppContext())
        {
            ctx.Users.Add(new User { Id = Guid.NewGuid(), Email = email, Role = UserRole.PricingManager, PasswordHash = UserAuthenticator.Hash(password) });
            await ctx.SaveChangesAsync();
        }
        var settings = new Dictionary<string, string> { ["DataProtection:KeysPath"] = dir };
        try
        {
            string cookie;
            await using (var first = new WebAppFactory(db.AppConnectionString, useTestAuth: false, settings))
            {
                using var client = first.CreateClient(Https());
                var login = await client.PostAsJsonAsync("/api/auth/login", new { email, password });
                login.EnsureSuccessStatusCode();
                cookie = login.Headers.GetValues("Set-Cookie").First(c => c.StartsWith("pricepred.auth=", StringComparison.Ordinal)).Split(';')[0];
            }

            // "the container was re-created": a brand new app instance reads the same persisted key ring
            await using var second = new WebAppFactory(db.AppConnectionString, useTestAuth: false, settings);
            using var client2 = second.CreateClient(Https());
            client2.DefaultRequestHeaders.Add("Cookie", cookie);

            var response = await client2.GetAsync($"/api/products/{Guid.NewGuid()}/recommendation");

            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);   // authenticated (404 for an unknown product), not 401
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    // (No negative test for "no keys path": on a developer account ASP.NET persists keys to the user profile by default, so two
    //  instances share them there. The loss of keys only happens in a container without a home directory, which is what the
    //  compose volume and the two tests above are for.)

    // ---------------------------------------------------------------- revalidation against the database
    [RequiresDockerFact]
    public async Task IsStillValid_FollowsTheUsersRowInTheDatabase()
    {
        await using var ctx = await db.CreateIsolatedOwnerContextAsync();
        var user = new User { Id = Guid.NewGuid(), Email = "reval@test.local", Role = UserRole.PricingManager, PasswordHash = "x" };
        ctx.Users.Add(user);
        await ctx.SaveChangesAsync();
        var auth = new UserAuthenticator(ctx, new LoginLockoutOptions(), TimeProvider.System);
        var stamp = user.SecurityStamp;

        Assert.True(await auth.IsStillValidAsync(user.Id, UserRole.PricingManager, stamp));
        Assert.False(await auth.IsStillValidAsync(user.Id, UserRole.Administrator, stamp));     // role changed
        Assert.False(await auth.IsStillValidAsync(user.Id, UserRole.PricingManager, Guid.NewGuid()));   // password changed since
        Assert.False(await auth.IsStillValidAsync(Guid.NewGuid(), UserRole.PricingManager, stamp));   // unknown user

        user.IsActive = false;
        await ctx.SaveChangesAsync();
        Assert.False(await auth.IsStillValidAsync(user.Id, UserRole.PricingManager, stamp));    // deactivated
    }
}
