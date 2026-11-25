using Microsoft.EntityFrameworkCore;
using Npgsql;
using PricePred.Application.Common.Interfaces;
using PricePred.Application.Dynamics;
using PricePred.Application.Pricing;
using PricePred.Application.Recommendations;
using PricePred.Domain.Entities;
using PricePred.Domain.Enums;
using PricePred.Infrastructure.Erp;
using PricePred.Infrastructure.Dynamics;
using PricePred.Infrastructure.Jobs;
using PricePred.Infrastructure.Persistence;
using PricePred.Infrastructure.Persistence.Repositories;

namespace PricePred.Infrastructure.IntegrationTests;

/// <summary>Shared test data for the Dynamics 365 sync tests.</summary>
internal static class SyncData
{
    /// <summary>Unique, numeric (Retail Server record-id shaped) Dynamics id.</summary>
    public static string NewExternalId() => Random.Shared.NextInt64(10_000_000_000, 99_999_999_999).ToString();

    // cost 60, current 100, +-10% -> allowed [90, 110]
    public static Product Product(string? externalId) => new()
    {
        Id = Guid.NewGuid(), ExternalId = externalId, Name = "p", Category = "toys", Cost = 60m, MinPrice = 80m, MaxPrice = 130m,
        CurrentPrice = 100m, MinMarginThreshold = 0.15m, MaxPriceChangePercent = 0.10m,
    };

    public static PriceRecommendation Recommendation(Guid productId, decimal price) => new()
    {
        Id = Guid.NewGuid(), ProductId = productId, BasePrice = 100m, RecommendedPrice = price, PredictedDemand = 3f,
        ElasticityCoefficient = -0.5m, ModelVersion = "rf-v2-test", Status = RecommendationStatus.PendingReview, CreatedAt = DateTime.UtcNow,
    };

    public static User User() => new()
    {
        Id = Guid.NewGuid(), Email = $"{Guid.NewGuid():N}@test.local", PasswordHash = "x", Role = UserRole.PricingManager,
    };
}

[Collection(DatabaseCollection.Name)]
public class DynamicsSyncRepositoryTests(DatabaseFixture db)
{
    private async Task<(Product Product, Guid UserId)> ProductAndUserAsync(string? externalId = "auto")
    {
        await using var ctx = db.AppContext();
        var product = SyncData.Product(externalId == "auto" ? SyncData.NewExternalId() : externalId);
        var user = SyncData.User();
        ctx.Products.Add(product);
        ctx.Users.Add(user);
        await ctx.SaveChangesAsync();
        return (product, user.Id);
    }

    private async Task<PriceRecommendation> RecommendAsync(Guid productId, decimal price)
    {
        var rec = SyncData.Recommendation(productId, price);
        await using var ctx = db.AppContext();
        await new PriceRecommendationRepository(ctx).SaveRangeAsync(new[] { rec });
        return rec;
    }

    private async Task<DecisionResult> DecideAsync(Product product, Guid userId, decimal price, decimal? expected = 100m, bool push = true)
    {
        var rec = await RecommendAsync(product.Id, price);
        await using var ctx = db.AppContext();
        return await new PriceRecommendationRepository(ctx).TryDecideAsync(new DecisionRecord(
            product.Id, rec.Id, userId, price, AuditSource.Model, "rf-v2-test", DateTime.UtcNow,
            ExpectedCurrentPrice: expected, PushToExternalId: push ? product.ExternalId : null));
    }

    private async Task<List<PricePush>> PushesAsync(Guid productId)
    {
        await using var ctx = db.AppContext();
        return await ctx.PricePushes.AsNoTracking().Where(p => p.ProductId == productId).OrderBy(p => p.CreatedAt).ToListAsync();
    }

