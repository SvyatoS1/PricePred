using Microsoft.EntityFrameworkCore;
using Npgsql;
using PricePred.Domain.Entities;
using PricePred.Domain.Enums;
using PricePred.Infrastructure.Persistence.Repositories;

namespace PricePred.Infrastructure.IntegrationTests;

/// <summary>Verifies the migration against real TimescaleDB: hypertables, constraints, and the append-only AuditLog.</summary>
[Collection(DatabaseCollection.Name)]
public class DatabaseSchemaTests(DatabaseFixture db)
{
    private static Product NewProduct() => new()
    {
        Id = Guid.NewGuid(), Name = "p", Category = "toys", Cost = 70m, MinPrice = 80m, MaxPrice = 120m,
        CurrentPrice = 100m, MinMarginThreshold = 0.15m, MaxPriceChangePercent = 0.10m,
    };

    private async Task<Guid> InsertProductAsync()
    {
        await using var ctx = db.AppContext();
        var product = NewProduct();
        ctx.Products.Add(product);
        await ctx.SaveChangesAsync();
        return product.Id;
    }

    private static AuditLogEntry Entry(Guid productId) => new()
    {
        ProductId = productId, OldPrice = 100m, NewPrice = 105m, Source = AuditSource.Model,
        ModelVersion = "rf-v1-test", Timestamp = DateTime.UtcNow,
    };

    [RequiresDockerFact]
    public async Task Migration_CreatesHypertablesForTimeSeriesTables()
    {
        await using var ctx = db.OwnerContext();

        var names = await ctx.Database
            .SqlQueryRaw<string>("""SELECT hypertable_name AS "Value" FROM timescaledb_information.hypertables""")
            .ToListAsync();

        Assert.Contains("SalesRecords", names);
        Assert.Contains("CompetitorPrices", names);
    }

    [RequiresDockerFact]
    public async Task Products_RejectInvalidPriceCorridor()
    {
        await using var ctx = db.AppContext();
        var bad = NewProduct();
        bad.MinPrice = 200m; // above MaxPrice
        ctx.Products.Add(bad);

        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => ctx.SaveChangesAsync());

