using Microsoft.EntityFrameworkCore;
using PricePred.Application.Recommendations;
using PricePred.Domain.Entities;
using PricePred.Domain.Enums;
using PricePred.Infrastructure.Persistence;
using PricePred.Infrastructure.Persistence.Repositories;

namespace PricePred.Infrastructure.IntegrationTests;

/// <summary>The manager's review queue and the audit read model, in an isolated database so counts are exact.</summary>
[Collection(DatabaseCollection.Name)]
public class ReviewQueueTests(DatabaseFixture db)
{
    private sealed record Seeded(AppDbContext Ctx, Product Shoes, Product Phone, Product Sofa, Product Fifty);

    private static Product NewProduct(string name, string category, decimal current) => new()
    {
        Id = Guid.NewGuid(), Name = name, Category = category, Cost = current * 0.6m, CurrentPrice = current,
        MinPrice = current * 0.8m, MaxPrice = current * 1.25m, MinMarginThreshold = 0.15m, MaxPriceChangePercent = 0.10m,
    };

    private static PriceRecommendation Rec(Guid productId, decimal price, RecommendationStatus status = RecommendationStatus.PendingReview,
        PriceBound? bound = null, int minutesAgo = 0) => new()
    {
        Id = Guid.NewGuid(), ProductId = productId, RecommendedPrice = price, PredictedDemand = 3f, ElasticityCoefficient = -1m, Status = status,
        ConstraintBound = bound, CreatedAt = DateTime.UtcNow.AddMinutes(-minutesAgo), DecidedAt = status.IsAwaitingReview() ? null : DateTime.UtcNow,
    };

    private async Task<Seeded> SeedAsync()
    {
        var ctx = await db.CreateIsolatedOwnerContextAsync();
        var shoes = NewProduct("Running Shoes", "sports", 100m);
        var phone = NewProduct("Phone Case", "electronics", 50m);
        var sofa = NewProduct("Sofa 3-seat", "furniture", 1000m);
        var fifty = NewProduct("50%_off Sale Item", "sports", 20m);
        ctx.Products.AddRange(shoes, phone, sofa, fifty);
        await ctx.SaveChangesAsync();
        ctx.PriceRecommendations.AddRange(
            Rec(shoes.Id, 110m, bound: PriceBound.Upper, minutesAgo: 30),                      // +10%
            Rec(phone.Id, 52.5m, RecommendationStatus.SystemAdjusted, minutesAgo: 20),         // +5%
            Rec(sofa.Id, 980m, bound: PriceBound.Lower, minutesAgo: 10),                       // -2%
            Rec(fifty.Id, 20.2m, minutesAgo: 5),                                               // +1%
            Rec(shoes.Id, 105m, RecommendationStatus.Superseded, minutesAgo: 60),              // history: must not appear
            Rec(sofa.Id, 900m, RecommendationStatus.Confirmed, minutesAgo: 90));               // decided: must not appear
        await ctx.SaveChangesAsync();
        ctx.ChangeTracker.Clear();
        return new Seeded(ctx, shoes, phone, sofa, fifty);
    }

    private static Task<PagedResult<PendingRecommendationItem>> Query(AppDbContext ctx, PendingQuery q) =>
        new RecommendationQueries(ctx).GetPendingAsync(q);

    [RequiresDockerFact]
    public async Task Pending_ListsOnlyRecommendationsAwaitingReview_LargestChangeFirst()
    {
        var s = await SeedAsync();
        await using var _ = s.Ctx;

        var page = await Query(s.Ctx, new PendingQuery());

        Assert.Equal(4, page.Total);
        Assert.Equal(new[] { s.Shoes.Id, s.Phone.Id, s.Sofa.Id, s.Fifty.Id }, page.Items.Select(i => i.ProductId)); // +10%, +5%, -2%, +1%
        Assert.DoesNotContain(page.Items, i => i.Status is RecommendationStatus.Superseded or RecommendationStatus.Confirmed);
    }