    private async Task SetPushAsync(Guid pushId, PricePushStatus status, DateTime? completedAt = null)
    {
        await using var ctx = db.AppContext();
        await ctx.PricePushes.Where(p => p.Id == pushId)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.Status, status).SetProperty(p => p.CompletedAt, completedAt));
    }

    private async Task<bool> ApplyExternalAsync(Guid productId, decimal expected, decimal newPrice, DateTime? cutoff = null)
    {
        await using var ctx = db.AppContext();
        return await new ProductRepository(ctx).TryApplyExternalPriceAsync(
            new ExternalPriceChange(productId, expected, newPrice, DateTime.UtcNow, cutoff ?? DateTime.UtcNow.AddHours(-2)));
    }

    private async Task<decimal> PriceOfAsync(Guid productId)
    {
        await using var ctx = db.AppContext();
        return (await ctx.Products.AsNoTracking().SingleAsync(p => p.Id == productId)).CurrentPrice;
    }

    // ---------------------------------------------------------------- decision + outbox
    [RequiresDockerFact]
    public async Task TryDecide_WithAPushTarget_QueuesOnePendingPush_TogetherWithTheDecision()
    {
        var (product, userId) = await ProductAndUserAsync();

        Assert.Equal(DecisionResult.Applied, await DecideAsync(product, userId, 105m));

        var push = Assert.Single(await PushesAsync(product.Id));
        Assert.Equal((product.ExternalId, 105m, PricePushStatus.Pending, 0), (push.ExternalProductId, push.Price, push.Status, push.Attempts));
        Assert.Equal(push.CreatedAt, push.NextAttemptAt);   // due immediately
        Assert.NotNull(push.RecommendationId);
        Assert.Equal(105m, await PriceOfAsync(product.Id));
    }

    [RequiresDockerFact]
    public async Task TryDecide_WithoutAPushTarget_QueuesNothing()
    {
        var (product, userId) = await ProductAndUserAsync();

        await DecideAsync(product, userId, 105m, push: false);

        Assert.Empty(await PushesAsync(product.Id));
    }

    [RequiresDockerFact]
    public async Task ANewerDecision_SupersedesTheUndeliveredPush_SoTheOlderPriceIsNeverSent()
    {
        var (product, userId) = await ProductAndUserAsync();
        await DecideAsync(product, userId, 105m);

        await DecideAsync(product, userId, 110m, expected: 105m);

        var pushes = await PushesAsync(product.Id);
        Assert.Equal(new[] { PricePushStatus.Superseded, PricePushStatus.Pending }, pushes.Select(p => p.Status));
        Assert.NotNull(pushes[0].CompletedAt);
        Assert.Equal(110m, pushes[1].Price);
    }

    [RequiresDockerFact]
    public async Task ANewerDecision_AlsoSupersedesAFailedPush()
    {
        var (product, userId) = await ProductAndUserAsync();
        await DecideAsync(product, userId, 105m);
        await SetPushAsync((await PushesAsync(product.Id))[0].Id, PricePushStatus.Failed, DateTime.UtcNow);

        await DecideAsync(product, userId, 108m, expected: 105m);

        Assert.Equal(new[] { PricePushStatus.Superseded, PricePushStatus.Pending }, (await PushesAsync(product.Id)).Select(p => p.Status));
    }

    [RequiresDockerFact]
    public async Task TryDecide_WhenThePriceMovedSinceTheGuardrailCheck_ReturnsPriceChanged_AndWritesNothing()
    {
        var (product, userId) = await ProductAndUserAsync();
        var rec = await RecommendAsync(product.Id, 105m);

        DecisionResult result;
        await using (var ctx = db.AppContext())
        {
            result = await new PriceRecommendationRepository(ctx).TryDecideAsync(new DecisionRecord(
                product.Id, rec.Id, userId, 105m, AuditSource.Model, null, DateTime.UtcNow,
                ExpectedCurrentPrice: 97m, PushToExternalId: product.ExternalId));   // validated against 97, but the product is at 100
        }

        Assert.Equal(DecisionResult.PriceChanged, result);
        await using var verify = db.AppContext();
        Assert.Equal(RecommendationStatus.PendingReview, (await verify.PriceRecommendations.AsNoTracking().SingleAsync(r => r.Id == rec.Id)).Status);
        Assert.Equal(100m, await PriceOfAsync(product.Id));
        Assert.Empty(await verify.AuditLog.Where(a => a.ProductId == product.Id).ToListAsync());
        Assert.Empty(await PushesAsync(product.Id));
    }

    [RequiresDockerFact]
    public async Task TheDatabaseAllowsOnlyOneUndeliveredPushPerProduct()
    {
        var (product, _) = await ProductAndUserAsync();
        await using var ctx = db.AppContext();
        PricePush Pending(decimal price) => new()
        {
            Id = Guid.NewGuid(), ProductId = product.Id, ExternalProductId = product.ExternalId!, Price = price,
            Status = PricePushStatus.Pending, CreatedAt = DateTime.UtcNow, NextAttemptAt = DateTime.UtcNow,
        };
        ctx.PricePushes.AddRange(Pending(101m), Pending(102m));

        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => ctx.SaveChangesAsync());

        Assert.Equal("23505", Assert.IsType<PostgresException>(ex.InnerException).SqlState);   // unique_violation
    }

    [RequiresDockerFact]
    public async Task TheRuntimeRole_CannotDeleteTheDeliveryOrImportHistory()
    {
        await using var ctx = db.AppContext();

        var pushes = await Assert.ThrowsAsync<PostgresException>(() => ctx.Database.ExecuteSqlRawAsync("""DELETE FROM "PricePushes" """));
        var runs = await Assert.ThrowsAsync<PostgresException>(() => ctx.Database.ExecuteSqlRawAsync("""DELETE FROM "DynamicsSyncRuns" """));

        Assert.Equal(("42501", "42501"), (pushes.SqlState, runs.SqlState));   // insufficient_privilege
    }

    // ---------------------------------------------------------------- import: applying a price read from Dynamics
    [RequiresDockerFact]
    public async Task ApplyExternalPrice_ChangesThePrice_WithAnAuditRowFromDynamics()
    {
        var (product, _) = await ProductAndUserAsync();

        Assert.True(await ApplyExternalAsync(product.Id, 100m, 97.25m));

        Assert.Equal(97.25m, await PriceOfAsync(product.Id));
        await using var verify = db.AppContext();
        var audit = await verify.AuditLog.AsNoTracking().SingleAsync(a => a.ProductId == product.Id);
        Assert.Equal((AuditSource.Dynamics, 100m, 97.25m, (Guid?)null, (string?)null), (audit.Source, audit.OldPrice, audit.NewPrice, audit.UserId, audit.ModelVersion));
    }

    [RequiresDockerFact]
    public async Task ApplyExternalPrice_RefusesWhenThePriceChangedAfterTheImportReadIt()
    {
        var (product, _) = await ProductAndUserAsync();

        Assert.False(await ApplyExternalAsync(product.Id, expected: 95m, newPrice: 97m));

        Assert.Equal(100m, await PriceOfAsync(product.Id));
        await using var verify = db.AppContext();
        Assert.Empty(await verify.AuditLog.Where(a => a.ProductId == product.Id).ToListAsync());
    }

    [RequiresDockerFact]
    public async Task ApplyExternalPrice_NeverOverwritesADecisionThatIsStillOnItsWayToDynamics()
    {
        var (product, userId) = await ProductAndUserAsync();
        await DecideAsync(product, userId, 105m);   // pending push of 105; Dynamics still says 100

        Assert.False(await ApplyExternalAsync(product.Id, 105m, 100m));

        await SetPushAsync((await PushesAsync(product.Id))[0].Id, PricePushStatus.Failed, DateTime.UtcNow);
        Assert.False(await ApplyExternalAsync(product.Id, 105m, 100m));   // failed is still undelivered
        Assert.Equal(105m, await PriceOfAsync(product.Id));
    }

    [RequiresDockerFact]
    public async Task ApplyExternalPrice_DistrustsReadsRightAfterADelivery_ButNotOnceTheSettleWindowHasPassed()
    {
        var (product, userId) = await ProductAndUserAsync();
        await DecideAsync(product, userId, 105m);
        var push = (await PushesAsync(product.Id))[0];
        await SetPushAsync(push.Id, PricePushStatus.Succeeded, DateTime.UtcNow.AddMinutes(-30));

        // delivered 30 minutes ago, the channel may still show the old 100: not trusted within a 2-hour window
        Assert.False(await ApplyExternalAsync(product.Id, 105m, 100m, cutoff: DateTime.UtcNow.AddHours(-2)));
        // ...but trusted once the window is over (a real change in headquarters)
        Assert.True(await ApplyExternalAsync(product.Id, 105m, 99m, cutoff: DateTime.UtcNow.AddMinutes(-10)));
        Assert.Equal(99m, await PriceOfAsync(product.Id));
    }

    [RequiresDockerFact]
    public async Task ApplyExternalPrice_ASupersededPushDoesNotBlockIt()
    {
        var (product, _) = await ProductAndUserAsync();
        await using (var ctx = db.AppContext())
        {
            ctx.PricePushes.Add(new PricePush
            {
                Id = Guid.NewGuid(), ProductId = product.Id, ExternalProductId = product.ExternalId!, Price = 104m,
                Status = PricePushStatus.Superseded, CreatedAt = DateTime.UtcNow, NextAttemptAt = DateTime.UtcNow, CompletedAt = DateTime.UtcNow,
            });
            await ctx.SaveChangesAsync();
        }

        Assert.True(await ApplyExternalAsync(product.Id, 100m, 103m));
    }

    private async Task<bool> ApplyCorrectionAsync(Product product, decimal newPrice, int? rulesVersion = 1)
    {
        await using var ctx = db.AppContext();
        return await new ProductRepository(ctx).TryApplyExternalPriceAsync(new ExternalPriceChange(
            product.Id, 100m, newPrice, DateTime.UtcNow, DateTime.UtcNow.AddHours(-2),
            AuditSource.GuardrailSystem, rulesVersion, CorrectionPushExternalId: product.ExternalId));
    }

    [RequiresDockerFact]
    public async Task ApplyExternalPrice_ACorrection_IsAuditedAsTheGuardrails_AndQueuedBackToTheErp_InOneGo()
    {
        var (product, _) = await ProductAndUserAsync();

        Assert.True(await ApplyCorrectionAsync(product, 110m));

        Assert.Equal(110m, await PriceOfAsync(product.Id));
        await using var verify = db.AppContext();
        var audit = await verify.AuditLog.AsNoTracking().SingleAsync(a => a.ProductId == product.Id);
        Assert.Equal((AuditSource.GuardrailSystem, 100m, 110m, (Guid?)null), (audit.Source, audit.OldPrice, audit.NewPrice, audit.UserId));
        var push = Assert.Single(await PushesAsync(product.Id));
        Assert.Equal((PricePushStatus.Pending, 110m, product.ExternalId, (Guid?)null),
            (push.Status, push.Price, push.ExternalProductId, push.RecommendationId));
    }

    [RequiresDockerFact]
    public async Task ApplyExternalPrice_ACorrectionThatKeepsThePrice_QueuesOnlyThePush_WithoutAnAuditRow()
    {
        var (product, _) = await ProductAndUserAsync();

        Assert.True(await ApplyCorrectionAsync(product, 100m));

        Assert.Equal(100m, await PriceOfAsync(product.Id));
        await using var verify = db.AppContext();
        Assert.Empty(await verify.AuditLog.Where(a => a.ProductId == product.Id).ToListAsync());   // no price change to record
        Assert.Equal(100m, Assert.Single(await PushesAsync(product.Id)).Price);
    }

    [RequiresDockerFact]
    public async Task ApplyExternalPrice_RefusesWhenTheRulesChangedAfterTheGuardrailsCheckedThePrice()
    {
        var (product, _) = await ProductAndUserAsync();   // rules version 1

        Assert.False(await ApplyCorrectionAsync(product, 110m, rulesVersion: 2));

        Assert.Equal(100m, await PriceOfAsync(product.Id));
        Assert.Empty(await PushesAsync(product.Id));
    }

    [RequiresDockerFact]
    public async Task ApplyExternalPrice_ACorrectionIsNotQueuedNextToAnUndeliveredDecision()
    {
        var (product, userId) = await ProductAndUserAsync();
        await DecideAsync(product, userId, 105m);   // the manager's price is on its way

        Assert.False(await ApplyCorrectionAsync(product, 110m));

        Assert.Equal(105m, Assert.Single(await PushesAsync(product.Id)).Price);   // still only the manager's push
    }

    [RequiresDockerFact]
    public async Task ApplyExternalPrice_ALaterDecision_SupersedesTheCorrection()
    {
        var (product, userId) = await ProductAndUserAsync();
        Assert.True(await ApplyCorrectionAsync(product, 110m));

        Assert.Equal(DecisionResult.Applied, await DecideAsync(product, userId, 105m, expected: 110m));

        var pushes = await PushesAsync(product.Id);
        Assert.Equal(new[] { PricePushStatus.Superseded, PricePushStatus.Pending }, pushes.Select(p => p.Status));
        Assert.Equal(105m, pushes[1].Price);
    }

    // ---------------------------------------------------------------- outbox repository
    [RequiresDockerFact]
    public async Task GetDue_ReturnsOnlyPendingPushesWhoseTimeHasCome()
    {
        var (due, userId) = await ProductAndUserAsync();
        var (later, _) = await ProductAndUserAsync();
        await DecideAsync(due, userId, 105m);
        await DecideAsync(later, userId, 105m);
        var laterPush = (await PushesAsync(later.Id))[0];
        await using (var ctx = db.AppContext())
            await ctx.PricePushes.Where(p => p.Id == laterPush.Id).ExecuteUpdateAsync(s => s.SetProperty(p => p.NextAttemptAt, DateTime.UtcNow.AddMinutes(30)));

        await using var read = db.AppContext();
        var ids = (await new PricePushRepository(read).GetDueAsync(DateTime.UtcNow, 10_000)).Select(p => p.ProductId).ToList();

        Assert.Contains(due.Id, ids);
        Assert.DoesNotContain(later.Id, ids);
    }

    [RequiresDockerFact]
    public async Task RecordAttempt_Success_CompletesThePushAndClearsTheOldError()
    {
        var (product, userId) = await ProductAndUserAsync();
        await DecideAsync(product, userId, 105m);
        var push = (await PushesAsync(product.Id))[0];
        var at = DateTime.UtcNow;
        await using (var ctx = db.AppContext())
        {
            var repo = new PricePushRepository(ctx);
            Assert.True(await repo.RecordAttemptAsync(new PushAttemptResult(push.Id, PricePushStatus.Pending, at, at.AddMinutes(1), "503")));
            Assert.True(await repo.RecordAttemptAsync(new PushAttemptResult(push.Id, PricePushStatus.Succeeded, at.AddMinutes(1), null, null)));
        }

        var stored = (await PushesAsync(product.Id))[0];
        Assert.Equal((PricePushStatus.Succeeded, 2, (string?)null), (stored.Status, stored.Attempts, stored.LastError));
        Assert.NotNull(stored.CompletedAt);
    }

    [RequiresDockerFact]
    public async Task RecordAttempt_ForAPushSupersededMeanwhile_ChangesNothing()
    {
        var (product, userId) = await ProductAndUserAsync();
        await DecideAsync(product, userId, 105m);
        var old = (await PushesAsync(product.Id))[0];
        await DecideAsync(product, userId, 108m, expected: 105m);   // supersedes `old` while it is "being sent"

        await using (var ctx = db.AppContext())
            Assert.False(await new PricePushRepository(ctx).RecordAttemptAsync(new PushAttemptResult(old.Id, PricePushStatus.Succeeded, DateTime.UtcNow, null, null)));

        Assert.Equal(PricePushStatus.Superseded, (await PushesAsync(product.Id))[0].Status);
    }

    [RequiresDockerFact]
    public async Task RetryFailed_PutsFailedPushesBackInTheQueue_KeepingTheirHistory()
    {
        var (product, userId) = await ProductAndUserAsync();
        await DecideAsync(product, userId, 105m);
        var push = (await PushesAsync(product.Id))[0];
        await using (var ctx = db.AppContext())
            await new PricePushRepository(ctx).RecordAttemptAsync(new PushAttemptResult(push.Id, PricePushStatus.Failed, DateTime.UtcNow, null, "Unknown product"));

        await using (var ctx = db.AppContext())
            Assert.True(await new PricePushRepository(ctx).RetryFailedAsync(DateTime.UtcNow) >= 1);

        var stored = (await PushesAsync(product.Id))[0];
        Assert.Equal((PricePushStatus.Pending, 1, "Unknown product", (DateTime?)null), (stored.Status, stored.Attempts, stored.LastError, stored.CompletedAt));
    }

    [RequiresDockerFact]
    public async Task TryClaim_OnlyOneRunWinsAPush_AndAClaimedPushIsNotListedAsDue()
    {
        var (product, userId) = await ProductAndUserAsync();
        await DecideAsync(product, userId, 105m);
        var push = (await PushesAsync(product.Id))[0];
        var now = DateTime.UtcNow;

        async Task<PricePush?> ClaimAsync()
        {
            await using var ctx = db.AppContext();
            return await new PricePushRepository(ctx).TryClaimAsync(push.Id, now, now.AddMinutes(3));
        }

        var claims = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => ClaimAsync()));

        Assert.Single(claims, c => c is not null);
        Assert.Equal(105m, claims.Single(c => c is not null)!.Price);
        await using var read = db.AppContext();
        Assert.DoesNotContain(push.Id, (await new PricePushRepository(read).GetDueAsync(now, 10_000)).Select(p => p.Id));
    }

    [RequiresDockerFact]
    public async Task TryClaim_AnExpiredClaimCanBeTakenOver_ASupersededPushCannotBeClaimed()
    {
        var (product, userId) = await ProductAndUserAsync();
        await DecideAsync(product, userId, 105m);
        var push = (await PushesAsync(product.Id))[0];
        var now = DateTime.UtcNow;
        await using (var ctx = db.AppContext())
        {
            var repo = new PricePushRepository(ctx);
            Assert.NotNull(await repo.TryClaimAsync(push.Id, now, now.AddMinutes(3)));
            Assert.Null(await repo.TryClaimAsync(push.Id, now.AddMinutes(1), now.AddMinutes(4)));     // still held
            Assert.NotNull(await repo.TryClaimAsync(push.Id, now.AddMinutes(4), now.AddMinutes(7)));  // its run died mid-send
        }

        await DecideAsync(product, userId, 108m, expected: 105m);   // supersedes it
        await using (var ctx = db.AppContext())
            Assert.Null(await new PricePushRepository(ctx).TryClaimAsync(push.Id, now.AddMinutes(10), now.AddMinutes(13)));
    }

    [RequiresDockerFact]
    public async Task RecordAttempt_ReleasesTheClaim()
    {
        var (product, userId) = await ProductAndUserAsync();
        await DecideAsync(product, userId, 105m);
        var push = (await PushesAsync(product.Id))[0];
        var now = DateTime.UtcNow;
        await using (var ctx = db.AppContext())
        {
            var repo = new PricePushRepository(ctx);
            await repo.TryClaimAsync(push.Id, now, now.AddMinutes(3));
            await repo.RecordAttemptAsync(new PushAttemptResult(push.Id, PricePushStatus.Pending, now, now.AddMinutes(1), "503"));
        }

        Assert.Null((await PushesAsync(product.Id))[0].ClaimedUntil);
    }

    [RequiresDockerFact]
    public async Task ADecisionWhileTheOlderPriceIsBeingSent_IsHeldBackUntilThatSendIsOver()
    {
        var (product, userId) = await ProductAndUserAsync();
        await DecideAsync(product, userId, 105m);
        var older = (await PushesAsync(product.Id))[0];
        var claimedUntil = DateTime.UtcNow.AddMinutes(3);
        await using (var ctx = db.AppContext())
            Assert.NotNull(await new PricePushRepository(ctx).TryClaimAsync(older.Id, DateTime.UtcNow, claimedUntil));

        await DecideAsync(product, userId, 110m, expected: 105m);

        var newer = (await PushesAsync(product.Id))[1];
        Assert.Equal(PricePushStatus.Pending, newer.Status);
        Assert.Equal(claimedUntil, newer.NextAttemptAt, TimeSpan.FromMilliseconds(1));
    }

    [RequiresDockerFact]
    public async Task GetForProduct_IsNewestFirst()
    {
        var (product, userId) = await ProductAndUserAsync();
        await DecideAsync(product, userId, 105m);
        await DecideAsync(product, userId, 108m, expected: 105m);

        await using var ctx = db.AppContext();
        var pushes = await new PricePushRepository(ctx).GetForProductAsync(product.Id);

        Assert.Equal(new[] { 108m, 105m }, pushes.Select(p => p.Price));
    }
}

