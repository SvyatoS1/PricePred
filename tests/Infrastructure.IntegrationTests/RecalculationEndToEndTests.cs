using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using PricePred.Application.Common.Interfaces;
using PricePred.Application.Common.Models;
using PricePred.Application.Pricing;
using PricePred.Domain.Entities;
using PricePred.Domain.Enums;
using PricePred.Infrastructure.Ml;
using PricePred.Infrastructure.Persistence;
using Xunit.Abstractions;

namespace PricePred.Infrastructure.IntegrationTests;

/// <summary>Whole slice 1 with nothing mocked except the notifier: real TimescaleDB, real ONNX model, real DI wiring.</summary>
[Collection(DatabaseCollection.Name)]
public class RecalculationEndToEndTests(DatabaseFixture db)
{
    private static DateTime Utc(int y, int m, int d) => new(y, m, d, 0, 0, 0, DateTimeKind.Utc);

    [RequiresDockerFact]
    public async Task NightlyRecalculation_WithRealModelAndDatabase_StoresGuardrailedRecommendations()
    {
        if (!ModelFixture.ModelAvailable) return; // artifacts not trained yet; covered by the skip reason on model tests

        await using var seedCtx = await db.CreateIsolatedOwnerContextAsync();
        var products = new[]
        {
            NewProduct("toys", cost: 60m, current: 100m),
            NewProduct("health_beauty", cost: 20m, current: 35m),
            NewProduct("a-category-the-model-never-saw", cost: 5m, current: 12m),
        };
        seedCtx.Products.AddRange(products);
        seedCtx.Products.Add(NewProduct("toys", cost: 1m, current: 10m, active: false));
        await seedCtx.SaveChangesAsync();
        var today = DateTime.UtcNow;
        var lastMonth = Utc(today.AddMonths(-1).Year, today.AddMonths(-1).Month, 1);
        seedCtx.SalesRecords.AddRange(products.Select(p => new SalesRecord { ProductId = p.Id, SaleDate = lastMonth, Quantity = 7, Price = p.CurrentPrice }));
        seedCtx.CompetitorPrices.AddRange(products.Select(p => new CompetitorPrice
        {
            ProductId = p.Id, CompetitorName = "Rival", ObservedAt = today.AddDays(-5), Price = p.CurrentPrice * 0.95m,
        }));
        await seedCtx.SaveChangesAsync();

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Default"] = seedCtx.Database.GetConnectionString(),
            ["Ml:ModelDirectory"] = ModelFixture.ModelDirectory,
            ["Hangfire:Enabled"] = "false",
        }).Build();
        var services = new ServiceCollection();
        services.AddInfrastructure(config, AppContext.BaseDirectory);
        services.AddSingleton(Substitute.For<IRecalculationNotifier>());
        await using var provider = services.BuildServiceProvider();
        var version = provider.GetRequiredService<ModelMetadata>().ModelVersion;

        RecalculationResult first, second;
        await using (var scope = provider.CreateAsyncScope())
            first = await scope.ServiceProvider.GetRequiredService<RecalculateAllPricesUseCase>().ExecuteAsync();
        await using (var scope = provider.CreateAsyncScope())
            second = await scope.ServiceProvider.GetRequiredService<RecalculateAllPricesUseCase>().ExecuteAsync();

        Assert.Equal(3, first.Total);          // the inactive product is excluded
        Assert.Equal(3, first.Generated);
        Assert.False(second.IsTotalFailure);

        seedCtx.ChangeTracker.Clear();
        var stored = await seedCtx.PriceRecommendations.ToListAsync();
        Assert.Equal(6, stored.Count);         // the second run superseded the first run's rows; nothing was deleted
        Assert.Equal(3, stored.Count(r => r.Status == RecommendationStatus.Superseded));
        foreach (var product in products)
        {
            var rec = stored.Single(r => r.ProductId == product.Id && r.IsAwaitingReview); // exactly one current per product
            Assert.Equal(version, rec.ModelVersion);
            Assert.True(rec.Status is RecommendationStatus.PendingReview or RecommendationStatus.SystemAdjusted);
            Assert.InRange(rec.RecommendedPrice, product.MinPrice, product.MaxPrice);
            Assert.True(Math.Abs(rec.RecommendedPrice - product.CurrentPrice) / product.CurrentPrice <= product.MaxPriceChangePercent + 0.0001m);
            Assert.True((rec.RecommendedPrice - product.Cost) / rec.RecommendedPrice >= product.MinMarginThreshold - 0.0001m);
            Assert.True(rec.PredictedDemand >= 0f);
        }
    }

    private static Product NewProduct(string category, decimal cost, decimal current, bool active = true) => new()
    {
        Id = Guid.NewGuid(), ExternalId = Guid.NewGuid().ToString("N"), Name = "e2e", Category = category,
        Cost = cost, CurrentPrice = current, MinPrice = Math.Round(current * 0.8m, 2), MaxPrice = Math.Round(current * 1.25m, 2),
        MinMarginThreshold = 0.15m, MaxPriceChangePercent = 0.10m, IsActive = active,
    };
}

