using Microsoft.EntityFrameworkCore;
using PricePred.Application.Common.Interfaces;
using PricePred.Domain.Entities;
using PricePred.Domain.Enums;
using PricePred.Infrastructure.Persistence.Repositories;

namespace PricePred.Infrastructure.IntegrationTests;

[Collection(DatabaseCollection.Name)]
public class RepositoryTests(DatabaseFixture db)
{
    private async Task<Product> AddProductAsync(bool active = true)
    {
        await using var ctx = db.AppContext();
        var product = new Product
        {
            Id = Guid.NewGuid(), Name = "p", Category = "toys", Cost = 70m, MinPrice = 80m, MaxPrice = 120m,
            CurrentPrice = 100m, MinMarginThreshold = 0.15m, MaxPriceChangePercent = 0.10m, IsActive = active,
        };
        ctx.Products.Add(product);
        await ctx.SaveChangesAsync();
        return product;
    }

    private async Task<Guid> AddUserAsync()
    {
        await using var ctx = db.AppContext();
        var user = new User { Id = Guid.NewGuid(), Email = $"{Guid.NewGuid():N}@test.local", PasswordHash = "x", Role = UserRole.PricingManager };
        ctx.Users.Add(user);
        await ctx.SaveChangesAsync();
        return user.Id;
    }

    private static PriceRecommendation Rec(Guid productId, decimal price, DateTime createdAt,
        RecommendationStatus status = RecommendationStatus.PendingReview) => new()
    {
        Id = Guid.NewGuid(), ProductId = productId, RecommendedPrice = price, PredictedDemand = 3.5f,
        ElasticityCoefficient = -1.2m, ShapValuesJson = """{"shap":{"price":0.1},"constraint":{"isBinding":false}}""",
        ModelVersion = "rf-v1-test", Status = status, CreatedAt = createdAt,
        // a manager decision, or being superseded, is what takes a recommendation out of the review queue
        DecidedAt = status.IsAwaitingReview() ? null : createdAt,
    };

    private async Task SaveAsync(params PriceRecommendation[] recs)
    {
        await using var ctx = db.AppContext();
        await new PriceRecommendationRepository(ctx).SaveRangeAsync(recs);
    }

    private async Task<List<PriceRecommendation>> AllForAsync(Guid productId)
    {
        await using var ctx = db.AppContext();
        return await ctx.PriceRecommendations.AsNoTracking().Where(r => r.ProductId == productId).OrderBy(r => r.CreatedAt).ToListAsync();
    }

    // ---------------------------------------------------------------- products
    [RequiresDockerFact]
    public async Task GetActiveProducts_ExcludesInactive()
    {
        var active = await AddProductAsync();
        var inactive = await AddProductAsync(active: false);
        await using var ctx = db.AppContext();

        var ids = (await new ProductRepository(ctx).GetActiveProductsAsync()).Select(p => p.Id).ToList();

        Assert.Contains(active.Id, ids);
        Assert.DoesNotContain(inactive.Id, ids);
    }

    [RequiresDockerFact]
    public async Task GetById_ReturnsProductOrNull()
    {
        var product = await AddProductAsync();
        await using var ctx = db.AppContext();
        var repo = new ProductRepository(ctx);

        Assert.Equal(product.CurrentPrice, (await repo.GetByIdAsync(product.Id))!.CurrentPrice);
        Assert.Null(await repo.GetByIdAsync(Guid.NewGuid()));
    }

    // ---------------------------------------------------------------- saving / superseding
    [RequiresDockerFact]
    public async Task SaveRange_PersistsAllFieldsIncludingJsonbExplanationAndConstraintBound()
    {
        var product = await AddProductAsync();
        var rec = Rec(product.Id, 105m, DateTime.UtcNow);
        rec.ConstraintBound = PriceBound.Upper;
        rec.BasePrice = 98.7654m;
        await SaveAsync(rec);

        await using var verify = db.AppContext();
        var stored = await new PriceRecommendationRepository(verify).GetPendingForProductAsync(product.Id);

        Assert.NotNull(stored);
        Assert.Equal(105m, stored.RecommendedPrice);
        Assert.Equal(3.5f, stored.PredictedDemand);
        Assert.Equal(-1.2m, stored.ElasticityCoefficient);
        Assert.Equal("rf-v1-test", stored.ModelVersion);
        Assert.Equal(PriceBound.Upper, stored.ConstraintBound);
        Assert.Equal(98.7654m, stored.BasePrice);   // the price it was calculated from, kept for audit
        Assert.True(stored.IsConstraintBinding);
        Assert.Contains("\"constraint\"", stored.ShapValuesJson);
    }

