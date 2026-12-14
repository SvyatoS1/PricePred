using PricePred.Application.Common.Exceptions;
using PricePred.Application.Common.Models;
using PricePred.Infrastructure.Erp;
using PricePred.Infrastructure.Dynamics;
using PricePred.Infrastructure.Ml;

namespace PricePred.Infrastructure.IntegrationTests;

public class MockDynamicsClientTests
{
    private readonly List<IReadOnlyCollection<string>> _lookups = new();
    private readonly MockErpClient _sut;

    public MockDynamicsClientTests()
    {
        var catalog = new Dictionary<string, decimal> { ["sku-1"] = 10m, ["sku-2"] = 20m };
        _sut = new MockErpClient((ids, _) =>
        {
            _lookups.Add(ids);
            return Task.FromResult<IReadOnlyDictionary<string, decimal>>(
                ids.Where(catalog.ContainsKey).ToDictionary(id => id, id => catalog[id]));
        });
    }

    [Fact]
    public async Task GetActivePrices_StartsFromTheCatalogPrice_AndLeavesUnknownIdsOut()
    {
        var prices = (await _sut.GetActivePricesAsync(new[] { "sku-1", "sku-2", "nope" })).ToList();

        Assert.Equal(new[] { new ErpPriceDto("sku-1", 10m), new ErpPriceDto("sku-2", 20m) }, prices);
    }

    [Fact]
    public async Task TheCatalogIsAskedOnlyAboutProductsSeenForTheFirstTime()
    {
        await _sut.GetActivePricesAsync(new[] { "sku-1" });
        await _sut.GetActivePricesAsync(new[] { "sku-1", "sku-2" });

        Assert.Equal(new[] { "sku-1" }, _lookups[0]);
        Assert.Equal(new[] { "sku-2" }, _lookups[1]);
    }

    [Fact]
    public async Task GetActivePrices_DeduplicatesIds()
    {
        var prices = await _sut.GetActivePricesAsync(new[] { "sku-1", "sku-1", "sku-2" });

        Assert.Equal(2, prices.Count());
    }

    [Fact]
    public async Task PushedPrice_IsReturnedByLaterReads_EvenForAProductTheCatalogDoesNotKnow()
    {
        await _sut.PushRecommendedPriceAsync("sku-1", 42.42m);
        await _sut.PushRecommendedPriceAsync("new", 7m);

        var prices = (await _sut.GetActivePricesAsync(new[] { "sku-1", "new" })).ToList();

        Assert.Equal(new[] { 42.42m, 7m }, prices.Select(p => p.Price));
    }

    [Fact]
    public async Task APriceChangedInHeadquarters_IsWhatTheNextReadReturns()
    {
        await _sut.GetActivePricesAsync(new[] { "sku-1" });
        _sut.SetPrice("sku-1", 11.5m);

        Assert.Equal(11.5m, (await _sut.GetActivePricesAsync(new[] { "sku-1" })).Single().Price);
    }

    [Fact]
    public async Task ASimulatedOutage_FailsEveryCallAsATemporaryError_UntilSwitchedOff()
    {
        _sut.SimulateOutage = true;

        Assert.True((await Assert.ThrowsAsync<ErpSyncException>(() => _sut.GetActivePricesAsync(new[] { "sku-1" }))).IsTransient);
        Assert.True((await Assert.ThrowsAsync<ErpSyncException>(() => _sut.PushRecommendedPriceAsync("sku-1", 5m))).IsTransient);

        _sut.SimulateOutage = false;
        Assert.Single(await _sut.GetActivePricesAsync(new[] { "sku-1" }));
    }

    [Fact]
    public async Task WithoutACatalog_NothingIsKnownUntilPushed()
    {
        var empty = new MockErpClient();

        Assert.Empty(await empty.GetActivePricesAsync(new[] { "sku-1" }));
    }

    [Theory]
    [InlineData("", 10)]
    [InlineData("sku", 0)]
    [InlineData("sku", -3)]
    public async Task Push_InvalidInput_Throws(string id, double price)
    {
        await Assert.ThrowsAnyAsync<ArgumentException>(() => _sut.PushRecommendedPriceAsync(id, (decimal)price));
    }

    [Fact]
    public async Task GetActivePrices_NullIds_Throws()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(() => _sut.GetActivePricesAsync(null!));
    }
}

public class JsonShapProviderTests
{
    private static string TempDirWith(string? json)
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        if (json is not null) File.WriteAllText(Path.Combine(dir, JsonShapProvider.FileName), json);
        return dir;
    }

    [Fact]
    public void Load_ReturnsPerProductShapObject()
    {
        var dir = TempDirWith("""{"model_version":"v","products":{"p1":{"price":0.5,"stock_level":-1.5},"p2":{"price":0.1}}}""");

        var provider = JsonShapProvider.Load(dir);

        Assert.Equal(2, provider.Count);
        Assert.Equal("""{"price":0.5,"stock_level":-1.5}""", provider.GetShapJson("p1"));
        Assert.Null(provider.GetShapJson("unknown"));
        Assert.Null(provider.GetShapJson(null));
    }

    [Fact]
    public void Load_MissingFile_YieldsEmptyProvider()
    {
        var provider = JsonShapProvider.Load(TempDirWith(null));

        Assert.Equal(0, provider.Count);
        Assert.Null(provider.GetShapJson("p1"));
    }

    [Fact]
    public void Load_FileWithoutProducts_Throws()
    {
        Assert.Throws<InvalidOperationException>(() => JsonShapProvider.Load(TempDirWith("""{"model_version":"v"}""")));
    }

    [RequiresModelFact]
    public void Load_RealPrecomputedFile_CoversEveryTrainedProduct()
    {
        var provider = JsonShapProvider.Load(ModelFixture.ModelDirectory);

        Assert.True(provider.Count > 1000);
    }
}
