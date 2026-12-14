using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using PricePred.Application.Common.Interfaces;
using PricePred.Application.Common.Models;
using PricePred.Application.Dynamics;
using PricePred.Application.Pricing;
using PricePred.Domain.Entities;
using PricePred.Infrastructure.Jobs;

namespace PricePred.Infrastructure.IntegrationTests;

public class PriceRecalculationJobTests
{
    private readonly IRecommendationGenerator _generator = Substitute.For<IRecommendationGenerator>();
    private readonly IRecalculationNotifier _notifier = Substitute.For<IRecalculationNotifier>();
    private readonly IProductRepository _productRepo = Substitute.For<IProductRepository>();
    private readonly IErpClient _dynamics = Substitute.For<IErpClient>();
    private readonly IDynamicsSyncRunRepository _runs = Substitute.For<IDynamicsSyncRunRepository>();

    private PriceRecalculationJob Job(int productCount)
    {
        var products = Enumerable.Range(0, productCount)
            .Select(_ => new Product { Id = Guid.NewGuid(), CurrentPrice = 10m }).ToList();
        var productRepo = _productRepo;
        productRepo.GetActiveProductsAsync(Arg.Any<CancellationToken>()).Returns(products);
        productRepo.GetLinkedProductsAsync(Arg.Any<CancellationToken>()).Returns(new[] { new Product { Id = Guid.NewGuid(), ExternalId = "1", CurrentPrice = 10m } });
        _dynamics.GetActivePricesAsync(Arg.Any<IEnumerable<string>>()).Returns(Array.Empty<ErpPriceDto>());
        var signals = Substitute.For<IProductSignalsProvider>();
        signals.GetSignalsAsync(Arg.Any<IReadOnlyCollection<Product>>(), Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<Guid, ProductSignals>());
        var recs = Substitute.For<IPriceRecommendationRepository>();
        recs.GetLatestForProductsAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<Guid, PriceRecommendation>());

        var useCase = new RecalculateAllPricesUseCase(productRepo, signals, recs, _generator, TimeProvider.System, new RecalculationOptions());
        var import = new ImportDynamicsPricesUseCase(
            productRepo, _dynamics, _runs, new PriceGuardrailService(), Substitute.For<IPricePushTrigger>(), TimeProvider.System, new ErpSyncOptions());
        return new PriceRecalculationJob(useCase, import, _notifier, NullLogger<PriceRecalculationJob>.Instance);
    }

    [Fact]
    public async Task Run_ImportsPricesFromDynamics_BeforeRecalculating()
    {
        _generator.Generate(Arg.Any<Product>(), Arg.Any<ProductSignals>(), Arg.Any<DateOnly>())
            .Returns(call => new PriceRecommendation { Id = Guid.NewGuid(), ProductId = call.Arg<Product>().Id });

        await Job(1).RunAsync();

        Received.InOrder(() =>
        {
            _dynamics.GetActivePricesAsync(Arg.Any<IEnumerable<string>>());
            _productRepo.GetActiveProductsAsync(Arg.Any<CancellationToken>());
        });
        await _runs.Received(1).AddAsync(Arg.Any<DynamicsSyncRun>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Run_DynamicsDown_StillRecalculatesWithTheLastKnownPrices()
    {
        var job = Job(2);
        _dynamics.GetActivePricesAsync(Arg.Any<IEnumerable<string>>()).ThrowsAsync(new HttpRequestException("no route to host"));
        _generator.Generate(Arg.Any<Product>(), Arg.Any<ProductSignals>(), Arg.Any<DateOnly>())
            .Returns(call => new PriceRecommendation { Id = Guid.NewGuid(), ProductId = call.Arg<Product>().Id });

        await job.RunAsync();

        await _notifier.Received(1).NotifyCompletedAsync(2, Arg.Any<CancellationToken>());
        await _runs.Received(1).AddAsync(Arg.Is<DynamicsSyncRun>(r => !r.Succeeded), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Run_EvenAnImportThatCannotRecordItsRun_DoesNotStopTheRecalculation()
    {
        var job = Job(1);
        _runs.AddAsync(Arg.Any<DynamicsSyncRun>(), Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("db hiccup"));
        _generator.Generate(Arg.Any<Product>(), Arg.Any<ProductSignals>(), Arg.Any<DateOnly>())
            .Returns(call => new PriceRecommendation { Id = Guid.NewGuid(), ProductId = call.Arg<Product>().Id });

        await job.RunAsync();

        await _notifier.Received(1).NotifyCompletedAsync(1, Arg.Any<CancellationToken>());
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
