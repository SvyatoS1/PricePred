using NSubstitute;
using PricePred.Application.Common.Interfaces;
using PricePred.Application.Common.Models;
using PricePred.Application.Competitors;
using PricePred.Domain.Entities;

namespace PricePred.Application.UnitTests.Competitors;

public class CollectCompetitorPricesUseCaseTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 11, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTime NowUtc = Now.UtcDateTime;

    private readonly IProductRepository _products = Substitute.For<IProductRepository>();
    private readonly ICompetitorPriceRepository _prices = Substitute.For<ICompetitorPriceRepository>();
    private readonly ICompetitorPriceSource _source = Substitute.For<ICompetitorPriceSource>();
    private readonly Product _product = new() { Id = Guid.NewGuid(), CurrentPrice = 100m };
    private IReadOnlyList<CompetitorObservation>? _saved;

    public CollectCompetitorPricesUseCaseTests()
    {
        _source.Name.Returns("test");
        _products.GetActiveProductsAsync(Arg.Any<CancellationToken>()).Returns(new[] { _product });
        _prices.GetLatestAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(Array.Empty<CompetitorObservation>());
        _prices.AddRangeAsync(Arg.Do<IReadOnlyList<CompetitorObservation>>(o => _saved = o), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private CollectCompetitorPricesUseCase Sut() => new(_products, _prices, _source, new FixedTime(Now));

    private void SourceReturns(params CompetitorObservation[] observations) =>
        _source.FetchAsync(Arg.Any<IReadOnlyList<Product>>(), Arg.Any<IReadOnlyList<CompetitorObservation>>(), Arg.Any<CancellationToken>())
            .Returns(observations);

    [Fact]
    public async Task Execute_SavesPlausiblePrices_RoundedToTheCent()
    {
        SourceReturns(new CompetitorObservation(_product.Id, " Shop A ", 104.456m, NowUtc));

        var result = await Sut().ExecuteAsync();

        var saved = Assert.Single(_saved!);
        Assert.Equal(104.46m, saved.Price);
        Assert.Equal("Shop A", saved.CompetitorName);
        Assert.Equal(new CompetitorCollectionResult("test", 1, 1, 1, 0), result);
    }

    [Fact]
    public async Task Execute_DropsWrongMatchesAndBadRows()
    {
        SourceReturns(
            new CompetitorObservation(_product.Id, "far below", 49m, NowUtc),       // > 50 % from our price: most likely another product
            new CompetitorObservation(_product.Id, "far above", 151m, NowUtc),
            new CompetitorObservation(_product.Id, "free", 0m, NowUtc),
            new CompetitorObservation(_product.Id, " ", 100m, NowUtc),
            new CompetitorObservation(_product.Id, new string('x', 201), 100m, NowUtc),
            new CompetitorObservation(Guid.NewGuid(), "not our product", 100m, NowUtc),
            new CompetitorObservation(_product.Id, "local time", 100m, DateTime.SpecifyKind(NowUtc, DateTimeKind.Unspecified)),
            new CompetitorObservation(_product.Id, "edge", 150m, NowUtc));

        var result = await Sut().ExecuteAsync();

        Assert.Equal("edge", Assert.Single(_saved!).CompetitorName);
        Assert.Equal(7, result.Rejected);
    }

    [Fact]
    public async Task Execute_KeepsOnePricePerCompetitorAndProduct()
    {
        SourceReturns(new CompetitorObservation(_product.Id, "A", 101m, NowUtc), new CompetitorObservation(_product.Id, "A", 102m, NowUtc));

        await Sut().ExecuteAsync();

        Assert.Equal(102m, Assert.Single(_saved!).Price);
    }

    [Fact]
    public async Task Execute_GivesTheSourceTheLatestKnownPricesOfTheLookbackWindow()
    {
        SourceReturns();

        await Sut().ExecuteAsync();

        await _prices.Received(1).GetLatestAsync(
            Arg.Is<IReadOnlyCollection<Guid>>(ids => ids.Single() == _product.Id),
            NowUtc.AddDays(-CollectCompetitorPricesUseCase.LookbackDays), Arg.Any<CancellationToken>());
        await _prices.DidNotReceiveWithAnyArgs().AddRangeAsync(default!, default);   // nothing to store
    }

    [Fact]
    public async Task Execute_EmptyCatalog_AsksNoSource()
    {
        _products.GetActiveProductsAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<Product>());

        var result = await Sut().ExecuteAsync();

        Assert.Equal(0, result.Products);
        await _source.DidNotReceiveWithAnyArgs().FetchAsync(default!, default!, default);
    }
}
