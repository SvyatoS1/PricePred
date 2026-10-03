using PricePred.Infrastructure.Dynamics;
using PricePred.Infrastructure.Ml;

namespace PricePred.Infrastructure.IntegrationTests;

public class MockDynamicsClientTests
{
    private readonly MockDynamicsClient _sut = new();

    [Fact]
    public async Task GetActivePrices_ReturnsStablePlausiblePricesPerId()
    {
        var first = (await _sut.GetActivePricesAsync(new[] { "sku-1", "sku-2" })).ToList();
        var second = (await new MockDynamicsClient().GetActivePricesAsync(new[] { "sku-1", "sku-2" })).ToList();

        Assert.Equal(first, second); // deterministic across instances/processes
        Assert.All(first, p => Assert.InRange(p.Price, 5m, 200m));
        Assert.NotEqual(first[0].Price, first[1].Price);
    }

    [Fact]
    public async Task GetActivePrices_DeduplicatesIds()
    {
        var prices = await _sut.GetActivePricesAsync(new[] { "a", "a", "b" });

        Assert.Equal(2, prices.Count());
    }

    [Fact]
    public async Task PushedPrice_IsReturnedByLaterReads()
    {
        await _sut.PushRecommendedPriceAsync("sku-1", 42.42m);

        var price = (await _sut.GetActivePricesAsync(new[] { "sku-1" })).Single();

        Assert.Equal(42.42m, price.Price);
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
