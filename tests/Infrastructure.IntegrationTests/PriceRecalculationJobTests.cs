using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PricePred.Application.Common.Interfaces;
using PricePred.Application.Common.Models;
using PricePred.Application.Pricing;
using PricePred.Domain.Entities;
using PricePred.Infrastructure.Jobs;

namespace PricePred.Infrastructure.IntegrationTests;

public class PriceRecalculationJobTests
{
    private readonly IRecommendationGenerator _generator = Substitute.For<IRecommendationGenerator>();
    private readonly IRecalculationNotifier _notifier = Substitute.For<IRecalculationNotifier>();

    private PriceRecalculationJob Job(int productCount)
    {
        var products = Enumerable.Range(0, productCount)
            .Select(_ => new Product { Id = Guid.NewGuid(), CurrentPrice = 10m }).ToList();
        var productRepo = Substitute.For<IProductRepository>();
        productRepo.GetActiveProductsAsync(Arg.Any<CancellationToken>()).Returns(products);
        var signals = Substitute.For<IProductSignalsProvider>();
        signals.GetSignalsAsync(Arg.Any<IReadOnlyCollection<Product>>(), Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<Guid, ProductSignals>());
        var recs = Substitute.For<IPriceRecommendationRepository>();
        recs.GetLatestForProductsAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<Guid, PriceRecommendation>());

        var useCase = new RecalculateAllPricesUseCase(productRepo, signals, recs, _generator, TimeProvider.System, new RecalculationOptions());
        return new PriceRecalculationJob(useCase, _notifier, NullLogger<PriceRecalculationJob>.Instance);
    }

    [Fact]
    public async Task Run_NotifiesDashboardsWithTheNumberOfGeneratedRecommendations()
    {
        _generator.Generate(Arg.Any<Product>(), Arg.Any<ProductSignals>(), Arg.Any<DateOnly>())
            .Returns(call => new PriceRecommendation { Id = Guid.NewGuid(), ProductId = call.Arg<Product>().Id });

        await Job(4).RunAsync();

        await _notifier.Received(1).NotifyCompletedAsync(4, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Run_EveryProductFails_ThrowsSoHangfireMarksTheJobFailedAndDoesNotNotify()
    {
        _generator.Generate(Arg.Any<Product>(), Arg.Any<ProductSignals>(), Arg.Any<DateOnly>())
            .Returns(_ => throw new FileNotFoundException("model missing"));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Job(3).RunAsync());

        Assert.Contains("model missing", ex.Message);
        await _notifier.DidNotReceiveWithAnyArgs().NotifyCompletedAsync(default, default);
    }

    [Fact]
    public async Task Run_NotificationFailure_DoesNotFailTheJob()
    {
        _generator.Generate(Arg.Any<Product>(), Arg.Any<ProductSignals>(), Arg.Any<DateOnly>())
            .Returns(call => new PriceRecommendation { Id = Guid.NewGuid(), ProductId = call.Arg<Product>().Id });
        _notifier.NotifyCompletedAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("hub down")));

        await Job(2).RunAsync(); // must not throw
    }

    [Fact]
    public async Task Run_EmptyCatalog_SucceedsAndStillNotifiesZero()
    {
        await Job(0).RunAsync();

        await _notifier.Received(1).NotifyCompletedAsync(0, Arg.Any<CancellationToken>());
    }
}
