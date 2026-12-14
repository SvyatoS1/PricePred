using System.Net;
using Microsoft.Extensions.Logging;
using PricePred.Application.Common.Interfaces;
using PricePred.Application.Common.Models;
using PricePred.Domain.Entities;

namespace PricePred.Infrastructure.Competitors;

/// <summary>
/// Reads competitor prices from the product pages the owner listed per shop (CompetitorPrices:Shops), politely: an honest user
/// agent, robots.txt obeyed, one request at a time with a pause, and a shop that refuses (403, 429, or a hidden robots.txt) is left
/// alone for the rest of the run. Only the page's schema.org Product offer is read (<see cref="JsonLdOffer"/>).
/// A failed page loses that one price; it never fails the run.
/// </summary>
public sealed class WebCompetitorPriceSource(
    IHttpClientFactory httpClients, CompetitorPriceOptions options, TimeProvider time, ILogger<WebCompetitorPriceSource> logger)
    : ICompetitorPriceSource
{
    public const string HttpClientName = "competitor-prices";

    public string Name => "web";

    public async Task<IReadOnlyList<CompetitorObservation>> FetchAsync(
        IReadOnlyList<Product> products, IReadOnlyList<CompetitorObservation> latestKnown, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(products);
        var result = new List<CompetitorObservation>();
        if (options.Shops.Count == 0)
        {
            logger.LogWarning("CompetitorPrices:Mode is Web but no shops are listed: nothing collected.");
            return result;
        }

        var byExternalId = products.Where(p => p.ExternalId is not null).ToDictionary(p => p.ExternalId!, StringComparer.Ordinal);
        var http = httpClients.CreateClient(HttpClientName);
        foreach (var shop in options.Shops)
        {
            ct.ThrowIfCancellationRequested();
            result.AddRange(await FetchShopAsync(http, shop, byExternalId, ct));
        }
        return result;
    }

    private async Task<List<CompetitorObservation>> FetchShopAsync(
        HttpClient http, CompetitorShopOptions shop, IReadOnlyDictionary<string, Product> byExternalId, CancellationToken ct)
    {
        var found = new List<CompetitorObservation>();
        var baseUri = new Uri(shop.BaseUrl);
        var robots = await GetRobotsAsync(http, baseUri, ct);
        if (robots is null) return found;

        var delay = robots.CrawlDelay is { } crawl && crawl > options.RequestDelay ? crawl : options.RequestDelay;
        int requests = 0, disallowed = 0, missing = 0;
        foreach (var (externalId, target) in shop.Products)
        {
            if (!byExternalId.TryGetValue(externalId, out var product)) continue;   // not ours, or not active
            if (requests >= options.MaxRequestsPerShop)
            {
                logger.LogInformation("Competitor shop {Shop}: reached {Max} requests this run; the rest waits for the next run.", shop.Name, options.MaxRequestsPerShop);
                break;
            }
            if (!Uri.TryCreate(baseUri, target, out var url) || url.Scheme != Uri.UriSchemeHttps || url.Host != baseUri.Host)
            {
                logger.LogWarning("Competitor shop {Shop}: '{Url}' for product {ExternalId} is not an https page on {Host}; skipped.", shop.Name, target, externalId, baseUri.Host);
                continue;
            }
            if (!robots.IsAllowed(url.PathAndQuery))
            {
                disallowed++;
                continue;
            }

            await Task.Delay(delay, time, ct);
            requests++;
            var (status, body) = await GetAsync(http, url, ct);
            if (status is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
            {
                logger.LogWarning("Competitor shop {Shop} answered {Status}: it refuses automated requests, so it is left alone for this run.", shop.Name, (int)status);
                break;
            }
            if (status != HttpStatusCode.OK || body is null) { missing++; continue; }

            if (JsonLdOffer.FindPrice(body, options.Currency) is { } price)
                found.Add(new CompetitorObservation(product.Id, shop.Name, price, time.GetUtcNow().UtcDateTime));
            else
                missing++;
        }

        logger.LogInformation(
            "Competitor shop {Shop}: {Found} prices from {Requests} pages; {Missing} without a usable offer; {Disallowed} not fetched (robots.txt).",
            shop.Name, found.Count, requests, missing, disallowed);
        return found;
    }

    /// <summary>null = do not crawl this shop now (robots.txt hidden from us, or unreadable).</summary>
    private async Task<RobotsRules?> GetRobotsAsync(HttpClient http, Uri baseUri, CancellationToken ct)
    {
        var (status, body) = await GetAsync(http, new Uri(baseUri, "/robots.txt"), ct);
        switch (status)
        {
            case HttpStatusCode.OK:
                return RobotsRules.Parse(body ?? "", ProductToken());
            case HttpStatusCode.NotFound or HttpStatusCode.Gone:
                return RobotsRules.AllowAll;   // no robots.txt: no crawling rules published
            case HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests:
                logger.LogWarning("{Host} refused its robots.txt ({Status}): treated as a refusal, nothing fetched.", baseUri.Host, (int)status);
                return null;
            default:
                logger.LogWarning("{Host}: robots.txt unavailable ({Status}); without its rules nothing is fetched this run.", baseUri.Host, (int)status);
                return null;
        }
    }

    private string ProductToken() => options.UserAgent.Split('/', ' ')[0];

    private async Task<(HttpStatusCode Status, string? Body)> GetAsync(HttpClient http, Uri url, CancellationToken ct)
    {
        try
        {
            using var response = await http.GetAsync(url, ct);
            return (response.StatusCode, response.IsSuccessStatusCode ? await response.Content.ReadAsStringAsync(ct) : null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogInformation("Competitor page {Url} failed: {Error}", url, ex.Message);
            return (0, null);
        }
    }
}
