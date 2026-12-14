using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PricePred.Domain.Entities;
using PricePred.Domain.Enums;
using PricePred.Infrastructure.Persistence.Repositories;

namespace PricePred.Infrastructure.IntegrationTests;

/// <summary>Override, product detail, audit history and the review queue over real HTTP.</summary>
[Collection(DatabaseCollection.Name)]
public class ManagerApiTests(DatabaseFixture db) : IAsyncLifetime
{
    private WebAppFactory _factory = null!;
    private HttpClient _client = null!;
    private Guid _userId;
    private string _userEmail = null!;

    public async Task InitializeAsync()
    {
        _factory = new WebAppFactory(db.AppConnectionString);
        await using var ctx = db.AppContext();
        _userEmail = $"{Guid.NewGuid():N}@test.local";
        var user = new User { Id = Guid.NewGuid(), Email = _userEmail, PasswordHash = "x", Role = UserRole.PricingManager };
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

    // cost 60, current 100, +-10% -> allowed [90, 110]
    private async Task<Product> AddProductAsync(string? name = null, string category = "toys")
    {
        await using var ctx = db.AppContext();
        var product = new Product
        {
            Id = Guid.NewGuid(), Name = name ?? $"p-{Guid.NewGuid():N}", Category = category, Cost = 60m, MinPrice = 80m, MaxPrice = 130m,
            CurrentPrice = 100m, MinMarginThreshold = 0.15m, MaxPriceChangePercent = 0.10m,
        };
        ctx.Products.Add(product);
        await ctx.SaveChangesAsync();
        return product;
    }

    private static async Task<string?> ReasonAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("reason").GetString();

    private async Task<PriceRecommendation> RecommendAsync(Guid productId, decimal price, decimal? basePrice = null)
    {
        var rec = new PriceRecommendation
        {
            Id = Guid.NewGuid(), ProductId = productId, BasePrice = basePrice, RecommendedPrice = price, PredictedDemand = 4f, ElasticityCoefficient = -1m,
            ModelVersion = "rf-v2-test", Status = RecommendationStatus.PendingReview, CreatedAt = DateTime.UtcNow,
        };
        await using var ctx = db.AppContext();
        await new PriceRecommendationRepository(ctx).SaveRangeAsync(new[] { rec });
        return rec;
    }

    private static string OverrideUrl(Guid productId) => $"/api/products/{productId}/recommendation/override";

    // ---------------------------------------------------------------- override
    [RequiresDockerFact]
    public async Task Override_WithAPriceInsideTheAllowedRange_AppliesItAsAManualAdjustment()
    {
        var product = await AddProductAsync();
        var rec = await RecommendAsync(product.Id, 108m);

        var response = await _client.PostAsJsonAsync(OverrideUrl(product.Id), new { price = 95.5m, recommendationId = rec.Id });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(95.5m, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("newPrice").GetDecimal());
        await using var verify = db.AppContext();
        var stored = await verify.PriceRecommendations.AsNoTracking().SingleAsync(r => r.Id == rec.Id);
        Assert.Equal((RecommendationStatus.ManuallyAdjusted, 108m, 95.5m, _userId), (stored.Status, stored.RecommendedPrice, stored.DecidedPrice, stored.DecidedByUserId));
        Assert.Equal(95.5m, (await verify.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).CurrentPrice);
        var audit = await verify.AuditLog.AsNoTracking().SingleAsync(a => a.ProductId == product.Id);
        Assert.Equal((AuditSource.Manager, 100m, 95.5m, _userId), (audit.Source, audit.OldPrice, audit.NewPrice, audit.UserId));
    }

    [RequiresDockerFact]
    public async Task Override_WithAPriceBreakingTheRules_Returns422WithTheAllowedRange_AndChangesNothing()
    {
        var product = await AddProductAsync();
        var rec = await RecommendAsync(product.Id, 108m);

        var response = await _client.PostAsJsonAsync(OverrideUrl(product.Id), new { price = 150m });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal((90m, 110m), (body.GetProperty("lowerBound").GetDecimal(), body.GetProperty("upperBound").GetDecimal()));
        Assert.False(string.IsNullOrWhiteSpace(body.GetProperty("reason").GetString()));
        await using var verify = db.AppContext();
        Assert.Equal(RecommendationStatus.PendingReview, (await verify.PriceRecommendations.AsNoTracking().SingleAsync(r => r.Id == rec.Id)).Status);
        Assert.Equal(100m, (await verify.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).CurrentPrice);
        Assert.Empty(await verify.AuditLog.Where(a => a.ProductId == product.Id).ToListAsync());
    }

    [RequiresDockerFact]
    public async Task Override_StaleRecommendationId_Returns409()
    {
        var product = await AddProductAsync();
        var shown = await RecommendAsync(product.Id, 105m);
        await RecommendAsync(product.Id, 107m); // supersedes what the manager is looking at

        var response = await _client.PostAsJsonAsync(OverrideUrl(product.Id), new { price = 95m, recommendationId = shown.Id });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [RequiresDockerFact]
    public async Task Override_NothingPending_Returns404()
    {
        var product = await AddProductAsync();

        Assert.Equal(HttpStatusCode.NotFound, (await _client.PostAsJsonAsync(OverrideUrl(product.Id), new { price = 95m })).StatusCode);
    }

    [RequiresDockerFact]
    public async Task Override_MalformedBody_IsA400_NotAServerError()
    {
        var product = await AddProductAsync();
        await RecommendAsync(product.Id, 105m);

        var missingPrice = await _client.PostAsJsonAsync(OverrideUrl(product.Id), new { recommendationId = Guid.NewGuid() });
        var notANumber = await _client.PostAsync(OverrideUrl(product.Id), new StringContent("""{"price":"abc"}""", System.Text.Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, missingPrice.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, notANumber.StatusCode);
    }

    [RequiresDockerFact]
    public async Task Override_RequiresAuthentication()
    {
        var product = await AddProductAsync();
        await RecommendAsync(product.Id, 105m);
        using var anonymous = _factory.CreateClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync(OverrideUrl(product.Id), new { price = 95m })).StatusCode);
    }

    // ---------------------------------------------------------------- product detail
    [RequiresDockerFact]
    public async Task ProductDetail_ReturnsTheRulesAndTheAllowedRangeForClientSideValidation()
    {
        var product = await AddProductAsync();

        var response = await _client.GetAsync($"/api/products/{product.Id}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal((100m, 90m, 110m, true), (body.GetProperty("currentPrice").GetDecimal(), body.GetProperty("allowedLower").GetDecimal(),
            body.GetProperty("allowedUpper").GetDecimal(), body.GetProperty("rulesAreFeasible").GetBoolean()));
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"/api/products/{Guid.NewGuid()}")).StatusCode);
    }

    // ---------------------------------------------------------------- audit
    [RequiresDockerFact]
    public async Task AuditHistory_ShowsEachPriceChangeNewestFirst_WithTheDecidingUser()
    {
        var product = await AddProductAsync();
        var first = await RecommendAsync(product.Id, 105m);
        (await _client.PostAsync($"/api/products/{product.Id}/recommendation/confirm", null)).EnsureSuccessStatusCode();
        await RecommendAsync(product.Id, 107m);
        (await _client.PostAsJsonAsync(OverrideUrl(product.Id), new { price = 103m })).EnsureSuccessStatusCode();

        var response = await _client.GetAsync($"/api/products/{product.Id}/audit");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var entries = (await response.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray().ToList();
        Assert.Equal(new[] { 103m, 105m }, entries.Select(e => e.GetProperty("newPrice").GetDecimal()));
        Assert.Equal(new[] { "Manager", "Model" }, entries.Select(e => e.GetProperty("source").GetString()));
        Assert.All(entries, e => Assert.Equal(_userEmail, e.GetProperty("userEmail").GetString()));
        Assert.Equal(first.ModelVersion, entries[1].GetProperty("modelVersion").GetString());
    }

    [RequiresDockerFact]
    public async Task AuditHistory_IsReadOnlyThroughTheApi_NoWriteVerbsExist()
    {
        var product = await AddProductAsync();
        var url = $"/api/products/{product.Id}/audit";
        var body = JsonContent.Create(new { newPrice = 1 });

        foreach (var method in new[] { HttpMethod.Post, HttpMethod.Put, HttpMethod.Patch, HttpMethod.Delete })
        {
            var response = await _client.SendAsync(new HttpRequestMessage(method, url) { Content = body });
            Assert.True(response.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotFound, $"{method} -> {response.StatusCode}");
        }
    }

    [RequiresDockerFact]
    public async Task AuditHistory_UnknownProductIs404_AndRequiresAuthentication()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"/api/products/{Guid.NewGuid()}/audit")).StatusCode);
        using var anonymous = _factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync($"/api/products/{Guid.NewGuid()}/audit")).StatusCode);
    }

    // ---------------------------------------------------------------- review queue
    [RequiresDockerFact]
    public async Task PendingList_ReturnsPagedItemsWithStringEnums_AndOnlyAwaitingRecommendations()
    {
        var unique = $"qa{Guid.NewGuid():N}"[..12];
        var a = await AddProductAsync($"{unique} alpha");
        var b = await AddProductAsync($"{unique} beta");
        var c = await AddProductAsync($"{unique} gamma");
        await RecommendAsync(a.Id, 110m);
        await RecommendAsync(b.Id, 105m);
        await RecommendAsync(c.Id, 101m);
        await RecommendAsync(c.Id, 102m); // supersedes the previous one: only one row for c

        var response = await _client.GetAsync($"/api/recommendations/pending?search={unique}&sort=Name&page=1&pageSize=2");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal((3, 2, 2), (body.GetProperty("total").GetInt32(), body.GetProperty("totalPages").GetInt32(), body.GetProperty("items").GetArrayLength()));
        var first = body.GetProperty("items")[0];
        Assert.Equal($"{unique} alpha", first.GetProperty("productName").GetString());
        Assert.Equal("PendingReview", first.GetProperty("status").GetString());
        Assert.Equal(0.10m, first.GetProperty("changeFraction").GetDecimal());
    }

    [RequiresDockerFact]
    public async Task PendingList_RequiresAuthentication_AndSurvivesGarbageParameters()
    {
        using var anonymous = _factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/recommendations/pending")).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync("/api/recommendations/pending?page=-3&pageSize=99999")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.GetAsync("/api/recommendations/pending?sort=nonsense")).StatusCode);
    }

    [RequiresDockerFact]
    public async Task Confirm_AfterTheProductsPriceMoved_ValidatesAgainstTheFreshPrice_AndKeepsTheBasePriceForAudit()
    {
        var product = await AddProductAsync();                       // current price 100
        var rec = await RecommendAsync(product.Id, 105m, basePrice: 98m);   // calculated when the product was at 98
        await using (var ctx = db.AppContext())
            await ctx.Database.ExecuteSqlInterpolatedAsync($"""UPDATE "Products" SET "CurrentPrice" = 101 WHERE "Id" = {product.Id}""");

        var response = await _client.PostAsync($"/api/products/{product.Id}/recommendation/confirm", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);        // 105 is within +10% of the CURRENT 101
        await using var verify = db.AppContext();
        var stored = await verify.PriceRecommendations.AsNoTracking().SingleAsync(r => r.Id == rec.Id);
        Assert.Equal(98m, stored.BasePrice);                          // what it was calculated from is preserved
        var audit = await verify.AuditLog.AsNoTracking().SingleAsync(a => a.ProductId == product.Id);
        Assert.Equal((101m, 105m), (audit.OldPrice, audit.NewPrice)); // the audit records the real change: fresh price -> new price
    }

    [RequiresDockerFact]
    public async Task Confirm_WhenThePriceMovedAndTheRecommendationNoLongerFits_Returns409WithThePriceChangedReason()
    {
        var product = await AddProductAsync();                       // allowed range around 100 is 90..110
        await RecommendAsync(product.Id, 108m, basePrice: 105m);     // was +2.9% from 105
        await using (var ctx = db.AppContext())
            await ctx.Database.ExecuteSqlInterpolatedAsync($"""UPDATE "Products" SET "CurrentPrice" = 85 WHERE "Id" = {product.Id}""");   // now 108 is +27%

        var response = await _client.PostAsync($"/api/products/{product.Id}/recommendation/confirm", null);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("price changed after this recommendation was calculated", await ReasonAsync(response));
    }

    [RequiresDockerFact]
    public async Task TheCurrentRecommendationEndpoint_ExposesTheBasePrice()
    {
        var product = await AddProductAsync();
        await RecommendAsync(product.Id, 105m, basePrice: 99.5m);

        var body = await (await _client.GetAsync($"/api/products/{product.Id}/recommendation")).Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal(99.5m, body.GetProperty("basePrice").GetDecimal());
    }

    [RequiresDockerFact]
    public async Task RecommendationHistory_IsBoundedByTake()
    {
        var product = await AddProductAsync();
        for (var i = 0; i < 5; i++) await RecommendAsync(product.Id, 100m + i);

        var three = await (await _client.GetAsync($"/api/products/{product.Id}/recommendations?take=3")).Content.ReadFromJsonAsync<JsonElement>();
        var all = await (await _client.GetAsync($"/api/products/{product.Id}/recommendations?take=99999")).Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal(3, three.GetArrayLength());
        Assert.Equal(5, all.GetArrayLength());
    }

    [RequiresDockerFact]
    public async Task Confirm_ForADeactivatedProduct_Returns404()
    {
        var product = await AddProductAsync();
        await RecommendAsync(product.Id, 105m);
        await using (var ctx = db.AppContext())
            await ctx.Database.ExecuteSqlInterpolatedAsync($"""UPDATE "Products" SET "IsActive" = false WHERE "Id" = {product.Id}""");

        Assert.Equal(HttpStatusCode.NotFound, (await _client.PostAsync($"/api/products/{product.Id}/recommendation/confirm", null)).StatusCode);
    }

    [RequiresDockerFact]
    public async Task PendingList_HugePageNumber_IsAnEmptyPage_NotAServerError()
    {
        var response = await _client.GetAsync($"/api/recommendations/pending?page={int.MaxValue}&pageSize={int.MaxValue}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [RequiresDockerFact]
    public async Task Categories_ListsDistinctCategories()
    {
        await AddProductAsync(category: "cat-a-http");

        var body = await (await _client.GetAsync("/api/categories")).Content.ReadFromJsonAsync<List<string>>() ?? new List<string>();

        Assert.Contains("cat-a-http", body);
        Assert.Equal(body.Distinct().Count(), body.Count);
    }
}
