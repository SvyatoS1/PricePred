using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using PricePred.Application.Common.Exceptions;
using PricePred.Application.Common.Interfaces;
using PricePred.Application.Common.Models;
using PricePred.Infrastructure.Erp;

namespace PricePred.Infrastructure.Dynamics;

/// <summary>
/// Dynamics 365 Commerce through Retail Server (Commerce Scale Unit), authenticated as an application.
/// <para>
/// Reads use the documented pricing API GetActivePrices (learn.microsoft.com/dynamics365/commerce/pricing-apis):
/// <c>POST {RetailServer}/Commerce/Products/GetActivePrices?api-version=7.3</c> with the channel's projection domain and the
/// products' record ids. The route and headers follow Microsoft's samples but have not been run against a live tenant yet.
/// </para>
/// <para>
/// Writes are deliberately not implemented: Retail Server has no operation that stores a price (CalculateSalesDocument,
/// named in the original plan, only calculates a cart's prices). Prices are mastered in Commerce headquarters (trade
/// agreements), and which write path to use is an open decision; until then every push fails as a permanent error, visibly.
/// </para>
/// </summary>
internal sealed class DynamicsRetailClient(
    IHttpClientFactory httpClients, DynamicsTokenProvider tokens, DynamicsRetailOptions options, TimeProvider time) : IErpClient
{
    internal const string WriteNotConfiguredMessage =
        "Writing prices to Dynamics 365 is not configured: Retail Server has no price write operation " +
        "(CalculateSalesDocument only calculates prices). A write path into Commerce headquarters has to be chosen first.";

    /// <summary>Exact names matter: OData parameters are case-sensitive, so no naming policy is applied.</summary>
    private static readonly JsonSerializerOptions RequestJson = new();

    public async Task<IEnumerable<ErpPriceDto>> GetActivePricesAsync(IEnumerable<string> externalProductIds)
    {
        ArgumentNullException.ThrowIfNull(externalProductIds);

        // Retail Server identifies products by their record id (a number); an id that is not one cannot exist there.
        var idByRecordId = new Dictionary<long, string>();
        foreach (var id in externalProductIds.Distinct(StringComparer.Ordinal))
        {
            if (long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var recordId) && recordId > 0)
                idByRecordId.TryAdd(recordId, id);   // keeps the caller's spelling, e.g. leading zeros
        }
        if (idByRecordId.Count == 0) return Array.Empty<ErpPriceDto>();

        var body = new
        {
            projectDomain = new { ChannelId = options.ChannelId, CatalogId = options.CatalogId },
            productIds = idByRecordId.Keys.ToArray(),
            activeDate = time.GetUtcNow(),
            includeSimpleDiscountsInContextualPrice = false,   // the managed price, not a promotional one
            includeVariantPriceRange = false,
        };

        using var response = await SendAsync(HttpMethod.Post, "Products/GetActivePrices", JsonContent.Create(body, options: RequestJson));
        using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
        if (!json.RootElement.TryGetProperty("value", out var values) || values.ValueKind != JsonValueKind.Array)
            throw new ErpSyncException("GetActivePrices returned no \"value\" array.", isTransient: false);

        var prices = new List<ErpPriceDto>();
        foreach (var item in values.EnumerateArray())
        {
            if (!item.TryGetProperty("ProductId", out var productId) || !productId.TryGetInt64(out var recordId)) continue;
            if (!idByRecordId.TryGetValue(recordId, out var externalId)) continue;
            prices.Add(new ErpPriceDto(externalId, ActivePrice(item)));
        }
        return prices;
    }

    public Task PushRecommendedPriceAsync(string externalProductId, decimal newPrice)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(externalProductId);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(newPrice, 0m);
        throw new ErpSyncException(WriteNotConfiguredMessage, isTransient: false);
    }

    /// <summary>
    /// The channel's price after trade agreements and price adjustments (AdjustedPrice); the item's base price when no
    /// adjustment applies (some versions report 0 then). 0 = no usable price: the import counts it as missing.
    /// </summary>
    internal static decimal ActivePrice(JsonElement item)
    {
        static decimal Read(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var d) ? d : 0m;

        var adjusted = Read(item, "AdjustedPrice");
        return adjusted > 0m ? adjusted : Math.Max(0m, Read(item, "BasePrice"));
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string relativePath, HttpContent content)
    {
        const string what = "Dynamics 365 Retail Server request";
        var url = $"{options.CommerceBaseUrl}/{relativePath}?api-version={Uri.EscapeDataString(options.ApiVersion)}";

        var token = await tokens.GetAccessTokenAsync();
        using var request = new HttpRequestMessage(method, url) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Add("OUN", options.OperatingUnitNumber);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var response = await ErpHttp.SendAsync(httpClients, DynamicsRetailOptions.HttpClientName, request, what, CancellationToken.None);
        if (response.IsSuccessStatusCode) return response;

        using (response)
        {
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                // The cached token may have been revoked: fetch a new one next time. If the app is simply not registered in
                // headquarters this keeps failing, and the error text says so on the dashboard.
                tokens.Invalidate(token);
                throw await ErpHttp.ErrorAsync(response, what, CancellationToken.None, transient: true);
            }
            throw await ErpHttp.ErrorAsync(response, what, CancellationToken.None);
        }
    }
}