/// <summary>Whole-flow and global-count tests, each in its own freshly migrated database.</summary>
[Collection(DatabaseCollection.Name)]
public class DynamicsSyncFlowTests(DatabaseFixture db)
{
    private sealed class Isolated : IAsyncDisposable
    {
        private readonly string _connectionString;
        public readonly AppDbContext Db;

        private Isolated(AppDbContext ctx)
        {
            Db = ctx;
            _connectionString = ctx.Database.GetConnectionString()!;
        }

        public static async Task<Isolated> CreateAsync(DatabaseFixture db) => new(await db.CreateIsolatedOwnerContextAsync());

        /// <summary>A fresh context on the same database (what a new DI scope would get).</summary>
        public AppDbContext NewContext() => new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(_connectionString).Options);

        public MockErpClient Mock() => new(async (ids, ct) =>
        {
            await using var ctx = NewContext();
            var wanted = ids.ToList();
            return await ctx.Products.AsNoTracking().Where(p => p.ExternalId != null && wanted.Contains(p.ExternalId))
                .ToDictionaryAsync(p => p.ExternalId!, p => p.CurrentPrice, StringComparer.Ordinal, ct);
        });

        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }

    private static readonly ErpSyncOptions Options = new();

    private static async Task<(Product Product, PriceRecommendation Rec, Guid UserId)> SeedAsync(AppDbContext ctx, string? externalId, decimal recommended)
    {
        var product = SyncData.Product(externalId);
        var user = SyncData.User();
        var rec = SyncData.Recommendation(product.Id, recommended);
        ctx.AddRange(product, user, rec);
        await ctx.SaveChangesAsync();
        ctx.ChangeTracker.Clear();
        return (product, rec, user.Id);
    }

    private static ConfirmRecommendationUseCase Confirm(AppDbContext ctx) => new(
        new ProductRepository(ctx), new PriceRecommendationRepository(ctx), new PriceGuardrailService(), TimeProvider.System, new ScheduledOnlyPricePushTrigger());

    private static PushPendingPricesUseCase Push(AppDbContext ctx, IErpClient dynamics) =>
        new(new PricePushRepository(ctx), dynamics, TimeProvider.System, Options);

    private static ImportDynamicsPricesUseCase Import(AppDbContext ctx, IErpClient dynamics) =>
        new(new ProductRepository(ctx), dynamics, new DynamicsSyncRunRepository(ctx), new PriceGuardrailService(),
            new ScheduledOnlyPricePushTrigger(), TimeProvider.System, Options);

    [RequiresDockerFact]
    public async Task ConfirmedPrice_TravelsThroughTheOutboxToDynamics_AndTheNextImportAgrees()
    {
        await using var iso = await Isolated.CreateAsync(db);
        var dynamics = iso.Mock();
        var (product, _, userId) = await SeedAsync(iso.Db, "5637144001", 105m);

        var decided = await Confirm(iso.NewContext()).ExecuteAsync(new ConfirmRecommendationCommand(product.Id, null, userId));
        Assert.True(decided.DynamicsPushQueued);

        var pushed = await Push(iso.NewContext(), dynamics).ExecuteAsync();
        Assert.Equal(1, pushed.Delivered);
        Assert.Equal(105m, (await dynamics.GetActivePricesAsync(new[] { "5637144001" })).Single().Price);

        var run = await Import(iso.NewContext(), dynamics).ExecuteAsync();
        Assert.True(run.Succeeded);
        Assert.Equal((1, 1, 0, 0), (run.Requested, run.Received, run.Updated, run.Skipped));
        await using var verify = iso.NewContext();
        Assert.Equal(105m, (await verify.Products.SingleAsync()).CurrentPrice);
        Assert.Equal(PricePushStatus.Succeeded, (await verify.PricePushes.SingleAsync()).Status);
    }

    [RequiresDockerFact]
    public async Task APriceChangedInHeadquarters_IsImported_ButNotForAProductWhosePriceWasJustDelivered()
    {
        await using var iso = await Isolated.CreateAsync(db);
        var dynamics = iso.Mock();
        var (decidedHere, _, userId) = await SeedAsync(iso.Db, "5637144001", 105m);
        var (changedThere, _, _) = await SeedAsync(iso.Db, "5637144002", 100m);
        await Confirm(iso.NewContext()).ExecuteAsync(new ConfirmRecommendationCommand(decidedHere.Id, null, userId));
        await Push(iso.NewContext(), dynamics).ExecuteAsync();
        await dynamics.GetActivePricesAsync(new[] { "5637144002" });   // "Dynamics" knows the product at 100...
        dynamics.SetPrice("5637144002", 96m);                         // ...then someone changes it in headquarters
        dynamics.SetPrice("5637144001", 100m);                        // and the channel still shows the OLD price of the other one

        var run = await Import(iso.NewContext(), dynamics).ExecuteAsync();

        Assert.Equal((1, 1), (run.Updated, run.Skipped));
        await using var verify = iso.NewContext();
        Assert.Equal(96m, (await verify.Products.SingleAsync(p => p.Id == changedThere.Id)).CurrentPrice);
        Assert.Equal(105m, (await verify.Products.SingleAsync(p => p.Id == decidedHere.Id)).CurrentPrice);   // the manager's decision stands
        Assert.Equal(AuditSource.Dynamics, (await verify.AuditLog.SingleAsync(a => a.ProductId == changedThere.Id)).Source);
    }

    [RequiresDockerFact]
    public async Task AnErpPriceThatBreaksTheRules_IsCorrectedHere_AndTheCorrectionIsWrittenBackToTheErp()
    {
        await using var iso = await Isolated.CreateAsync(db);
        var erp = iso.Mock();
        var (product, _, _) = await SeedAsync(iso.Db, "5637144003", 100m);   // cost 60, +-10% -> allowed [90, 110]
        await erp.GetActivePricesAsync(new[] { "5637144003" });             // the ERP knows the product at 100...
        erp.SetPrice("5637144003", 150m);                                   // ...then someone raises it by 50% there

        var run = await Import(iso.NewContext(), erp).ExecuteAsync();

        Assert.True(run.Succeeded);
        Assert.Equal((0, 1), (run.Updated, run.Adjusted));
        Assert.Contains("5637144003: ERP 150.00 -> 110.00", run.AdjustmentDetails);
        await using (var verify = iso.NewContext())
        {
            Assert.Equal(110m, (await verify.Products.SingleAsync(p => p.Id == product.Id)).CurrentPrice);
            Assert.Equal(AuditSource.GuardrailSystem, (await verify.AuditLog.SingleAsync(a => a.ProductId == product.Id)).Source);
            var stored = await verify.DynamicsSyncRuns.AsNoTracking().SingleAsync(r => r.Id == run.Id);
            Assert.Equal((1, run.AdjustmentDetails), (stored.Adjusted, stored.AdjustmentDetails));
        }

        var pushed = await Push(iso.NewContext(), erp).ExecuteAsync();

        Assert.Equal(1, pushed.Delivered);
        Assert.Equal(110m, (await erp.GetActivePricesAsync(new[] { "5637144003" })).Single().Price);   // the ERP is back within the rules
        var next = await Import(iso.NewContext(), erp).ExecuteAsync();
        Assert.Equal((0, 0), (next.Updated, next.Adjusted));   // and the next import agrees
    }

    [RequiresDockerFact]
    public async Task DynamicsDown_TheDecisionStands_ThePushWaits_TheImportFailsQuietly_AndThePricesAreTheLastKnownOnes()
    {
        await using var iso = await Isolated.CreateAsync(db);
        var dynamics = iso.Mock();
        var (product, _, userId) = await SeedAsync(iso.Db, "5637144001", 105m);
        dynamics.SimulateOutage = true;

        var decided = await Confirm(iso.NewContext()).ExecuteAsync(new ConfirmRecommendationCommand(product.Id, null, userId));
        var pushed = await Push(iso.NewContext(), dynamics).ExecuteAsync();
        var run = await Import(iso.NewContext(), dynamics).ExecuteAsync();

        Assert.Equal(ConfirmOutcome.Confirmed, decided.Outcome);
        Assert.Equal(1, pushed.Retrying);
        Assert.False(run.Succeeded);
        await using (var verify = iso.NewContext())
        {
            Assert.Equal(105m, (await verify.Products.SingleAsync()).CurrentPrice);
            var push = await verify.PricePushes.SingleAsync();
            Assert.Equal(PricePushStatus.Pending, push.Status);
            Assert.Contains("unreachable", push.LastError);
            Assert.True(push.NextAttemptAt > push.CreatedAt);   // backoff
        }

        // Dynamics comes back: the next run (once the backoff is over) delivers the price
        dynamics.SimulateOutage = false;
        await using (var ctx = iso.NewContext())
            await ctx.PricePushes.ExecuteUpdateAsync(s => s.SetProperty(p => p.NextAttemptAt, DateTime.UtcNow.AddSeconds(-1)));
        Assert.Equal(1, (await Push(iso.NewContext(), dynamics).ExecuteAsync()).Delivered);
        Assert.Equal(105m, (await dynamics.GetActivePricesAsync(new[] { "5637144001" })).Single().Price);
    }

    private sealed class ManualTime(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now = start;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>A Dynamics whose first send hangs until released: a slow request while another run starts.</summary>
    private sealed class SlowDynamics : IErpClient
    {
        public readonly List<decimal> Sent = new();
        public readonly TaskCompletionSource FirstSendStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource ReleaseFirstSend = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<IEnumerable<Application.Common.Models.ErpPriceDto>> GetActivePricesAsync(IEnumerable<string> ids) =>
            Task.FromResult(Enumerable.Empty<Application.Common.Models.ErpPriceDto>());

        public async Task PushRecommendedPriceAsync(string externalProductId, decimal newPrice)
        {
            if (FirstSendStarted.TrySetResult()) await ReleaseFirstSend.Task;
            lock (Sent) Sent.Add(newPrice);   // "arrives" in Dynamics when the call completes
        }
    }

    [RequiresDockerFact]
    public async Task OverlappingDeliveryRuns_NeverLetAnOlderPriceArriveAfterANewerOne()
    {
        // The interleaving found in review: run A is sending 105 slowly; the manager decides 110; run B starts meanwhile.
        await using var iso = await Isolated.CreateAsync(db);
        var time = new ManualTime(DateTimeOffset.UtcNow);
        var dynamics = new SlowDynamics();
        var (product, rec, userId) = await SeedAsync(iso.Db, "5637144001", 105m);
        PushPendingPricesUseCase Runner() => new(new PricePushRepository(iso.NewContext()), dynamics, time, Options);
        async Task DecideAsync(Guid recId, decimal price, decimal expected)
        {
            await using var ctx = iso.NewContext();
            Assert.Equal(DecisionResult.Applied, await new PriceRecommendationRepository(ctx).TryDecideAsync(new DecisionRecord(
                product.Id, recId, userId, price, AuditSource.Model, "v", time.GetUtcNow().UtcDateTime,
                ExpectedCurrentPrice: expected, PushToExternalId: product.ExternalId)));
        }

        await DecideAsync(rec.Id, 105m, expected: 100m);
        var runA = Runner().ExecuteAsync();
        await dynamics.FirstSendStarted.Task;                            // A has claimed 105 and is sending it

        var newer = SyncData.Recommendation(product.Id, 110m);
        await using (var ctx = iso.NewContext())
            await new PriceRecommendationRepository(ctx).SaveRangeAsync(new[] { newer });
        await DecideAsync(newer.Id, 110m, expected: 105m);              // supersedes the 105 push while it is in flight

        var runB = await Runner().ExecuteAsync();                        // an overlapping run: 110 must wait for A's claim
        Assert.Equal(0, runB.Attempted);

        dynamics.ReleaseFirstSend.SetResult();
        await runA;
        time.Now += Options.PushClaimDuration;                            // A's claim has passed
        Assert.Equal(1, (await Runner().ExecuteAsync()).Delivered);

        Assert.Equal(new[] { 105m, 110m }, dynamics.Sent);               // the newest price arrives last
        await using var verify = iso.NewContext();
        Assert.Equal(new[] { PricePushStatus.Superseded, PricePushStatus.Succeeded },
            (await verify.PricePushes.OrderBy(p => p.CreatedAt).ThenBy(p => p.Price).ToListAsync()).Select(p => p.Status));
    }

    [RequiresDockerFact]
    public async Task Summary_CountsUndeliveredPushes_WithTheOldestAndTheLatestError()
    {
        await using var iso = await Isolated.CreateAsync(db);
        var dynamics = iso.Mock();
        var (a, _, userId) = await SeedAsync(iso.Db, "5637144001", 105m);
        var (b, _, _) = await SeedAsync(iso.Db, "5637144002", 104m);
        var (c, _, _) = await SeedAsync(iso.Db, "5637144003", 103m);
        foreach (var product in new[] { a, b, c })
            await Confirm(iso.NewContext()).ExecuteAsync(new ConfirmRecommendationCommand(product.Id, null, userId));
        await using (var ctx = iso.NewContext())
        {
            var repo = new PricePushRepository(ctx);
            var pushes = await ctx.PricePushes.AsNoTracking().OrderBy(p => p.CreatedAt).ToListAsync();
            await repo.RecordAttemptAsync(new PushAttemptResult(pushes[0].Id, PricePushStatus.Succeeded, DateTime.UtcNow, null, null));
            await repo.RecordAttemptAsync(new PushAttemptResult(pushes[1].Id, PricePushStatus.Failed, DateTime.UtcNow, null, "Unknown product"));
        }

        await using var read = iso.NewContext();
        var summary = await new PricePushRepository(read).GetSummaryAsync();

        Assert.Equal((1, 1, "Unknown product"), (summary.Pending, summary.Failed, summary.LatestError));
        Assert.NotNull(summary.OldestUnsettledSince);
    }

    [RequiresDockerFact]
    public async Task Summary_WithNothingUndelivered_IsEmpty()
    {
        await using var iso = await Isolated.CreateAsync(db);

        Assert.Equal(PricePushSummary.Empty, await new PricePushRepository(iso.Db).GetSummaryAsync());
    }

    [RequiresDockerFact]
    public async Task SyncRuns_TheLatestAndTheLatestSuccessfulOne()
    {
        await using var iso = await Isolated.CreateAsync(db);
        var repo = new DynamicsSyncRunRepository(iso.Db);
        var t = DateTime.UtcNow;
        await repo.AddAsync(new DynamicsSyncRun { StartedAt = t.AddHours(-2), FinishedAt = t.AddHours(-2), Succeeded = true });
        await repo.AddAsync(new DynamicsSyncRun { StartedAt = t.AddHours(-1), FinishedAt = t.AddHours(-1), Succeeded = false, Error = "down" });

        Assert.Equal("down", (await repo.GetLatestAsync())!.Error);
        Assert.True((await repo.GetLatestSuccessfulAsync())!.Succeeded);
        Assert.Equal(t.AddHours(-2), (await repo.GetLatestSuccessfulAsync())!.FinishedAt, TimeSpan.FromMilliseconds(1));
    }
}
