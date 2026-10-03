using Microsoft.EntityFrameworkCore;
using PricePred.Infrastructure.Seeding;

namespace PricePred.Infrastructure.IntegrationTests;

public class CsvReaderTests
{
    [Fact]
    public void SplitLine_HandlesQuotedCommasAndEscapedQuotes()
    {
        var fields = CsvReader.SplitLine(@"a,""b,c"",""say """"hi"""""",,d");

        Assert.Equal(new[] { "a", "b,c", "say \"hi\"", "", "d" }, fields);
    }

    [Fact]
    public void Read_MapsHeaderToFieldsAndRejectsRaggedRows()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "id,name\n1,Alpha\n2,\"Be,ta\"\n");
            var rows = CsvReader.Read(path).ToList();
            Assert.Equal("Be,ta", rows[1]["name"]);

            File.WriteAllText(path, "id,name\n1\n");
            Assert.Throws<InvalidDataException>(() => CsvReader.Read(path).ToList());
        }
        finally { File.Delete(path); }
    }
}

public class YearShiftTests
{
    [Theory]
    [InlineData("2018-08-01", "2026-10-03", 8)]  // 2026-08-01 is in the past
    [InlineData("2018-11-15", "2026-10-03", 7)]  // +8y would be 2026-11-15: future, so only +7
    [InlineData("2026-05-01", "2026-10-03", 0)]  // already recent
    [InlineData("2030-01-01", "2026-10-03", 0)]  // never shifts backwards
    public void YearsToShift_LandsNewestRecordAsRecentAsPossibleWithoutBeingInTheFuture(string newest, string today, int expected)
    {
        Assert.Equal(expected, OlistSeeder.YearsToShift(DateTime.Parse(newest), DateOnly.Parse(today)));
    }
}

[Collection(DatabaseCollection.Name)]
public class OlistSeederTests(DatabaseFixture db)
{
    private static string WriteCsvs()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        File.WriteAllText(Path.Combine(dir, "products.csv"), string.Join('\n',
            "external_id,name,category,cost,min_price,max_price,current_price,min_margin_threshold,max_price_change_percent",
            "olist-A,Product A,toys,50.00,64.00,125.00,100.00,0.15,0.10",
            "olist-B,\"Product, B\",health_beauty,20.00,23.53,40.00,30.00,0.15,0.10") + "\n");
        File.WriteAllText(Path.Combine(dir, "sales_monthly.csv"), string.Join('\n',
            "product_id,sale_month,quantity,price,category",
            "olist-A,2018-07-01,5.0,100.0,toys",
            "olist-A,2018-08-01,0.0,100.0,toys",
            "olist-B,2018-08-01,3.0,30.5,health_beauty",
            "ghost,2018-08-01,9.0,1.0,toys") + "\n");
        File.WriteAllText(Path.Combine(dir, "competitor_prices.csv"), string.Join('\n',
            "product_id,observed_at,competitor_name,competitor_price",
            "olist-A,2018-08-12,\"Silva, Souza e Cia\",95.50") + "\n");
        return dir;
    }

    [RequiresDockerFact]
    public async Task Seed_FailurePartWay_RollsBackEverythingSoARetryCanSucceed()
    {
        var dir = WriteCsvs();
        try
        {
            var salesPath = Path.Combine(dir, "sales_monthly.csv");
            File.WriteAllText(salesPath, File.ReadAllText(salesPath).Replace("3.0,30.5", "not-a-number,30.5"));
            await using var ctx = await db.CreateIsolatedOwnerContextAsync();

            await Assert.ThrowsAsync<FormatException>(() => OlistSeeder.SeedAsync(ctx, dir, new DateOnly(2026, 10, 3)));

            ctx.ChangeTracker.Clear();
            Assert.Equal(0, await ctx.Products.CountAsync()); // products were inserted before the failure, then rolled back

            File.WriteAllText(salesPath, File.ReadAllText(salesPath).Replace("not-a-number,30.5", "3.0,30.5"));
            var retry = await OlistSeeder.SeedAsync(ctx, dir, new DateOnly(2026, 10, 3));
            Assert.False(retry.Skipped);
            Assert.Equal(2, retry.Products);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Theory]
    [InlineData("2026-08-01", "2026-10-03", false)]
    [InlineData("2026-03-01", "2026-10-03", true)]
    public void SeedResult_IsStaleWhenNewestRecordIsOlderThanTheSignalWindows(string newest, string today, bool stale)
    {
        var result = new SeedResult(1, 1, 1, 8, false, DateTime.Parse(newest));

        Assert.Equal(stale, result.IsStale(DateOnly.Parse(today)));
    }

    [RequiresDockerFact]
    public async Task Seed_LoadsCsvsShiftsDatesAndIsIdempotent()
    {
        var dir = WriteCsvs();
        try
        {
            await using var ctx = await db.CreateIsolatedOwnerContextAsync(); // empty catalog, unaffected by other tests
            var first = await OlistSeeder.SeedAsync(ctx, dir, new DateOnly(2026, 10, 3));

            Assert.False(first.Skipped);
            Assert.Equal(2, first.Products);
            Assert.Equal(3, first.SalesRecords);        // "ghost" has no product row and is skipped
            Assert.Equal(1, first.CompetitorPrices);
            Assert.Equal(8, first.YearsShifted);

            ctx.ChangeTracker.Clear();
            Assert.Equal(new DateTime(2026, 8, 1, 0, 0, 0, DateTimeKind.Utc), await ctx.SalesRecords.MaxAsync(s => s.SaleDate));
            Assert.Equal("Silva, Souza e Cia", (await ctx.CompetitorPrices.SingleAsync()).CompetitorName);
            var b = await ctx.Products.SingleAsync(p => p.ExternalId == "olist-B");
            Assert.Equal("Product, B", b.Name);
            Assert.True(b.IsActive);

            Assert.True((await OlistSeeder.SeedAsync(ctx, dir, new DateOnly(2026, 10, 3))).Skipped);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}
