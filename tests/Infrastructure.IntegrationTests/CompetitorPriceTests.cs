using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using PricePred.Application.Common.Models;
using PricePred.Application.Competitors;
using PricePred.Domain.Entities;
using PricePred.Infrastructure.Competitors;
using PricePred.Infrastructure.Jobs;
using PricePred.Infrastructure.Persistence.Repositories;

namespace PricePred.Infrastructure.IntegrationTests;

public class RobotsRulesTests
{
    private const string Token = "PricePredCompetitorMonitor";

    [Fact]
    public void StarGroup_Disallow_WithWildcardsAndEndAnchor()
    {
        var rules = RobotsRules.Parse("User-agent: *\nDisallow: /search\nDisallow: /*?sort=\nDisallow: /*.pdf$\n", Token);

        Assert.False(rules.IsAllowed("/search?q=tv"));
        Assert.False(rules.IsAllowed("/tv/?sort=price"));
        Assert.False(rules.IsAllowed("/docs/terms.pdf"));
        Assert.True(rules.IsAllowed("/docs/terms.pdf?v=2"));   // $ anchors the end
        Assert.True(rules.IsAllowed("/ukr/product/tv-123"));
    }

    [Fact]
    public void LongestRuleWins_AndAllowWinsATie()
    {
        var rules = RobotsRules.Parse("User-agent: *\nDisallow: /catalog/\nAllow: /catalog/product/\nDisallow: /x\nAllow: /x\n", Token);

        Assert.False(rules.IsAllowed("/catalog/list"));
        Assert.True(rules.IsAllowed("/catalog/product/1"));
        Assert.True(rules.IsAllowed("/x"));
    }

    [Fact]
    public void OurOwnGroup_ReplacesTheStarGroup()
    {
        var rules = RobotsRules.Parse($"User-agent: *\nDisallow:\n\nUser-agent: {Token.ToLowerInvariant()}\nDisallow: /\n", Token);

        Assert.False(rules.IsAllowed("/anything"));
    }

    [Fact]
    public void GroupsWithSeveralAgents_CommentsAndCrawlDelay()
    {
        var rules = RobotsRules.Parse("User-agent: Googlebot\nUser-agent: *  # everyone\nCrawl-delay: 10\nDisallow: /cart # private\n", Token);

        Assert.False(rules.IsAllowed("/cart/1"));
        Assert.Equal(TimeSpan.FromSeconds(10), rules.CrawlDelay);
    }

    [Fact]
    public void OtherBotsRules_DoNotApply_AndAnEmptyFileAllowsAll()
    {
        Assert.True(RobotsRules.Parse("User-agent: BadBot\nDisallow: /\n", Token).IsAllowed("/p"));
        Assert.True(RobotsRules.Parse("", Token).IsAllowed("/p"));
        Assert.False(RobotsRules.DisallowAll.IsAllowed("/p"));
    }
}

public class JsonLdOfferTests
{
    private static string Page(string jsonLd) =>
        $"<html><head><script type=\"application/ld+json\">{jsonLd}</script></head><body><span class=\"price\">1 ₴</span></body></html>";

    [Fact]
    public void ReadsTheProductOffer_NotTheVisibleText()
    {
        var html = Page("""{"@context":"https://schema.org","@type":"Product","name":"TV","offers":{"@type":"Offer","price":"12999.00","priceCurrency":"UAH"}}""");

        Assert.Equal(12999.00m, JsonLdOffer.FindPrice(html, "UAH"));
    }

    [Fact]
    public void FindsTheProductInAGraphOrArray_AndSkipsBrokenBlocks()
    {
        var html = "<script type=\"application/ld+json\">{ not json</script>"
                   + Page("""[{"@type":"BreadcrumbList"},{"@graph":[{"@type":["Product","Thing"],"offers":[{"price":5,"priceCurrency":"USD"},{"price":199.5,"priceCurrency":"UAH"}]}]}]""");

        Assert.Equal(199.5m, JsonLdOffer.FindPrice(html, "UAH"));
    }

    [Fact]
    public void AggregateOffer_UsesTheLowestPrice()
    {
        var html = Page("""{"@type":"Product","offers":{"@type":"AggregateOffer","lowPrice":"900","highPrice":"1200","priceCurrency":"UAH"}}""");

        Assert.Equal(900m, JsonLdOffer.FindPrice(html, "UAH"));
    }

    [Theory]
    [InlineData("""{"@type":"Product","offers":{"price":"100","priceCurrency":"EUR"}}""")]
    [InlineData("""{"@type":"Product","offers":{"price":"0","priceCurrency":"UAH"}}""")]
    [InlineData("""{"@type":"Product"}""")]
    [InlineData("""{"@type":"Organization","offers":{"price":"100","priceCurrency":"UAH"}}""")]
    public void NoUsableOffer_IsNull(string jsonLd)
    {
        Assert.Null(JsonLdOffer.FindPrice(Page(jsonLd), "UAH"));
    }
}

