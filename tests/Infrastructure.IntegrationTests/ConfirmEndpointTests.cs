using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PricePred.Domain.Entities;
using PricePred.Domain.Enums;
using PricePred.Infrastructure.Persistence.Repositories;

namespace PricePred.Infrastructure.IntegrationTests;

/// <summary>
/// HTTP-level tests of the recommendation lifecycle: the real controllers and pipeline over a real TimescaleDB.
/// Invariant under test: the server confirms the product's CURRENT pending recommendation, and a client-supplied
/// recommendationId is only a concurrency check.
/// </summary>
[Collection(DatabaseCollection.Name)]
public class ConfirmEndpointTests(DatabaseFixture db) : IAsyncLifetime
{
    private WebAppFactory _factory = null!;
    private HttpClient _client = null!;
    private Guid _userId;

    public async Task InitializeAsync()
    {
        _factory = new WebAppFactory(db.AppConnectionString);
        await using var ctx = db.AppContext();
        var user = new User { Id = Guid.NewGuid(), Email = $"{Guid.NewGuid():N}@test.local", PasswordHash = "x", Role = UserRole.PricingManager };
        ctx.Users.Add(user);
        await ctx.SaveChangesAsync();
        _userId = user.Id;
        _client = _factory.CreateClientFor(_userId);
    }

    public Task DisposeAsync()
    {
        _client.Dispose();
        return _factory.DisposeAsync().AsTask();
    }

    private async Task<Product> AddProductAsync(decimal current = 100m)
    {
        await using var ctx = db.AppContext();
        var product = new Product
        {
            Id = Guid.NewGuid(), Name = "p", Category = "toys", Cost = 60m, MinPrice = 80m, MaxPrice = 130m,
            CurrentPrice = current, MinMarginThreshold = 0.15m, MaxPriceChangePercent = 0.10m,
        };
        ctx.Products.Add(product);
        await ctx.SaveChangesAsync();
        return product;
    }

    private async Task<PriceRecommendation> RecommendAsync(Guid productId, decimal price, RecommendationStatus status = RecommendationStatus.PendingReview)
    {
        var rec = new PriceRecommendation
        {
            Id = Guid.NewGuid(), ProductId = productId, RecommendedPrice = price, PredictedDemand = 4f, ElasticityCoefficient = -1m,
            ModelVersion = "rf-v1-test", Status = status, CreatedAt = DateTime.UtcNow, ConstraintBound = PriceBound.Upper,
            ShapValuesJson = """{"shap":{"price":0.2},"constraint":{"isBinding":true,"bound":"upper"}}""",
        };
        await using var ctx = db.AppContext();
        await new PriceRecommendationRepository(ctx).SaveRangeAsync(new[] { rec }); // supersedes any earlier pending one
        return rec;
    }

    private static string ConfirmUrl(Guid productId) => $"/api/products/{productId}/recommendation/confirm";

    private static async Task<string?> ReasonAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("reason").GetString();