    [RequiresDockerFact]
    public async Task Pending_ItemsCarryTheFieldsTheDashboardShows()
    {
        var s = await SeedAsync();
        await using var _ = s.Ctx;

        var shoes = (await Query(s.Ctx, new PendingQuery(Search: "running"))).Items.Single();

        Assert.Equal((s.Shoes.Name, s.Shoes.Category, 100m, 110m), (shoes.ProductName, shoes.Category, shoes.CurrentPrice, shoes.RecommendedPrice));
        Assert.True(shoes.IsConstraintBinding);
        Assert.Equal(PriceBound.Upper, shoes.ConstraintBound);
        Assert.Equal(0.10m, shoes.ChangeFraction);
    }

    [RequiresDockerFact]
    public async Task Pending_SearchIsCaseInsensitive_AndWildcardsAreMatchedLiterally()
    {
        var s = await SeedAsync();
        await using var _ = s.Ctx;

        Assert.Equal(new[] { s.Phone.Id }, (await Query(s.Ctx, new PendingQuery(Search: "PHONE"))).Items.Select(i => i.ProductId));
        // "%_" would match everything if it were treated as a wildcard; escaped it only matches the product literally named so
        Assert.Equal(new[] { s.Fifty.Id }, (await Query(s.Ctx, new PendingQuery(Search: "50%_off"))).Items.Select(i => i.ProductId));
        var percentOnly = (await Query(s.Ctx, new PendingQuery(Search: "%"))).Items;
        Assert.Equal(s.Fifty.Id, Assert.Single(percentOnly).ProductId);   // "%" is a literal here, not "match everything"
    }

    [RequiresDockerFact]
    public async Task Pending_ExcludesRecommendationsOfDeactivatedProducts()
    {
        var s = await SeedAsync();
        await using var _ = s.Ctx;
        var sofa = await s.Ctx.Products.SingleAsync(p => p.Id == s.Sofa.Id);
        sofa.IsActive = false;
        await s.Ctx.SaveChangesAsync();

        var page = await Query(s.Ctx, new PendingQuery());

        Assert.Equal(3, page.Total);
        Assert.DoesNotContain(page.Items, i => i.ProductId == s.Sofa.Id);
    }

    [RequiresDockerFact]
    public async Task Pending_AbsurdPageNumbers_DoNotBecomeANegativeOffset()
    {
        var s = await SeedAsync();
        await using var _ = s.Ctx;

        var page = await Query(s.Ctx, new PendingQuery(Page: int.MaxValue, PageSize: int.MaxValue));

        Assert.Empty(page.Items);                     // far beyond the last page: empty, not a database error
        Assert.Equal(4, page.Total);
    }

    [RequiresDockerFact]
    public async Task Pending_FiltersByCategoryAndByConstraintBinding()
    {
        var s = await SeedAsync();
        await using var _ = s.Ctx;

        Assert.Equal(2, (await Query(s.Ctx, new PendingQuery(Category: "sports"))).Total);
        var binding = await Query(s.Ctx, new PendingQuery(OnlyConstraintBinding: true));
        Assert.Equal(new[] { s.Shoes.Id, s.Sofa.Id }, binding.Items.Select(i => i.ProductId));
        Assert.Equal(1, (await Query(s.Ctx, new PendingQuery(Category: "sports", OnlyConstraintBinding: true))).Total);
    }

    [RequiresDockerFact]
    public async Task Pending_SupportsOtherSortOrders()
    {
        var s = await SeedAsync();
        await using var _ = s.Ctx;

        Assert.Equal(new[] { "50%_off Sale Item", "Phone Case", "Running Shoes", "Sofa 3-seat" },
            (await Query(s.Ctx, new PendingQuery(Sort: PendingSort.Name))).Items.Select(i => i.ProductName));
        Assert.Equal(s.Fifty.Id, (await Query(s.Ctx, new PendingQuery(Sort: PendingSort.Newest))).Items.First().ProductId);
    }