    [RequiresDockerFact]
    public async Task SaveRange_SupersedesThePreviousPendingRecommendation_InsteadOfDeletingIt()
    {
        var product = await AddProductAsync();
        var old = Rec(product.Id, 101m, DateTime.UtcNow.AddDays(-1));
        await SaveAsync(old);
        var fresh = Rec(product.Id, 102m, DateTime.UtcNow);
        await SaveAsync(fresh);

        var all = await AllForAsync(product.Id);

        Assert.Equal(2, all.Count); // nothing was deleted
        var superseded = all.Single(r => r.Id == old.Id);
        Assert.Equal(RecommendationStatus.Superseded, superseded.Status);
        Assert.Equal(101m, superseded.RecommendedPrice);   // content preserved for audit/analysis
        Assert.Equal(0.1, System.Text.Json.JsonDocument.Parse(superseded.ShapValuesJson!).RootElement
            .GetProperty("shap").GetProperty("price").GetDouble()); // jsonb normalizes whitespace, so compare the content
        Assert.NotNull(superseded.DecidedAt);               // when it left the review queue
        Assert.Null(superseded.DecidedByUserId);            // a system transition, not a manager decision
        Assert.Equal(RecommendationStatus.PendingReview, all.Single(r => r.Id == fresh.Id).Status);
    }

    [RequiresDockerFact]
    public async Task SaveRange_AlsoSupersedesAnAwaitingSystemAdjustedRecommendation()
    {
        var product = await AddProductAsync();
        var old = Rec(product.Id, 101m, DateTime.UtcNow.AddDays(-1), RecommendationStatus.SystemAdjusted);
        await SaveAsync(old);
        await SaveAsync(Rec(product.Id, 102m, DateTime.UtcNow));

        var all = await AllForAsync(product.Id);

        Assert.Equal(RecommendationStatus.Superseded, all.Single(r => r.Id == old.Id).Status);
    }

    [RequiresDockerFact]
    public async Task SaveRange_LeavesDecidedRecommendationsUntouched()
    {
        var product = await AddProductAsync();
        var confirmed = Rec(product.Id, 101m, DateTime.UtcNow.AddDays(-2), RecommendationStatus.Confirmed);
        var adjusted = Rec(product.Id, 99m, DateTime.UtcNow.AddDays(-1), RecommendationStatus.ManuallyAdjusted);
        await using (var ctx = db.AppContext()) { ctx.PriceRecommendations.AddRange(confirmed, adjusted); await ctx.SaveChangesAsync(); }
        await SaveAsync(Rec(product.Id, 102m, DateTime.UtcNow));

        var all = await AllForAsync(product.Id);

        Assert.Equal(RecommendationStatus.Confirmed, all.Single(r => r.Id == confirmed.Id).Status);
        Assert.Equal(RecommendationStatus.ManuallyAdjusted, all.Single(r => r.Id == adjusted.Id).Status);
        Assert.Equal(3, all.Count);
    }

    [RequiresDockerFact]
    public async Task SaveRange_OnlyTouchesProductsInTheBatch()
    {
        var a = await AddProductAsync();
        var b = await AddProductAsync();
        await SaveAsync(Rec(a.Id, 101m, DateTime.UtcNow), Rec(b.Id, 201m, DateTime.UtcNow));
        await SaveAsync(Rec(a.Id, 102m, DateTime.UtcNow));

        await using var verify = db.AppContext();
        var repo = new PriceRecommendationRepository(verify);

        Assert.Equal(102m, (await repo.GetPendingForProductAsync(a.Id))!.RecommendedPrice);
        Assert.Equal(201m, (await repo.GetPendingForProductAsync(b.Id))!.RecommendedPrice);
        Assert.Single(await AllForAsync(b.Id)); // b was never superseded
    }