    // ---- 4. confirm with only productId ----
    [RequiresDockerFact]
    public async Task Confirm_WithOnlyProductId_ConfirmsTheCurrentPendingRecommendation()
    {
        var product = await AddProductAsync();
        var rec = await RecommendAsync(product.Id, 105m);

        var response = await _client.PostAsync(ConfirmUrl(product.Id), content: null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(rec.Id, body.GetProperty("recommendationId").GetGuid());
        Assert.Equal(105m, body.GetProperty("newPrice").GetDecimal());

        await using var verify = db.AppContext();
        var stored = await verify.PriceRecommendations.AsNoTracking().SingleAsync(r => r.Id == rec.Id);
        Assert.Equal(RecommendationStatus.Confirmed, stored.Status);
        Assert.Equal(_userId, stored.DecidedByUserId);
        Assert.Equal(105m, (await verify.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).CurrentPrice);
        var audit = await verify.AuditLog.AsNoTracking().SingleAsync(a => a.ProductId == product.Id);
        Assert.Equal((100m, 105m, _userId), (audit.OldPrice, audit.NewPrice, audit.UserId));
    }

    // ---- 5. matching recommendationId ----
    [RequiresDockerFact]
    public async Task Confirm_WithMatchingRecommendationId_Succeeds()
    {
        var product = await AddProductAsync();
        var rec = await RecommendAsync(product.Id, 105m);

        var response = await _client.PostAsJsonAsync(ConfirmUrl(product.Id), new { recommendationId = rec.Id });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    // ---- 6. stale recommendationId ----
    [RequiresDockerFact]
    public async Task Confirm_WithStaleRecommendationId_Returns409AndConfirmsNothing()
    {
        var product = await AddProductAsync();
        var current = await RecommendAsync(product.Id, 105m);

        var response = await _client.PostAsJsonAsync(ConfirmUrl(product.Id), new { recommendationId = Guid.NewGuid() });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("Recommendation was superseded by a newer run. Refresh and retry.", await ReasonAsync(response));
        await using var verify = db.AppContext();
        Assert.Equal(RecommendationStatus.PendingReview, (await verify.PriceRecommendations.AsNoTracking().SingleAsync(r => r.Id == current.Id)).Status);
        Assert.Equal(100m, (await verify.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).CurrentPrice);
        Assert.Empty(await verify.AuditLog.Where(a => a.ProductId == product.Id).ToListAsync());
    }

    // ---- 7. superseded while the client held the old id ----
    [RequiresDockerFact]
    public async Task Confirm_AfterTheRecommendationWasSuperseded_Returns409ForTheStaleId_AndNeverConfirmsTheOldRow()
    {
        var product = await AddProductAsync();
        var shownToManager = await RecommendAsync(product.Id, 105m);
        var newer = await RecommendAsync(product.Id, 107m); // the nightly run supersedes it

        var stale = await _client.PostAsJsonAsync(ConfirmUrl(product.Id), new { recommendationId = shownToManager.Id });

        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        await using (var verify = db.AppContext())
        {
            var old = await verify.PriceRecommendations.AsNoTracking().SingleAsync(r => r.Id == shownToManager.Id);
            Assert.Equal(RecommendationStatus.Superseded, old.Status); // still superseded, not confirmed
            Assert.Equal(100m, (await verify.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).CurrentPrice);
        }

        // The invariant: with no id (or the right one) the server confirms the CURRENT recommendation, 107, not 105.
        var retry = await _client.PostAsJsonAsync(ConfirmUrl(product.Id), new { recommendationId = newer.Id });
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        await using var after = db.AppContext();
        Assert.Equal(107m, (await after.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).CurrentPrice);
    }

    // ---- 8. nothing pending ----
    [RequiresDockerFact]
    public async Task Confirm_WhenNoPendingRecommendationExists_Returns404()
    {
        var product = await AddProductAsync();

        var response = await _client.PostAsync(ConfirmUrl(product.Id), content: null);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("No pending recommendation exists for this product.", await ReasonAsync(response));
    }

    [RequiresDockerFact]
    public async Task Confirm_UnknownProduct_Returns404()
    {
        var response = await _client.PostAsync(ConfirmUrl(Guid.NewGuid()), content: null);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [RequiresDockerFact]
    public async Task Confirm_TwiceInARow_SecondCallIs404BecauseNothingIsPendingAnymore()
    {
        var product = await AddProductAsync();
        await RecommendAsync(product.Id, 105m);

        var first = await _client.PostAsync(ConfirmUrl(product.Id), content: null);
        var second = await _client.PostAsync(ConfirmUrl(product.Id), content: null);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, second.StatusCode);
        await using var verify = db.AppContext();
        Assert.Single(await verify.AuditLog.Where(a => a.ProductId == product.Id).ToListAsync()); // exactly one price change recorded
    }

    [RequiresDockerFact]
    public async Task Confirm_PriceNoLongerSatisfiesTheGuardrails_Returns409AndPersistsNothing()
    {
        var product = await AddProductAsync(current: 100m);
        await RecommendAsync(product.Id, 105m);
        await using (var ctx = db.AppContext()) // Dynamics sync moved the price after the recommendation was made
            await ctx.Database.ExecuteSqlInterpolatedAsync($"""UPDATE "Products" SET "CurrentPrice" = 90 WHERE "Id" = {product.Id}""");

        var response = await _client.PostAsync(ConfirmUrl(product.Id), content: null);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        await using var verify = db.AppContext();
        Assert.Equal(90m, (await verify.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).CurrentPrice);
        Assert.Empty(await verify.AuditLog.Where(a => a.ProductId == product.Id).ToListAsync());
    }

    [RequiresDockerFact]
    public async Task Confirm_ConcurrentRequestsForTheSameProduct_OnlyOneSucceeds()
    {
        var product = await AddProductAsync();
        await RecommendAsync(product.Id, 105m);

        var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => _client.PostAsync(ConfirmUrl(product.Id), content: null)));

        Assert.Equal(1, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.All(responses.Where(r => r.StatusCode != HttpStatusCode.OK),
            r => Assert.True(r.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Conflict));
        await using var verify = db.AppContext();
        Assert.Single(await verify.AuditLog.Where(a => a.ProductId == product.Id).ToListAsync());
    }

    // ---- 9. history stays queryable ----
    [RequiresDockerFact]
    public async Task History_ReturnsSupersededRecommendationsAlongsideTheCurrentOne()
    {
        var product = await AddProductAsync();
        var first = await RecommendAsync(product.Id, 105m);
        var second = await RecommendAsync(product.Id, 107m);

        var response = await _client.GetAsync($"/api/products/{product.Id}/recommendations");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var history = (await response.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray().ToList();
        Assert.Equal(new[] { second.Id, first.Id }, history.Select(h => h.GetProperty("id").GetGuid()));
        Assert.Equal(new[] { "PendingReview", "Superseded" }, history.Select(h => h.GetProperty("status").GetString()));
    }

    [RequiresDockerFact]
    public async Task GetCurrent_ReturnsOnlyTheNewestPending_WithItsIdAndExplanation()
    {
        var product = await AddProductAsync();
        await RecommendAsync(product.Id, 105m);
        var newest = await RecommendAsync(product.Id, 107m);

        var response = await _client.GetAsync($"/api/products/{product.Id}/recommendation");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(newest.Id, body.GetProperty("id").GetGuid());
        Assert.True(body.GetProperty("isConstraintBinding").GetBoolean());
        Assert.Equal("Upper", body.GetProperty("constraintBound").GetString());
        Assert.Equal("upper", body.GetProperty("explanation").GetProperty("constraint").GetProperty("bound").GetString());
    }

    [RequiresDockerFact]
    public async Task GetCurrent_NothingPending_Returns404()
    {
        var product = await AddProductAsync();

        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"/api/products/{product.Id}/recommendation")).StatusCode);
    }

    // ---- authentication / authorization ----
    [RequiresDockerFact]
    public async Task Endpoints_RequireAuthentication()
    {
        var product = await AddProductAsync();
        await RecommendAsync(product.Id, 105m);
        using var anonymous = _factory.CreateClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsync(ConfirmUrl(product.Id), null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync($"/api/products/{product.Id}/recommendation")).StatusCode);
        await using var verify = db.AppContext();
        Assert.Equal(100m, (await verify.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).CurrentPrice);
    }

    [RequiresDockerFact]
    public async Task Confirm_ForUnrelatedRole_IsForbidden()
    {
        var product = await AddProductAsync();
        await RecommendAsync(product.Id, 105m);
        using var other = _factory.CreateClientFor(_userId, role: "Guest");

        Assert.Equal(HttpStatusCode.Forbidden, (await other.PostAsync(ConfirmUrl(product.Id), null)).StatusCode);
    }
}

