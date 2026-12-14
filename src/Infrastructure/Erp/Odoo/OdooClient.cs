using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using PricePred.Application.Common.Exceptions;
using PricePred.Application.Common.Interfaces;
using PricePred.Application.Common.Models;

namespace PricePred.Infrastructure.Erp.Odoo;

/// <summary>
/// Odoo through the External JSON-2 API (docs: odoo.com/documentation/19.0/developer/reference/external_rpc_api.html).
/// <para>
/// Products are matched by their <b>internal reference</b> (<c>default_code</c>): <c>Product.ExternalId</c> holds that code,
/// which people can see and set in Odoo, unlike a database id that changes between installations. The price is the sales
/// price of the product template (<c>list_price</c>), in the company's currency. Archived products are not found.
/// </para>
/// <para>
/// A reference that matches more than one product cannot be told apart, so it is never guessed: a read leaves it out (the
/// import counts it as missing) and a push fails permanently with a message naming the code.
/// </para>
/// </summary>
internal sealed class OdooClient(IHttpClientFactory httpClients, OdooOptions options) : IErpClient
{
    private const string Model = "product.template";

    /// <summary>Odoo's default decimal precision for product prices; more places would be rounded by Odoo anyway.</summary>
    private const int PriceDecimals = 2;

    public async Task<IEnumerable<ErpPriceDto>> GetActivePricesAsync(IEnumerable<string> externalProductIds)
    {
        ArgumentNullException.ThrowIfNull(externalProductIds);

        var codes = externalProductIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToList();
        if (codes.Count == 0) return Array.Empty<ErpPriceDto>();

        var rows = await FindAsync("in", codes, "list_price");
        var prices = new List<ErpPriceDto>();
        foreach (var group in rows.GroupBy(r => r.Code, StringComparer.Ordinal))
        {
            if (group.Count() != 1) continue;   // ambiguous: not guessed
            prices.Add(new ErpPriceDto(group.Key, group.Single().ListPrice));
        }
        return prices;
    }

    public async Task PushRecommendedPriceAsync(string externalProductId, decimal newPrice)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(externalProductId);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(newPrice, 0m);

        var matches = await FindAsync("=", [externalProductId], "id");
        if (matches.Count == 0)
            throw new ErpSyncException($"Odoo has no active product with internal reference '{externalProductId}'.", isTransient: false);
        if (matches.Count > 1)
            throw new ErpSyncException(
                $"Odoo has {matches.Count} products with internal reference '{externalProductId}'; the price was not written because the product is ambiguous.",
                isTransient: false);

        using var _ = await CallAsync("write", new Dictionary<string, object?>
        {
            ["ids"] = new[] { matches[0].Id },
            ["vals"] = new Dictionary<string, object?> { ["list_price"] = Math.Round(newPrice, PriceDecimals, MidpointRounding.AwayFromZero) },
        });
    }

    private sealed record Row(long Id, string Code, decimal ListPrice);

    /// <summary>Active product templates whose internal reference matches (<paramref name="op"/> is "=" or "in").</summary>
    private async Task<List<Row>> FindAsync(string op, IReadOnlyCollection<string> codes, string extraField)
    {
        using var response = await CallAsync("search_read", new Dictionary<string, object?>
        {
            ["domain"] = new object[] { new object[] { "default_code", op, op == "=" ? codes.Single() : codes } },
            ["fields"] = new[] { "default_code", extraField },
        });

        if (response.RootElement.ValueKind != JsonValueKind.Array)
            throw new ErpSyncException("Odoo search_read returned something other than a list.", isTransient: false);

        var rows = new List<Row>();
        foreach (var item in response.RootElement.EnumerateArray())
        {
            // "default_code" is false (not null) when a product has no reference; the domain excludes those, but stay defensive.
            if (item.TryGetProperty("default_code", out var code) && code.ValueKind == JsonValueKind.String
                && code.GetString() is { Length: > 0 } text
                && item.TryGetProperty("id", out var id) && id.TryGetInt64(out var idValue))
            {
                var price = item.TryGetProperty("list_price", out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetDecimal(out var d) ? d : 0m;
                rows.Add(new Row(idValue, text, price));
            }
        }
        return rows;
    }

    /// <summary>One JSON-2 call; the caller disposes the returned document.</summary>
    private async Task<JsonDocument> CallAsync(string method, Dictionary<string, object?> body)
    {
        var what = $"Odoo {Model}.{method} request";
        var url = $"{options.BaseUrl.TrimEnd('/')}/json/2/{Model}/{method}";

        // A string body is sent with a Content-Length. JsonContent would stream it as "Transfer-Encoding: chunked", which Odoo's
        // HTTP server may not read (found against a real Odoo: requests hung until the timeout).
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.ApiKey);
        request.Headers.Add("X-Odoo-Database", options.Database);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var response = await ErpHttp.SendAsync(httpClients, OdooOptions.HttpClientName, request, what, CancellationToken.None);
        if (!response.IsSuccessStatusCode)
            throw await ErpHttp.ErrorAsync(response, what, CancellationToken.None);

        try
        {
            return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
        }
        catch (JsonException ex)
        {
            throw new ErpSyncException($"{what} returned a response that is not JSON: {ex.Message}", isTransient: false, ex);
        }
    }
}