    [RequiresDockerFact]
    public async Task SaveRange_NeverDecreasesTheNumberOfRows_NoCodePathDeletesOnSupersede()
    {
        var product = await AddProductAsync();
        var counts = new List<int>();
        for (var i = 0; i < 5; i++)
        {
            await SaveAsync(Rec(product.Id, 100m + i, DateTime.UtcNow.AddMinutes(i)));
            counts.Add((await AllForAsync(product.Id)).Count);
        }

        Assert.Equal(new[] { 1, 2, 3, 4, 5 }, counts);
        Assert.Equal(4, (await AllForAsync(product.Id)).Count(r => r.Status == RecommendationStatus.Superseded));
    }

    [RequiresDockerFact]
    public async Task SaveRange_ConcurrentRunsForTheSameProducts_QueueUpAndLeaveExactlyOneAwaitingRowEach()
    {
        var products = new[] { await AddProductAsync(), await AddProductAsync(), await AddProductAsync() };

        async Task RunAsync(decimal price)
        {
            await using var ctx = db.AppContext();
            await new PriceRecommendationRepository(ctx).SaveRangeAsync(
                products.Select(p => Rec(p.Id, price, DateTime.UtcNow)).ToArray());
        }

        await Task.WhenAll(Enumerable.Range(0, 6).Select(i => RunAsync(100m + i))); // must not throw a unique violation

        foreach (var product in products)
        {
            var all = await AllForAsync(product.Id);
            Assert.Equal(6, all.Count);                                              // nothing lost
            Assert.Single(all, r => r.IsAwaitingReview);                             // exactly one current
            Assert.Equal(5, all.Count(r => r.Status == RecommendationStatus.Superseded));
        }
    }

    [RequiresDockerFact]
    public async Task SaveRange_DetachesWhatItAdded_SoTheContextStaysReusable()
    {
        var product = await AddProductAsync();
        await using var ctx = db.AppContext();
        var tracked = await ctx.Products.FirstAsync(p => p.Id == product.Id); // unrelated tracked entity must survive
        var rec = Rec(product.Id, 101m, DateTime.UtcNow);

        await new PriceRecommendationRepository(ctx).SaveRangeAsync(new[] { rec });

        Assert.Equal(EntityState.Detached, ctx.Entry(rec).State);
        Assert.Equal(EntityState.Unchanged, ctx.Entry(tracked).State);
    }

    [RequiresDockerFact]
    public async Task SaveRange_PersistsGuardrailReason()
    {
        var product = await AddProductAsync();
        var rec = Rec(product.Id, 110m, DateTime.UtcNow, RecommendationStatus.SystemAdjusted);
        rec.GuardrailReason = "Constraints conflict";
        await SaveAsync(rec);

        await using var verify = db.AppContext();
        Assert.Equal("Constraints conflict", (await new PriceRecommendationRepository(verify).GetPendingForProductAsync(product.Id))!.GuardrailReason);
    }

    [RequiresDockerFact]
    public async Task SaveRange_Empty_IsANoOp()
    {
        await using var ctx = db.AppContext();

        await new PriceRecommendationRepository(ctx).SaveRangeAsync(Array.Empty<PriceRecommendation>());
    }

    // ---------------------------------------------------------------- queries
    [RequiresDockerFact]
    public async Task GetPending_ReturnsOnlyTheNewestRecommendation()
    {
        var product = await AddProductAsync();
        await SaveAsync(Rec(product.Id, 101m, DateTime.UtcNow.AddMinutes(-3)));
        await SaveAsync(Rec(product.Id, 102m, DateTime.UtcNow.AddMinutes(-2)));
        var newest = Rec(product.Id, 103m, DateTime.UtcNow.AddMinutes(-1));
        await SaveAsync(newest);

        await using var ctx = db.AppContext();
        var pending = await new PriceRecommendationRepository(ctx).GetPendingForProductAsync(product.Id);

        Assert.Equal(newest.Id, pending!.Id);
        Assert.Equal(103m, pending.RecommendedPrice);
    }

