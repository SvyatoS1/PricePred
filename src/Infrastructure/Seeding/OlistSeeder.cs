using System.Globalization;
using Microsoft.EntityFrameworkCore;
using PricePred.Domain.Entities;
using PricePred.Infrastructure.Persistence;

namespace PricePred.Infrastructure.Seeding;

/// <param name="NewestRecord">Date of the newest seeded record after shifting (null when skipped).</param>
public sealed record SeedResult(
    int Products, int SalesRecords, int CompetitorPrices, int YearsShifted, bool Skipped, DateTime? NewestRecord = null)
{
    /// <summary>True when the data is older than the signal windows (competitor lookback / trailing sales), so demos degrade silently.</summary>
    public bool IsStale(DateOnly today) =>
        NewestRecord is { } newest && DateOnly.FromDateTime(newest).AddDays(90) < today;
}

/// <summary>
/// Loads the CSVs written by ml/training (ml/data/processed) into the database for demos and load tests.
/// Olist ends in 2018, so all dates are shifted forward by a whole number of years (keeping calendar months, and
/// therefore the model's seasonality index, intact) until the newest record is as recent as possible without
/// lying in the future. Idempotent: does nothing if products already exist.
/// </summary>
public static class OlistSeeder
{
    private const int BatchSize = 5_000;

    public static async Task<SeedResult> SeedAsync(
        AppDbContext db, string processedDir, DateOnly today, CancellationToken ct = default)
    {
        if (await db.Products.AnyAsync(ct)) return new SeedResult(0, 0, 0, 0, Skipped: true);

        var productRows = CsvReader.Read(Path.Combine(processedDir, "products.csv")).ToList();
        var salesRows = CsvReader.Read(Path.Combine(processedDir, "sales_monthly.csv")).ToList();
        var competitorRows = CsvReader.Read(Path.Combine(processedDir, "competitor_prices.csv")).ToList();

        var newest = salesRows.Select(r => ParseDate(r["sale_month"]))
            .Concat(competitorRows.Select(r => ParseDate(r["observed_at"])))
            .DefaultIfEmpty(DateTime.UtcNow).Max();
        var shift = YearsToShift(newest, today);

        // All-or-nothing: a failure part-way (bad CSV row, DB error) must not leave products without history,
        // which the idempotency check above would then treat as "already seeded".
        await using var transaction = await db.Database.BeginTransactionAsync(ct);

        var idByExternal = new Dictionary<string, Guid>(productRows.Count);
        var products = new List<Product>(productRows.Count);
        foreach (var r in productRows)
        {
            var product = new Product
            {
                Id = Guid.NewGuid(),
                ExternalId = r["external_id"],
                Name = r["name"],
                Category = r["category"],
                Cost = Dec(r["cost"]),
                MinPrice = Dec(r["min_price"]),
                MaxPrice = Dec(r["max_price"]),
                CurrentPrice = Dec(r["current_price"]),
                MinMarginThreshold = Dec(r["min_margin_threshold"]),
                MaxPriceChangePercent = Dec(r["max_price_change_percent"]),
                IsActive = true,
            };
            idByExternal[product.ExternalId] = product.Id;
            products.Add(product);
        }
        db.Products.AddRange(products);
        await db.SaveChangesAsync(ct);

        var sales = salesRows
            .Where(r => idByExternal.ContainsKey(r["product_id"]))
            .Select(r => new SalesRecord
            {
                ProductId = idByExternal[r["product_id"]],
                SaleDate = ParseDate(r["sale_month"]).AddYears(shift),
                Quantity = (int)Math.Round(Dec(r["quantity"])),
                Price = Dec(r["price"]),
            });
        var salesCount = await InsertInBatchesAsync(db, sales, ct);

        var competitors = competitorRows
            .Where(r => idByExternal.ContainsKey(r["product_id"]))
            .Select(r => new CompetitorPrice
            {
                ProductId = idByExternal[r["product_id"]],
                ObservedAt = ParseDate(r["observed_at"]).AddYears(shift),
                CompetitorName = r["competitor_name"],
                Price = Dec(r["competitor_price"]),
            });
        var competitorCount = await InsertInBatchesAsync(db, competitors, ct);

        await transaction.CommitAsync(ct);
        return new SeedResult(products.Count, salesCount, competitorCount, shift, Skipped: false, newest.AddYears(shift));
    }

    /// <summary>Whole years to add so that <paramref name="newest"/> lands in the past (or today) and as close to it as possible.</summary>
    public static int YearsToShift(DateTime newest, DateOnly today)
    {
        var shift = Math.Max(0, today.Year - newest.Year);
        while (shift > 0 && DateOnly.FromDateTime(newest.AddYears(shift)) > today) shift--;
        return shift;
    }

    private static async Task<int> InsertInBatchesAsync<T>(AppDbContext db, IEnumerable<T> rows, CancellationToken ct) where T : class
    {
        var total = 0;
        foreach (var batch in rows.Chunk(BatchSize))
        {
            db.AddRange(batch);
            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
            total += batch.Length;
        }
        return total;
    }

    private static decimal Dec(string s) => decimal.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture);

    private static DateTime ParseDate(string s) =>
        DateTime.SpecifyKind(DateTime.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal), DateTimeKind.Utc);
}