/// <summary>Non-functional requirement (spec section 12): a ~10k-SKU catalog must recalculate in bounded time.</summary>
public class RecalculationPerformanceTests(ITestOutputHelper output)
{
    private const int CatalogSize = 10_000;

    [RequiresModelFact]
    public async Task FullCatalogOf10kSkus_RecalculatesInBoundedTimeWithRealModel()
    {
        using var forecast = new OnnxDemandForecastService(Path.Combine(ModelFixture.ModelDirectory, "demand_forecast_model.onnx"));
        var meta = ModelArtifactsLoader.Load(ModelFixture.ModelDirectory);
        var categories = meta.CategoryEncoding.Keys.ToArray();
        var generator = new RecommendationGenerator(
            new PriceOptimizer(1m), new FeatureVectorBuilder(meta.SeasonalityByMonth, meta.CategoryEncoding),
            forecast, new PriceGuardrailService(), JsonShapProvider.Empty, meta.Elasticities, meta.ModelVersion);

        var rng = new Random(42);
        var catalog = Enumerable.Range(0, CatalogSize).Select(_ =>
        {
            var price = Math.Round((decimal)(10 + rng.NextDouble() * 290), 2);
            return new Product
            {
                Id = Guid.NewGuid(), Category = categories[rng.Next(categories.Length)], CurrentPrice = price,
                Cost = Math.Round(price * 0.6m, 2), MinPrice = Math.Round(price * 0.8m, 2), MaxPrice = Math.Round(price * 1.25m, 2),
                MinMarginThreshold = 0.15m, MaxPriceChangePercent = 0.10m,
            };
        }).ToList();

        var products = Substitute.For<IProductRepository>();
        products.GetActiveProductsAsync(Arg.Any<CancellationToken>()).Returns(catalog);
        var signals = Substitute.For<IProductSignalsProvider>();
        signals.GetSignalsAsync(Arg.Any<IReadOnlyCollection<Product>>(), Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns(catalog.ToDictionary(p => p.Id, p => new ProductSignals(p.CurrentPrice * 0.97m, 8f)));
        var saved = 0;
        var recommendations = Substitute.For<IPriceRecommendationRepository>();
        recommendations.GetLatestForProductsAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<Guid, PriceRecommendation>());
        recommendations.SaveRangeAsync(Arg.Any<IReadOnlyCollection<PriceRecommendation>>(), Arg.Any<CancellationToken>())
            .Returns(call => { Interlocked.Add(ref saved, call.Arg<IReadOnlyCollection<PriceRecommendation>>().Count); return Task.CompletedTask; });

        var useCase = new RecalculateAllPricesUseCase(products, signals, recommendations, generator, TimeProvider.System, new RecalculationOptions());
        var result = await useCase.ExecuteAsync();

        output.WriteLine($"{CatalogSize} SKUs on {Environment.ProcessorCount} logical cores: {result.Duration.TotalSeconds:F1}s " +
                         $"({result.Generated} generated, {result.Failed + result.FellBack} failed)");
        Assert.Equal(CatalogSize, result.Generated);
        Assert.Equal(CatalogSize, saved);
        Assert.True(result.Duration < TimeSpan.FromMinutes(2), $"took {result.Duration}");
    }
}