    [RequiresDockerFact]
    public async Task GetPending_IgnoresSupersededAndDecidedRecommendations()
    {
        var product = await AddProductAsync();
        await using (var ctx = db.AppContext())
        {
            ctx.PriceRecommendations.AddRange(
                Rec(product.Id, 101m, DateTime.UtcNow.AddDays(-3), RecommendationStatus.Superseded),
                Rec(product.Id, 102m, DateTime.UtcNow.AddDays(-2), RecommendationStatus.Confirmed),
                Rec(product.Id, 103m, DateTime.UtcNow.AddDays(-1), RecommendationStatus.ManuallyAdjusted));
            await ctx.SaveChangesAsync();
        }
        await using var read = db.AppContext();

        Assert.Null(await new PriceRecommendationRepository(read).GetPendingForProductAsync(product.Id));
    }

    [RequiresDockerFact]
    public async Task GetHistory_ReturnsEveryRecommendationNewestFirst_IncludingSuperseded()
    {
        var product = await AddProductAsync();
        await SaveAsync(Rec(product.Id, 101m, DateTime.UtcNow.AddMinutes(-3)));
        await SaveAsync(Rec(product.Id, 102m, DateTime.UtcNow.AddMinutes(-2)));
        await SaveAsync(Rec(product.Id, 103m, DateTime.UtcNow.AddMinutes(-1)));

        await using var ctx = db.AppContext();
        var history = await new PriceRecommendationRepository(ctx).GetHistoryForProductAsync(product.Id);

        Assert.Equal(new[] { 103m, 102m, 101m }, history.Select(r => r.RecommendedPrice));
        Assert.Equal(
            new[] { RecommendationStatus.PendingReview, RecommendationStatus.Superseded, RecommendationStatus.Superseded },
            history.Select(r => r.Status));
    }

    [RequiresDockerFact]
    public async Task GetHistory_IsBounded_NewestKept_AndTakeIsClamped()
    {
        var product = await AddProductAsync();
        for (var i = 0; i < 6; i++) await SaveAsync(Rec(product.Id, 100m + i, DateTime.UtcNow.AddMinutes(i)));
        await using var ctx = db.AppContext();
        var repo = new PriceRecommendationRepository(ctx);

        var newest3 = await repo.GetHistoryForProductAsync(product.Id, take: 3);
        Assert.Equal(new[] { 105m, 104m, 103m }, newest3.Select(r => r.RecommendedPrice));
        Assert.Single(await repo.GetHistoryForProductAsync(product.Id, take: 0));            // clamped up to 1
        Assert.Equal(6, (await repo.GetHistoryForProductAsync(product.Id, take: 1_000_000)).Count); // clamped down, still everything we have
    }

    [RequiresDockerFact]
    public async Task TryDecide_KeepingTheCurrentPrice_IsRecordedOnTheRecommendationButNotAsAPriceChange()
    {
        var product = await AddProductAsync();          // current price 100
        var userId = await AddUserAsync();
        var rec = Rec(product.Id, 100m, DateTime.UtcNow);
        await SaveAsync(rec);

        await using (var ctx = db.AppContext())
            Assert.Equal(DecisionResult.Applied, await new PriceRecommendationRepository(ctx).TryDecideAsync(
                new DecisionRecord(product.Id, rec.Id, userId, 100m, AuditSource.Manager, null, DateTime.UtcNow, RecommendationStatus.ManuallyAdjusted)));

        await using var verify = db.AppContext();
        Assert.Equal(RecommendationStatus.ManuallyAdjusted, (await verify.PriceRecommendations.AsNoTracking().SingleAsync(r => r.Id == rec.Id)).Status);
        Assert.Empty(await verify.AuditLog.Where(a => a.ProductId == product.Id).ToListAsync());   // no price changed: nothing to audit
    }