    [RequiresDockerFact]
    public async Task Pending_PagingReturnsTheRightSliceAndTotals_AndClampsAbsurdInput()
    {
        var s = await SeedAsync();
        await using var _ = s.Ctx;

        var second = await Query(s.Ctx, new PendingQuery(Page: 2, PageSize: 3));
        Assert.Equal((4, 2, 3, 2), (second.Total, second.Page, second.PageSize, second.TotalPages));
        Assert.Single(second.Items);

        var clamped = await Query(s.Ctx, new PendingQuery(Page: -4, PageSize: 100_000));
        Assert.Equal((1, PendingQuery.MaxPageSize), (clamped.Page, clamped.PageSize));
        Assert.Equal(4, clamped.Items.Count);

        Assert.Empty((await Query(s.Ctx, new PendingQuery(Page: 50))).Items); // beyond the last page: empty, not an error
    }

    [RequiresDockerFact]
    public async Task Categories_AreDistinctSortedAndOnlyForActiveProducts()
    {
        var s = await SeedAsync();
        await using var _ = s.Ctx;
        s.Ctx.Products.Add(new Product
        {
            Id = Guid.NewGuid(), Name = "retired", Category = "zzz-inactive", Cost = 1, CurrentPrice = 2, MinPrice = 1, MaxPrice = 3,
            MinMarginThreshold = 0.1m, MaxPriceChangePercent = 0.1m, IsActive = false,
        });
        await s.Ctx.SaveChangesAsync();

        var categories = await new RecommendationQueries(s.Ctx).GetCategoriesAsync();

        Assert.Equal(new[] { "electronics", "furniture", "sports" }, categories);
    }

    // ---------------------------------------------------------------- audit read model
    [RequiresDockerFact]
    public async Task AuditHistory_IsNewestFirstWithTheActingUsersEmail_AndModelEntriesHaveNone()
    {
        var s = await SeedAsync();
        await using var _ = s.Ctx;
        var user = new User { Id = Guid.NewGuid(), Email = "manager@pricepred.local", PasswordHash = "x", Role = UserRole.PricingManager };
        s.Ctx.Users.Add(user);
        await s.Ctx.SaveChangesAsync();
        var t = DateTime.UtcNow;
        s.Ctx.AuditLog.AddRange(
            new AuditLogEntry { ProductId = s.Shoes.Id, OldPrice = 100m, NewPrice = 105m, Source = AuditSource.Model, ModelVersion = "rf-v2-x", Timestamp = t.AddHours(-2) },
            new AuditLogEntry { ProductId = s.Shoes.Id, OldPrice = 105m, NewPrice = 108m, Source = AuditSource.Manager, UserId = user.Id, Timestamp = t.AddHours(-1) },
            new AuditLogEntry { ProductId = s.Phone.Id, OldPrice = 50m, NewPrice = 51m, Source = AuditSource.Model, Timestamp = t });
        await s.Ctx.SaveChangesAsync();

        var history = await new AuditLogRepository(s.Ctx).GetForProductAsync(s.Shoes.Id);

        Assert.Equal(new[] { 108m, 105m }, history.Select(h => h.NewPrice));       // newest first, other products excluded
        Assert.Equal("manager@pricepred.local", history[0].UserEmail);
        Assert.Null(history[1].UserEmail);
        Assert.Equal(AuditSource.Manager, history[0].Source);
    }

    [RequiresDockerFact]
    public async Task AuditHistory_TakeIsClamped_AndUnknownProductIsEmpty()
    {
        var s = await SeedAsync();
        await using var _ = s.Ctx;
        s.Ctx.AuditLog.AddRange(Enumerable.Range(0, 5).Select(i => new AuditLogEntry
        {
            ProductId = s.Shoes.Id, OldPrice = 100m + i, NewPrice = 101m + i, Source = AuditSource.Model, Timestamp = DateTime.UtcNow.AddMinutes(-i),
        }));
        await s.Ctx.SaveChangesAsync();
        var repo = new AuditLogRepository(s.Ctx);

        Assert.Equal(2, (await repo.GetForProductAsync(s.Shoes.Id, take: 2)).Count);
        Assert.Single(await repo.GetForProductAsync(s.Shoes.Id, take: 0));   // clamped up to 1
        Assert.Equal(5, (await repo.GetForProductAsync(s.Shoes.Id, take: 99_999)).Count);
        Assert.Empty(await repo.GetForProductAsync(Guid.NewGuid()));
    }
}