public class SimulatedCompetitorPriceSourceTests
{
    [Fact]
    public async Task EachProductGetsTwoToFourCompetitors_WithAStableGapOfFiveToFifteenPercent()
    {
        var products = Enumerable.Range(0, 200).Select(_ => new Product { Id = Guid.NewGuid(), CurrentPrice = 100m }).ToList();
        var sut = new SimulatedCompetitorPriceSource(TimeProvider.System, new Random(1));

        var first = await sut.FetchAsync(products, Array.Empty<CompetitorObservation>());
        var second = await sut.FetchAsync(products, Array.Empty<CompetitorObservation>());

        foreach (var group in first.GroupBy(o => o.ProductId))
        {
            Assert.InRange(group.Count(), 2, 4);
            foreach (var o in group)
            {
                var gap = Math.Abs(o.Price / 100m - 1m);
                Assert.InRange(gap, 0.038m, 0.162m);   // 5-15 % gap, times up to 1 % noise
                Assert.StartsWith("Симульований конкурент", o.CompetitorName);
                Assert.Equal(DateTimeKind.Utc, o.ObservedAt.Kind);
            }
        }
        Assert.Equal(first.Select(o => (o.ProductId, o.CompetitorName)), second.Select(o => (o.ProductId, o.CompetitorName)));
        Assert.Contains(first, o => o.Price > 100m);
        Assert.Contains(first, o => o.Price < 100m);
    }
}

public class WebCompetitorPriceSourceTests
{
    private sealed class FakeHandler : HttpMessageHandler
    {
        public readonly Dictionary<string, (HttpStatusCode Status, string Body)> Pages = new();
        public readonly List<string> Requested = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!.ToString();
            Requested.Add(url);
            var (status, body) = Pages.TryGetValue(url, out var page) ? page : (HttpStatusCode.NotFound, "");
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }

    private sealed class FakeFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private static string Offer(decimal price) =>
        $$$"""<script type="application/ld+json">{"@type":"Product","offers":{"price":"{{{price}}}","priceCurrency":"UAH"}}</script>""";

    private readonly FakeHandler _http = new();
    private readonly Product _a = new() { Id = Guid.NewGuid(), ExternalId = "A1", CurrentPrice = 100m };
    private readonly Product _b = new() { Id = Guid.NewGuid(), ExternalId = "B2", CurrentPrice = 100m };

    private WebCompetitorPriceSource Sut(params CompetitorShopOptions[] shops) => new(
        new FakeFactory(_http),
        new CompetitorPriceOptions { Mode = CompetitorPriceOptions.WebMode, RequestDelay = TimeSpan.Zero, Shops = shops.ToList() },
        TimeProvider.System, NullLogger<WebCompetitorPriceSource>.Instance);

    private static CompetitorShopOptions Shop(params (string ExternalId, string Url)[] products) => new()
    {
        Name = "Shop", BaseUrl = "https://shop.test/", Products = products.ToDictionary(p => p.ExternalId, p => p.Url),
    };

