using System.Globalization;
using System.Text.Json;
using AngleSharp.Html.Parser;

namespace PricePred.Infrastructure.Competitors;

/// <summary>
/// Reads a product's price from the page's own schema.org structured data (application/ld+json), never from visible text:
/// a number guessed from the page could belong to a neighbouring product, an instalment or an old price.
/// </summary>
public static class JsonLdOffer
{
    private static readonly HtmlParser Parser = new();

    /// <summary>The first Product offer in <paramref name="currency"/>, or null when the page has none.</summary>
    public static decimal? FindPrice(string html, string currency)
    {
        var document = Parser.ParseDocument(html ?? "");
        foreach (var script in document.QuerySelectorAll("script[type='application/ld+json']"))
        {
            JsonDocument json;
            try
            {
                json = JsonDocument.Parse(script.TextContent, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            }
            catch (JsonException)
            {
                continue;   // one broken block must not hide a valid one
            }
            using (json)
            {
                foreach (var product in Products(json.RootElement))
                {
                    if (PriceOf(product, currency) is { } price) return price;
                }
            }
        }
        return null;
    }

    private static IEnumerable<JsonElement> Products(JsonElement node)
    {
        if (node.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in node.EnumerateArray())
                foreach (var p in Products(item)) yield return p;
            yield break;
        }
        if (node.ValueKind != JsonValueKind.Object) yield break;

        if (IsType(node, "Product")) yield return node;
        if (node.TryGetProperty("@graph", out var graph))
            foreach (var p in Products(graph)) yield return p;
    }

    private static decimal? PriceOf(JsonElement product, string currency)
    {
        if (!product.TryGetProperty("offers", out var offers)) return null;
        foreach (var offer in offers.ValueKind == JsonValueKind.Array ? offers.EnumerateArray().ToArray() : new[] { offers })
        {
            if (offer.ValueKind != JsonValueKind.Object) continue;
            if (!offer.TryGetProperty("priceCurrency", out var c) || c.ValueKind != JsonValueKind.String
                || !string.Equals(c.GetString(), currency, StringComparison.OrdinalIgnoreCase)) continue;

            // An AggregateOffer (many sellers) has no single price: its lowest is the closest thing to a competitor's price.
            var field = IsType(offer, "AggregateOffer") ? "lowPrice" : "price";
            if (offer.TryGetProperty(field, out var p) && Number(p) is > 0m and var price) return price;
        }
        return null;
    }

    private static bool IsType(JsonElement node, string type)
    {
        if (!node.TryGetProperty("@type", out var t)) return false;
        return t.ValueKind switch
        {
            JsonValueKind.String => t.GetString() == type,
            JsonValueKind.Array => t.EnumerateArray().Any(x => x.ValueKind == JsonValueKind.String && x.GetString() == type),
            _ => false,
        };
    }

    private static decimal? Number(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Number when value.TryGetDecimal(out var d) => d,
        JsonValueKind.String when decimal.TryParse(value.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var d) => d,
        _ => null,
    };
}
