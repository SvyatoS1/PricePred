using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PricePred.Application.Dynamics;
using PricePred.Domain.Entities;
using PricePred.Domain.Enums;
using PricePred.Infrastructure.Erp;
using PricePred.Infrastructure.Dynamics;
using PricePred.Infrastructure.Persistence.Repositories;

namespace PricePred.Infrastructure.IntegrationTests;

/// <summary>Slice 4 over real HTTP with the mock Dynamics client: decisions queue pushes, sync failures never become API errors.</summary>
[Collection(DatabaseCollection.Name)]
public class DynamicsApiTests(DatabaseFixture db) : IAsyncLifetime
{
    private WebAppFactory _factory = null!;
    private HttpClient _client = null!;
    private Guid _userId;

    public async Task InitializeAsync()
    {
        _factory = new WebAppFactory(db.AppConnectionString);
        await using var ctx = db.AppContext();
        var user = SyncData.User();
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

    private MockErpClient Mock => _factory.Services.GetRequiredService<MockErpClient>();

    private async Task<Product> LinkedProductWithRecommendationAsync(decimal recommended = 105m)
    {
        var product = SyncData.Product(SyncData.NewExternalId());
        await using var ctx = db.AppContext();
        ctx.Products.Add(product);
        await ctx.SaveChangesAsync();
        await new PriceRecommendationRepository(ctx).SaveRangeAsync(new[] { SyncData.Recommendation(product.Id, recommended) });
        return product;
    }

    /// <summary>What the scheduled delivery job does, run on demand (Hangfire is off in tests).</summary>
    private async Task<PushRunResult> DeliverAsync()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<PushPendingPricesUseCase>().ExecuteAsync();
    }

    private async Task<JsonElement[]> PushesAsync(Guid productId) =>
        await _client.GetFromJsonAsync<JsonElement[]>($"/api/products/{productId}/pushes") ?? Array.Empty<JsonElement>();

    [RequiresDockerFact]
    public async Task ConfirmingALinkedProduct_QueuesItsPrice_WhichTheDeliveryRunSendsToDynamics()
    {
        var product = await LinkedProductWithRecommendationAsync();

        var response = await _client.PostAsync($"/api/products/{product.Id}/recommendation/confirm", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True((await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("dynamicsPushQueued").GetBoolean());
        var queued = Assert.Single(await PushesAsync(product.Id));
        Assert.Equal(("Pending", 105m), (queued.GetProperty("status").GetString(), queued.GetProperty("price").GetDecimal()));

        await DeliverAsync();

        Assert.Equal("Succeeded", Assert.Single(await PushesAsync(product.Id)).GetProperty("status").GetString());
        Assert.Equal(105m, (await Mock.GetActivePricesAsync(new[] { product.ExternalId! })).Single().Price);
    }

    [RequiresDockerFact]
    public async Task ADynamicsOutage_NeverTurnsAConfirmationIntoAnError_ItIsReportedByTheSyncStatus()
    {
        var product = await LinkedProductWithRecommendationAsync();
        // Other tests share this database: deliver whatever they left queued first, so that during the outage this
        // product's push is the one tried (the run stops after a few failures in a row).
        while ((await DeliverAsync()).Attempted > 0) { }
        Mock.SimulateOutage = true;
        try
        {
            var response = await _client.PostAsync($"/api/products/{product.Id}/recommendation/confirm", null);
            await DeliverAsync();

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var push = Assert.Single(await PushesAsync(product.Id));
            Assert.Equal("Pending", push.GetProperty("status").GetString());
            Assert.Contains("unreachable", push.GetProperty("lastError").GetString());

            var status = await _client.GetFromJsonAsync<JsonElement>("/api/dynamics/status");
            Assert.Equal("Mock", status.GetProperty("mode").GetString());
            Assert.True(status.GetProperty("pendingPushes").GetInt32() >= 1);
            Assert.Contains("unreachable", status.GetProperty("latestPushError").GetString());
        }
        finally
        {
            Mock.SimulateOutage = false;
        }
    }

    [RequiresDockerFact]
    public async Task ConfirmingAnUnlinkedProduct_QueuesNothing()
    {
        var product = SyncData.Product(externalId: null);
        await using (var ctx = db.AppContext())
        {
            ctx.Products.Add(product);
            await ctx.SaveChangesAsync();
            await new PriceRecommendationRepository(ctx).SaveRangeAsync(new[] { SyncData.Recommendation(product.Id, 105m) });
        }

        var response = await _client.PostAsync($"/api/products/{product.Id}/recommendation/confirm", null);

        Assert.False((await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("dynamicsPushQueued").GetBoolean());
        Assert.Empty(await PushesAsync(product.Id));
    }

    [RequiresDockerFact]
    public async Task RetryFailed_PutsPermanentlyFailedPushesBackInTheQueue()
    {
        var product = await LinkedProductWithRecommendationAsync();
        await _client.PostAsync($"/api/products/{product.Id}/recommendation/confirm", null);
        await using (var ctx = db.AppContext())
        {
            await ctx.PricePushes.Where(p => p.ProductId == product.Id).ExecuteUpdateAsync(s => s
                .SetProperty(p => p.Status, PricePushStatus.Failed).SetProperty(p => p.CompletedAt, DateTime.UtcNow)
                .SetProperty(p => p.LastError, "Unknown product"));
        }

        var response = await _client.PostAsync("/api/dynamics/pushes/retry-failed", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True((await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("requeued").GetInt32() >= 1);
        Assert.Equal("Pending", Assert.Single(await PushesAsync(product.Id)).GetProperty("status").GetString());
    }

    [RequiresDockerFact]
    public async Task PushHistory_OfAnUnknownProduct_Is404()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"/api/products/{Guid.NewGuid()}/pushes")).StatusCode);
    }

    [RequiresDockerFact]
    public async Task TheSyncEndpoints_RequireASignedInManager()
    {
        using var anonymous = _factory.CreateClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/dynamics/status")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsync("/api/dynamics/pushes/retry-failed", null)).StatusCode);
        using var outsider = _factory.CreateClientFor(_userId, role: "Viewer");
        Assert.Equal(HttpStatusCode.Forbidden, (await outsider.GetAsync("/api/dynamics/status")).StatusCode);
    }
}