    [RequiresDockerFact]
    public async Task GetLatestForProducts_ReturnsNewestNonSupersededPerProduct()
    {
        var a = await AddProductAsync();
        var b = await AddProductAsync();
        await using (var ctx = db.AppContext())
        {
            ctx.PriceRecommendations.AddRange(
                Rec(a.Id, 101m, DateTime.UtcNow.AddDays(-3), RecommendationStatus.Confirmed),
                Rec(a.Id, 102m, DateTime.UtcNow.AddDays(-1), RecommendationStatus.ManuallyAdjusted),
                Rec(a.Id, 999m, DateTime.UtcNow, RecommendationStatus.Superseded), // newest, but superseded: not a fallback
                Rec(b.Id, 201m, DateTime.UtcNow.AddDays(-5), RecommendationStatus.Confirmed));
            await ctx.SaveChangesAsync();
        }

        await using var verify = db.AppContext();
        var latest = await new PriceRecommendationRepository(verify)
            .GetLatestForProductsAsync(new[] { a.Id, b.Id, Guid.NewGuid() });

        Assert.Equal(2, latest.Count);
        Assert.Equal(102m, latest[a.Id].RecommendedPrice);
        Assert.Equal(201m, latest[b.Id].RecommendedPrice);
    }

    // ---------------------------------------------------------------- confirmation
    [RequiresDockerFact]
    public async Task TryConfirm_ConfirmsAppliesThePriceAndAppendsOneAuditRow_Atomically()
    {
        var product = await AddProductAsync();
        var userId = await AddUserAsync();
        var rec = Rec(product.Id, 105m, DateTime.UtcNow);
        await SaveAsync(rec);
        var at = DateTime.UtcNow;

        await using (var ctx = db.AppContext())
        {
            var ok = await new PriceRecommendationRepository(ctx).TryDecideAsync(
                new DecisionRecord(product.Id, rec.Id, userId, 105m, AuditSource.Model, "rf-v1-test", at));
            Assert.Equal(DecisionResult.Applied, ok);
        }

        await using var verify = db.AppContext();
        var stored = await verify.PriceRecommendations.AsNoTracking().SingleAsync(r => r.Id == rec.Id);
        Assert.Equal(RecommendationStatus.Confirmed, stored.Status);
        Assert.Equal(userId, stored.DecidedByUserId);
        Assert.NotNull(stored.DecidedAt);
        Assert.Equal(105m, (await verify.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).CurrentPrice);
        var audit = await verify.AuditLog.AsNoTracking().SingleAsync(a => a.ProductId == product.Id);
        Assert.Equal((100m, 105m, AuditSource.Model, userId, "rf-v1-test"), (audit.OldPrice, audit.NewPrice, audit.Source, audit.UserId, audit.ModelVersion));
    }

    [RequiresDockerFact]
    public async Task TryDecide_ConfirmedStoresTheAppliedPrice_ManualAdjustmentStoresTheManagersOwn()
    {
        var product = await AddProductAsync();
        var userId = await AddUserAsync();
        var confirmedRec = Rec(product.Id, 105m, DateTime.UtcNow);
        await SaveAsync(confirmedRec);
        await using (var ctx = db.AppContext())
            Assert.Equal(DecisionResult.Applied, await new PriceRecommendationRepository(ctx).TryDecideAsync(
                new DecisionRecord(product.Id, confirmedRec.Id, userId, 105m, AuditSource.Model, "v", DateTime.UtcNow)));

        var manualRec = Rec(product.Id, 108m, DateTime.UtcNow.AddMinutes(1));
        await SaveAsync(manualRec);
        await using (var ctx = db.AppContext())
            Assert.Equal(DecisionResult.Applied, await new PriceRecommendationRepository(ctx).TryDecideAsync(
                new DecisionRecord(product.Id, manualRec.Id, userId, 103.5m, AuditSource.Manager, "v", DateTime.UtcNow, RecommendationStatus.ManuallyAdjusted)));

        await using var verify = db.AppContext();
        var a = await verify.PriceRecommendations.AsNoTracking().SingleAsync(r => r.Id == confirmedRec.Id);
        var b = await verify.PriceRecommendations.AsNoTracking().SingleAsync(r => r.Id == manualRec.Id);
        Assert.Equal((RecommendationStatus.Confirmed, 105m), (a.Status, a.DecidedPrice));
        Assert.Equal((RecommendationStatus.ManuallyAdjusted, 103.5m, 108m), (b.Status, b.DecidedPrice, b.RecommendedPrice)); // deviation preserved
        var audit = await verify.AuditLog.AsNoTracking().Where(x => x.ProductId == product.Id).OrderBy(x => x.Id).ToListAsync();
        Assert.Equal(new[] { AuditSource.Model, AuditSource.Manager }, audit.Select(x => x.Source));
        Assert.Equal((105m, 103.5m), (audit[1].OldPrice, audit[1].NewPrice));
        Assert.Equal(103.5m, (await verify.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).CurrentPrice);
    }

