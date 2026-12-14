using NSubstitute;
using PricePred.Application.Common.Interfaces;
using PricePred.Application.Common.Models;
using PricePred.Application.Pricing;
using PricePred.Domain.Entities;

namespace PricePred.Application.UnitTests.Pricing;

public class RecalculateAllPricesUseCaseTests
{
    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private readonly IProductRepository _products = Substitute.For<IProductRepository>();
    private readonly IProductSignalsProvider _signals = Substitute.For<IProductSignalsProvider>();
    private readonly IPriceRecommendationRepository _recommendations = Substitute.For<IPriceRecommendationRepository>();
    private readonly IRecommendationGenerator _generator = Substitute.For<IRecommendationGenerator>();
    private readonly List<PriceRecommendation> _saved = new();

    private static List<Product> Catalog(int n) =>
        Enumerable.Range(0, n).Select(i => new Product { Id = Guid.NewGuid(), Name = $"p{i}", CurrentPrice = 10m }).ToList();

    private RecalculateAllPricesUseCase Sut(List<Product> catalog, int batchSize = 500, int parallelism = 4,
        IReadOnlyDictionary<Guid, PriceRecommendation>? previous = null)
    {
        _products.GetActiveProductsAsync(Arg.Any<CancellationToken>()).Returns(catalog);
        _signals.GetSignalsAsync(Arg.Any<IReadOnlyCollection<Product>>(), Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns(call => catalog.ToDictionary(p => p.Id, _ => new ProductSignals(10m, 5f)));
        _recommendations.GetLatestForProductsAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(previous ?? new Dictionary<Guid, PriceRecommendation>());
        _recommendations.SaveRangeAsync(Arg.Any<IReadOnlyCollection<PriceRecommendation>>(), Arg.Any<CancellationToken>())
            .Returns(call => { lock (_saved) _saved.AddRange(call.Arg<IReadOnlyCollection<PriceRecommendation>>()); return Task.CompletedTask; });
        _generator.Generate(Arg.Any<Product>(), Arg.Any<ProductSignals>(), Arg.Any<DateOnly>())
            .Returns(call => new PriceRecommendation { Id = Guid.NewGuid(), ProductId = call.Arg<Product>().Id, RecommendedPrice = 11m });

        return new RecalculateAllPricesUseCase(_products, _signals, _recommendations, _generator,
            new FixedTime(new DateTimeOffset(2026, 3, 10, 3, 0, 0, TimeSpan.Zero)),
            new RecalculationOptions { BatchSize = batchSize, MaxDegreeOfParallelism = parallelism });
    }

    [Fact]
    public async Task Execute_GeneratesOnePerProductAndSavesInBatches()
    {
        var catalog = Catalog(5);

        var result = await Sut(catalog, batchSize: 2).ExecuteAsync();

        Assert.Equal(5, result.Total);
        Assert.Equal(5, result.Generated);
        Assert.Equal(0, result.FellBack + result.Failed);
        Assert.Equal(catalog.Select(p => p.Id).Order(), _saved.Select(r => r.ProductId).Order());
        await _recommendations.Received(3).SaveRangeAsync(Arg.Any<IReadOnlyCollection<PriceRecommendation>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Execute_PassesTodayFromTimeProviderToTheGenerator()
    {
        await Sut(Catalog(1)).ExecuteAsync();

        _generator.Received(1).Generate(Arg.Any<Product>(), Arg.Any<ProductSignals>(), new DateOnly(2026, 3, 10));
    }

    [Fact]
    public async Task Execute_EmptyCatalog_DoesNothing()
    {
        var result = await Sut(new List<Product>()).ExecuteAsync();

        Assert.Equal(0, result.Total);
        Assert.False(result.IsTotalFailure);
        await _recommendations.DidNotReceiveWithAnyArgs().SaveRangeAsync(default!, default);
    }

    [Fact]
    public async Task Execute_GeneratorFailsForOneProduct_FallsBackToLastKnownGoodAndContinues()
    {
        var catalog = Catalog(3);
        var broken = catalog[1];
        var previous = new Dictionary<Guid, PriceRecommendation> { [broken.Id] = new() { ProductId = broken.Id } };
        var sut = Sut(catalog, previous: previous);
        _generator.Generate(Arg.Is<Product>(p => p.Id == broken.Id), Arg.Any<ProductSignals>(), Arg.Any<DateOnly>())
            .Returns(_ => throw new InvalidOperationException("onnx failure"));

        var result = await sut.ExecuteAsync();

        Assert.Equal(2, result.Generated);
        Assert.Equal(1, result.FellBack);
        Assert.Equal(0, result.Failed);
        Assert.DoesNotContain(_saved, r => r.ProductId == broken.Id); // last known good stays untouched
        Assert.Single(result.Failures);
        Assert.Equal(broken.Id, result.Failures[0].ProductId);
        Assert.True(result.Failures[0].FellBackToLastKnownGood);
    }

    [Fact]
    public async Task Execute_GeneratorFailsWithNoPreviousRecommendation_IsCountedAsFailed()
    {
        var catalog = Catalog(2);
        var sut = Sut(catalog);
        _generator.Generate(Arg.Is<Product>(p => p.Id == catalog[0].Id), Arg.Any<ProductSignals>(), Arg.Any<DateOnly>())
            .Returns(_ => throw new InvalidOperationException("boom"));

        var result = await sut.ExecuteAsync();

        Assert.Equal(1, result.Generated);
        Assert.Equal(1, result.Failed);
        Assert.False(result.Failures[0].FellBackToLastKnownGood);
        Assert.Contains("boom", result.Failures[0].Error);
    }

    [Fact]
    public async Task Execute_EveryProductFails_IsReportedAsTotalFailure()
    {
        var sut = Sut(Catalog(3));
        _generator.Generate(Arg.Any<Product>(), Arg.Any<ProductSignals>(), Arg.Any<DateOnly>())
            .Returns(_ => throw new InvalidOperationException("model missing"));

        var result = await sut.ExecuteAsync();

        Assert.True(result.IsTotalFailure);
        await _recommendations.DidNotReceiveWithAnyArgs().SaveRangeAsync(default!, default);
    }

    [Fact]
    public async Task Execute_MissingSignals_UsesNeutralDefaultsInsteadOfFailing()
    {
        var catalog = Catalog(1);
        var sut = Sut(catalog);
        _signals.GetSignalsAsync(Arg.Any<IReadOnlyCollection<Product>>(), Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<Guid, ProductSignals>());

        await sut.ExecuteAsync();

        _generator.Received(1).Generate(catalog[0], Arg.Is<ProductSignals>(s => s.CompetitorPrice == null && s.StockLevel == 4f), Arg.Any<DateOnly>());
    }

    [Fact]
    public async Task Execute_RespectsMaxDegreeOfParallelismAndProcessesEveryProductOnce()
    {
        var catalog = Catalog(300);
        var sut = Sut(catalog, parallelism: 3);
        int current = 0, peak = 0;
        _generator.Generate(Arg.Any<Product>(), Arg.Any<ProductSignals>(), Arg.Any<DateOnly>()).Returns(call =>
        {
            var now = Interlocked.Increment(ref current);
            int seen;
            while (now > (seen = Volatile.Read(ref peak)) && Interlocked.CompareExchange(ref peak, now, seen) != seen) { }
            Thread.SpinWait(2000);
            Interlocked.Decrement(ref current);
            return new PriceRecommendation { Id = Guid.NewGuid(), ProductId = call.Arg<Product>().Id };
        });

        var result = await sut.ExecuteAsync();

        Assert.Equal(300, result.Generated);
        Assert.InRange(peak, 1, 3);
        Assert.Equal(300, _saved.Select(r => r.ProductId).Distinct().Count());
    }

    [Fact]
    public async Task Execute_Cancelled_Throws()
    {
        var sut = Sut(Catalog(10));
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sut.ExecuteAsync(cts.Token));
    }

    [Fact]
    public async Task Execute_ReportsDuration()
    {
        var result = await Sut(Catalog(2)).ExecuteAsync();

        Assert.True(result.Duration >= TimeSpan.Zero);
    }
}