    [Fact]
    public async Task ReadsListedPages_ObeysRobots_AndSkipsOtherHostsAndUnknownProducts()
    {
        _http.Pages["https://shop.test/robots.txt"] = (HttpStatusCode.OK, "User-agent: *\nDisallow: /private/\n");
        _http.Pages["https://shop.test/p/a"] = (HttpStatusCode.OK, Offer(101m));

        var found = await Sut(Shop(("A1", "/p/a"), ("B2", "/private/b"), ("X", "/p/x"), ("A1x", "https://elsewhere.test/a")))
            .FetchAsync(new[] { _a, _b }, Array.Empty<CompetitorObservation>());

        var o = Assert.Single(found);
        Assert.Equal((_a.Id, "Shop", 101m), (o.ProductId, o.CompetitorName, o.Price));
        Assert.DoesNotContain("https://shop.test/private/b", _http.Requested);
        Assert.DoesNotContain(_http.Requested, u => u.Contains("elsewhere"));
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task AShopThatRefuses_IsLeftAloneForTheRestOfTheRun(HttpStatusCode refusal)
    {
        _http.Pages["https://shop.test/robots.txt"] = (HttpStatusCode.NotFound, "");
        _http.Pages["https://shop.test/p/a"] = (refusal, "");
        _http.Pages["https://shop.test/p/b"] = (HttpStatusCode.OK, Offer(99m));

        var found = await Sut(Shop(("A1", "/p/a"), ("B2", "/p/b"))).FetchAsync(new[] { _a, _b }, Array.Empty<CompetitorObservation>());

        Assert.Empty(found);
        Assert.DoesNotContain("https://shop.test/p/b", _http.Requested);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task WithoutReadableRobotsTxt_NothingIsFetched(HttpStatusCode status)
    {
        _http.Pages["https://shop.test/robots.txt"] = (status, "");
        _http.Pages["https://shop.test/p/a"] = (HttpStatusCode.OK, Offer(101m));

        var found = await Sut(Shop(("A1", "/p/a"))).FetchAsync(new[] { _a }, Array.Empty<CompetitorObservation>());

        Assert.Empty(found);
        Assert.Equal(new[] { "https://shop.test/robots.txt" }, _http.Requested);
    }

    [Fact]
    public async Task APageWithoutAnOffer_LosesOnlyThatPrice()
    {
        _http.Pages["https://shop.test/robots.txt"] = (HttpStatusCode.NotFound, "");
        _http.Pages["https://shop.test/p/a"] = (HttpStatusCode.OK, "<html>sold out</html>");
        _http.Pages["https://shop.test/p/b"] = (HttpStatusCode.OK, Offer(99m));

        var found = await Sut(Shop(("A1", "/p/a"), ("B2", "/p/b"))).FetchAsync(new[] { _a, _b }, Array.Empty<CompetitorObservation>());

        Assert.Equal(_b.Id, Assert.Single(found).ProductId);
    }

    [Fact]
    public void Options_RefuseUnsafeWebSettings()
    {
        Assert.Throws<InvalidOperationException>(() => new CompetitorPriceOptions { Mode = "Scrape" }.Validate());
        Assert.Throws<InvalidOperationException>(() => new CompetitorPriceOptions { Mode = "Web", RequestDelay = TimeSpan.Zero }.Validate());
        Assert.Throws<InvalidOperationException>(() => new CompetitorPriceOptions
            { Mode = "Web", Shops = { new CompetitorShopOptions { Name = "s", BaseUrl = "http://shop.test/" } } }.Validate());
        new CompetitorPriceOptions().Validate();   // the default: simulated
    }
}

[Collection(DatabaseCollection.Name)]
public class CompetitorPriceCollectionTests(DatabaseFixture db)
{
    private async Task<Product> AddProductAsync(bool active = true)
    {
        await using var ctx = db.AppContext();
        var product = new Product
        {
            Id = Guid.NewGuid(), Name = "p", Category = "toys", Cost = 70m, MinPrice = 80m, MaxPrice = 120m,
            CurrentPrice = 100m, MinMarginThreshold = 0.15m, MaxPriceChangePercent = 0.10m, IsActive = active,
        };
        ctx.Products.Add(product);
        await ctx.SaveChangesAsync();
        return product;
    }

    [RequiresDockerFact]
    public async Task TheJob_StoresSimulatedPricesForActiveProducts_ThatTheRecalculationThenReads()
    {
        var active = await AddProductAsync();
        var inactive = await AddProductAsync(active: false);

        await using (var ctx = db.AppContext())
        {
            var useCase = new CollectCompetitorPricesUseCase(
                new ProductRepository(ctx), new CompetitorPriceRepository(ctx), new SimulatedCompetitorPriceSource(TimeProvider.System), TimeProvider.System);
            await new CompetitorPriceScraperJob(useCase, NullLogger<CompetitorPriceScraperJob>.Instance).RunAsync();
        }

        await using var read = db.AppContext();
        var stored = await read.CompetitorPrices.Where(c => c.ProductId == active.Id || c.ProductId == inactive.Id).ToListAsync();
        Assert.Equal(SimulatedCompetitorPriceSource.CompetitorsOf(active.Id).OrderBy(n => n), stored.Select(s => s.CompetitorName).OrderBy(n => n));
        Assert.All(stored, s => Assert.Equal(active.Id, s.ProductId));

        var signals = await new PricePred.Infrastructure.Persistence.ProductSignalsProvider(read)
            .GetSignalsAsync(new[] { active }, DateOnly.FromDateTime(DateTime.UtcNow));
        Assert.Equal(Math.Round(stored.Average(s => s.Price), 2), Math.Round(signals[active.Id].CompetitorPrice!.Value, 2));
    }

    [RequiresDockerFact]
    public async Task Repository_LatestIsTheNewestPerCompetitor_InsideTheWindow()
    {
        var product = await AddProductAsync();
        var t = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        await using (var ctx = db.AppContext())
        {
            await new CompetitorPriceRepository(ctx).AddRangeAsync(new[]
            {
                new CompetitorObservation(product.Id, "A", 90m, t.AddDays(-400)),
                new CompetitorObservation(product.Id, "A", 95m, t.AddDays(-2)),
                new CompetitorObservation(product.Id, "A", 96m, t.AddDays(-1)),
                new CompetitorObservation(product.Id, "B", 105m, t.AddDays(-300)),
            });
        }

        await using var read = db.AppContext();
        var latest = await new CompetitorPriceRepository(read).GetLatestAsync(new[] { product.Id }, t.AddDays(-180));

        var a = Assert.Single(latest);
        Assert.Equal(("A", 96m), (a.CompetitorName, a.Price));
    }
}