    [RequiresDockerFact]
    public async Task TryDecide_OutcomeMustBeAConfirmedOrManualDecision()
    {
        var product = await AddProductAsync();
        await using var ctx = db.AppContext();

        await Assert.ThrowsAsync<ArgumentException>(() => new PriceRecommendationRepository(ctx).TryDecideAsync(
            new DecisionRecord(product.Id, Guid.NewGuid(), Guid.NewGuid(), 100m, AuditSource.Model, null, DateTime.UtcNow, RecommendationStatus.Superseded)));
    }

    [RequiresDockerFact]
    public async Task TryConfirm_RecommendationAlreadySuperseded_ReturnsFalseAndChangesNothing()
    {
        var product = await AddProductAsync();
        var userId = await AddUserAsync();
        var stale = Rec(product.Id, 105m, DateTime.UtcNow.AddMinutes(-1));
        await SaveAsync(stale);
        await SaveAsync(Rec(product.Id, 106m, DateTime.UtcNow)); // supersedes `stale`

        await using (var ctx = db.AppContext())
        {
            var ok = await new PriceRecommendationRepository(ctx).TryDecideAsync(
                new DecisionRecord(product.Id, stale.Id, userId, 105m, AuditSource.Model, null, DateTime.UtcNow));
            Assert.Equal(DecisionResult.NotAwaitingReview, ok);
        }

        await using var verify = db.AppContext();
        Assert.Equal(100m, (await verify.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).CurrentPrice);
        Assert.Empty(await verify.AuditLog.Where(a => a.ProductId == product.Id).ToListAsync());
        Assert.Equal(RecommendationStatus.Superseded, (await verify.PriceRecommendations.AsNoTracking().SingleAsync(r => r.Id == stale.Id)).Status);
    }

    [RequiresDockerFact]
    public async Task TryConfirm_FailureHalfWay_RollsBackEverything()
    {
        var product = await AddProductAsync();
        var rec = Rec(product.Id, 105m, DateTime.UtcNow);
        await SaveAsync(rec);

        await using (var ctx = db.AppContext())
        {
            // unknown user violates the DecidedByUserId foreign key
            await Assert.ThrowsAnyAsync<Exception>(() => new PriceRecommendationRepository(ctx).TryDecideAsync(
                new DecisionRecord(product.Id, rec.Id, Guid.NewGuid(), 105m, AuditSource.Model, null, DateTime.UtcNow)));
        }

        await using var verify = db.AppContext();
        Assert.Equal(RecommendationStatus.PendingReview, (await verify.PriceRecommendations.AsNoTracking().SingleAsync(r => r.Id == rec.Id)).Status);
        Assert.Equal(100m, (await verify.Products.AsNoTracking().SingleAsync(p => p.Id == product.Id)).CurrentPrice);
        Assert.Empty(await verify.AuditLog.Where(a => a.ProductId == product.Id).ToListAsync());
    }

    [RequiresDockerFact]
    public async Task TryConfirm_TwoConcurrentConfirmations_ExactlyOneWinsAndOneAuditRowExists()
    {
        var product = await AddProductAsync();
        var userId = await AddUserAsync();
        var rec = Rec(product.Id, 105m, DateTime.UtcNow);
        await SaveAsync(rec);

        async Task<DecisionResult> ConfirmAsync()
        {
            await using var ctx = db.AppContext();
            return await new PriceRecommendationRepository(ctx).TryDecideAsync(
                new DecisionRecord(product.Id, rec.Id, userId, 105m, AuditSource.Model, null, DateTime.UtcNow));
        }

        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => ConfirmAsync()));

        Assert.Equal(1, results.Count(r => r == DecisionResult.Applied));
        await using var verify = db.AppContext();
        Assert.Single(await verify.AuditLog.Where(a => a.ProductId == product.Id).ToListAsync());
    }
}