        Assert.Equal("23514", ((PostgresException)ex.InnerException!).SqlState); // check_violation
    }

    [RequiresDockerFact]
    public async Task AuditLog_AppRoleCanAppend()
    {
        var productId = await InsertProductAsync();
        await using var ctx = db.AppContext();

        await new AuditLogRepository(ctx).AppendAsync(Entry(productId));

        await using var verify = db.AppContext();
        Assert.Single(await verify.AuditLog.Where(a => a.ProductId == productId).ToListAsync());
    }

    [RequiresDockerFact]
    public async Task AuditLog_AppRoleCannotUpdateOrDelete_PermissionDenied()
    {
        var productId = await InsertProductAsync();
        await using (var ctx = db.AppContext()) await new AuditLogRepository(ctx).AppendAsync(Entry(productId));

        await using var update = db.AppContext();
        var updateEx = await Assert.ThrowsAsync<PostgresException>(() =>
            update.Database.ExecuteSqlInterpolatedAsync($"""UPDATE "AuditLog" SET "NewPrice" = 1 WHERE "ProductId" = {productId}"""));
        await using var delete = db.AppContext();
        var deleteEx = await Assert.ThrowsAsync<PostgresException>(() =>
            delete.Database.ExecuteSqlInterpolatedAsync($"""DELETE FROM "AuditLog" WHERE "ProductId" = {productId}"""));

        Assert.Equal("42501", updateEx.SqlState); // insufficient_privilege
        Assert.Equal("42501", deleteEx.SqlState);
    }

    [RequiresDockerFact]
    public async Task AuditLog_EvenTheOwnerCannotMutateRows_TriggerRejects()
    {
        var productId = await InsertProductAsync();
        await using (var ctx = db.AppContext()) await new AuditLogRepository(ctx).AppendAsync(Entry(productId));

        await using var owner = db.OwnerContext();
        var updateEx = await Assert.ThrowsAsync<PostgresException>(() =>
            owner.Database.ExecuteSqlInterpolatedAsync($"""UPDATE "AuditLog" SET "NewPrice" = 1 WHERE "ProductId" = {productId}"""));
        var truncateEx = await Assert.ThrowsAsync<PostgresException>(() =>
            owner.Database.ExecuteSqlRawAsync("""TRUNCATE "AuditLog" """));

        Assert.Equal("23001", updateEx.SqlState); // restrict_violation raised by the trigger
        Assert.Equal("23001", truncateEx.SqlState);
        Assert.Contains("append-only", updateEx.MessageText);
    }

    [RequiresDockerFact]
    public async Task AuditLog_RowsOutliveProducts_DeleteIsRestricted()
    {
        var productId = await InsertProductAsync();
        await using (var ctx = db.AppContext()) await new AuditLogRepository(ctx).AppendAsync(Entry(productId));

        await using var del = db.AppContext();
        var ex = await Assert.ThrowsAsync<PostgresException>(() =>
            del.Database.ExecuteSqlInterpolatedAsync($"""DELETE FROM "Products" WHERE "Id" = {productId}"""));

        Assert.Equal("23503", ex.SqlState); // foreign_key_violation
    }

    [RequiresDockerFact]
    public async Task RuntimeRole_HasNoRightsToRewriteAuditOrMigrationHistory_OrToCreateObjects()
    {
        await using var ctx = db.OwnerContext();
        async Task<bool> Has(string sql) => await ctx.Database.SqlQueryRaw<bool>(sql).SingleAsync();

        foreach (var privilege in new[] { "UPDATE", "DELETE", "TRUNCATE", "TRIGGER" })
            Assert.False(await Has($"""SELECT has_table_privilege('pricepred_app', '"AuditLog"', '{privilege}') AS "Value" """), $"AuditLog {privilege}");
        foreach (var privilege in new[] { "INSERT", "UPDATE", "DELETE" })
            Assert.False(await Has($"""SELECT has_table_privilege('pricepred_app', '"__EFMigrationsHistory"', '{privilege}') AS "Value" """), $"history {privilege}");
        Assert.False(await Has("""SELECT has_database_privilege('pricepred_app', current_database(), 'CREATE') AS "Value" """));
        Assert.False(await Has("""SELECT has_schema_privilege('pricepred_app', 'public', 'CREATE') AS "Value" """));
        Assert.True(await Has("""SELECT has_table_privilege('pricepred_app', '"AuditLog"', 'INSERT') AS "Value" """));
    }

    [RequiresDockerFact]
    public async Task OnlyOneRecommendationAwaitingReviewPerProduct_IsEnforcedByTheDatabase()
    {
        var productId = await InsertProductAsync();
        await using var ctx = db.AppContext();
        PriceRecommendation Rec(RecommendationStatus status) => new()
        {
            Id = Guid.NewGuid(), ProductId = productId, RecommendedPrice = 100m, CreatedAt = DateTime.UtcNow, Status = status,
            DecidedAt = status.IsAwaitingReview() ? null : DateTime.UtcNow,
        };
        // any number of superseded / decided rows is history and fine; one awaiting row is fine
        ctx.PriceRecommendations.AddRange(
            Rec(RecommendationStatus.PendingReview), Rec(RecommendationStatus.Superseded), Rec(RecommendationStatus.Superseded),
            Rec(RecommendationStatus.Confirmed), Rec(RecommendationStatus.ManuallyAdjusted));
        await ctx.SaveChangesAsync();

        ctx.PriceRecommendations.Add(Rec(RecommendationStatus.SystemAdjusted)); // a second awaiting one (any kind) is not
        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => ctx.SaveChangesAsync());

        Assert.Equal("23505", ((PostgresException)ex.InnerException!).SqlState); // unique_violation
    }

    [RequiresDockerFact]
    public async Task MoneyAndStateColumns_RejectGarbage()
    {
        var productId = await InsertProductAsync();
        await using var ctx = db.AppContext();

        async Task<string> SqlStateOf(FormattableString sql) =>
            (await Assert.ThrowsAsync<PostgresException>(() => ctx.Database.ExecuteSqlInterpolatedAsync(sql))).SqlState;

        Assert.Equal("23514", await SqlStateOf(
            $@"INSERT INTO ""PriceRecommendations"" (""Id"",""ProductId"",""RecommendedPrice"",""PredictedDemand"",""ElasticityCoefficient"",""Status"",""CreatedAt"") VALUES ({Guid.NewGuid()}, {productId}, 100, 1, 0, 'garbage', now())"));
        Assert.Equal("23514", await SqlStateOf(
            $@"INSERT INTO ""PriceRecommendations"" (""Id"",""ProductId"",""RecommendedPrice"",""PredictedDemand"",""ElasticityCoefficient"",""Status"",""CreatedAt"") VALUES ({Guid.NewGuid()}, {productId}, 0, 1, 0, 'Confirmed', now())"));
        Assert.Equal("23514", await SqlStateOf($@"UPDATE ""Products"" SET ""CurrentPrice"" = 0 WHERE ""Id"" = {productId}"));
        Assert.Equal("23514", await SqlStateOf(
            $@"INSERT INTO ""SalesRecords"" (""ProductId"",""SaleDate"",""Quantity"",""Price"") VALUES ({productId}, now(), 1, 0)"));
        Assert.Equal("23514", await SqlStateOf(
            $@"INSERT INTO ""AuditLog"" (""ProductId"",""OldPrice"",""NewPrice"",""Source"",""Timestamp"") VALUES ({productId}, 10, 11, 'Hacker', now())"));
    }

    [RequiresDockerFact]
    public async Task CompetitorObservation_IsIdempotent_SameObservationCannotBeInsertedTwice()
    {
        var productId = await InsertProductAsync();
        var observedAt = new DateTime(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc);
        await using var ctx = db.AppContext();
        ctx.CompetitorPrices.Add(new CompetitorPrice { ProductId = productId, CompetitorName = "A", ObservedAt = observedAt, Price = 9m });
        await ctx.SaveChangesAsync();

        ctx.CompetitorPrices.Add(new CompetitorPrice { ProductId = productId, CompetitorName = "A", ObservedAt = observedAt, Price = 9m });
        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => ctx.SaveChangesAsync());

        Assert.Equal("23505", ((PostgresException)ex.InnerException!).SqlState);
    }

    [RequiresDockerFact]
    public async Task SalesRecords_AcceptRowsAcrossManyChunks()
    {
        var productId = await InsertProductAsync();
        await using var ctx = db.AppContext();
        ctx.SalesRecords.AddRange(Enumerable.Range(0, 6).Select(i => new SalesRecord
        {
            ProductId = productId, SaleDate = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMonths(i * 2),
            Quantity = i + 1, Price = 100m,
        }));
        await ctx.SaveChangesAsync();

        await using var owner = db.OwnerContext();
        var chunks = await owner.Database
            .SqlQueryRaw<long>("""SELECT COUNT(*) AS "Value" FROM timescaledb_information.chunks WHERE hypertable_name = 'SalesRecords'""")
            .SingleAsync();
        Assert.True(chunks >= 3, $"expected data spread over several chunks, got {chunks}");
    }
}