/// <summary>The real cookie login (no test auth shim) followed by a confirmation made with the issued cookie.</summary>
[Collection(DatabaseCollection.Name)]
public class LoginFlowTests(DatabaseFixture db)
{
    [RequiresDockerFact]
    public async Task Login_WithSeededUser_IssuesACookieThatAuthorizesConfirmation_AndWrongPasswordIs401()
    {
        Guid productId;
        await using (var ctx = db.AppContext())
        {
            var product = new Product
            {
                Id = Guid.NewGuid(), Name = "p", Category = "toys", Cost = 60m, MinPrice = 80m, MaxPrice = 130m, CurrentPrice = 100m,
                MinMarginThreshold = 0.15m, MaxPriceChangePercent = 0.10m,
            };
            ctx.Products.Add(product);
            await ctx.SaveChangesAsync();
            productId = product.Id;
            await new PriceRecommendationRepository(ctx).SaveRangeAsync(new[]
            {
                new PriceRecommendation { Id = Guid.NewGuid(), ProductId = productId, RecommendedPrice = 104m, CreatedAt = DateTime.UtcNow },
            });
        }

        var email = $"{Guid.NewGuid():N}@test.local";
        await using (var ctx = db.AppContext())
        {
            ctx.Users.Add(new User
            {
                Id = Guid.NewGuid(), Email = email, Role = UserRole.PricingManager,
                PasswordHash = PricePred.Infrastructure.Identity.UserAuthenticator.Hash("S3cret-test-password!"),
            });
            await ctx.SaveChangesAsync();
        }

        await using var factory = new WebAppFactory(db.AppConnectionString, useTestAuth: false);
        // Production issues a Secure cookie, which a client only sends back over HTTPS.
        using var client = factory.CreateClient(new() { HandleCookies = true, BaseAddress = new Uri("https://localhost") });

        var bad = await client.PostAsJsonAsync("/api/auth/login", new { email, password = "wrong" });
        Assert.Equal(HttpStatusCode.Unauthorized, bad.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsync($"/api/products/{productId}/recommendation/confirm", null)).StatusCode);

        var login = await client.PostAsJsonAsync("/api/auth/login", new { email, password = "S3cret-test-password!" });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        Assert.Contains(login.Headers.GetValues("Set-Cookie"), c => c.Contains("pricepred.auth")
            && c.Contains("httponly", StringComparison.OrdinalIgnoreCase)
            && c.Contains("secure", StringComparison.OrdinalIgnoreCase)
            && c.Contains("samesite=strict", StringComparison.OrdinalIgnoreCase));

        var confirm = await client.PostAsync($"/api/products/{productId}/recommendation/confirm", null);
        Assert.Equal(HttpStatusCode.OK, confirm.StatusCode);
    }
}
