namespace PricePred.Infrastructure.Competitors;

/// <summary>Bound from the "CompetitorPrices" configuration section.</summary>
public sealed class CompetitorPriceOptions
{
    /// <summary>Synthetic prices around our own, the same model the training data used. The default.</summary>
    public const string SimulatedMode = "Simulated";

    /// <summary>Prices read from the structured data (schema.org JSON-LD) of the shops listed in <see cref="Shops"/>.</summary>
    public const string WebMode = "Web";

    /// <summary>No collection: the recurring job is removed.</summary>
    public const string OffMode = "Off";

    public string Mode { get; set; } = SimulatedMode;

    /// <summary>Every 12 hours by default.</summary>
    public string Cron { get; set; } = "0 */12 * * *";

    /// <summary>
    /// Sent with every request, so a shop can see who is asking and block it. Name the organisation and a contact page here
    /// before going live; do not disguise the client as a browser.
    /// </summary>
    public string UserAgent { get; set; } = "PricePredCompetitorMonitor/1.0 (price monitoring; low volume)";

    /// <summary>Pause before every request to the same shop. A robots.txt Crawl-delay that is longer wins.</summary>
    public TimeSpan RequestDelay { get; set; } = TimeSpan.FromSeconds(3);

    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Upper limit of product pages fetched from one shop per run.</summary>
    public int MaxRequestsPerShop { get; set; } = 500;

    /// <summary>Offers in another currency are ignored.</summary>
    public string Currency { get; set; } = "UAH";

    /// <summary>
    /// The only shops the Web mode reads. Add a shop only when its terms allow automated collection (or it agreed in writing):
    /// several Ukrainian marketplaces forbid it (checked 2026-11-04: Rozetka and Comfy block automated clients; Prom.ua, Hotline and
    /// Epicentr ban automated collection in their terms). A shop that answers 403 or 429 is skipped for the rest of the run.
    /// </summary>
    public List<CompetitorShopOptions> Shops { get; set; } = new();

    public bool IsOff => string.Equals(Mode, OffMode, StringComparison.OrdinalIgnoreCase);
    public bool IsSimulated => string.Equals(Mode, SimulatedMode, StringComparison.OrdinalIgnoreCase);
    public bool IsWeb => string.Equals(Mode, WebMode, StringComparison.OrdinalIgnoreCase);

    public void Validate()
    {
        if (!IsOff && !IsSimulated && !IsWeb)
            throw new InvalidOperationException($"CompetitorPrices:Mode '{Mode}' is unknown; use '{SimulatedMode}', '{WebMode}' or '{OffMode}'.");
        if (!IsWeb) return;

        if (string.IsNullOrWhiteSpace(UserAgent)) throw new InvalidOperationException("CompetitorPrices:UserAgent must name the client.");
        if (RequestDelay < TimeSpan.FromSeconds(1)) throw new InvalidOperationException("CompetitorPrices:RequestDelay must be at least one second.");
        if (Timeout <= TimeSpan.Zero) throw new InvalidOperationException("CompetitorPrices:Timeout must be positive.");
        if (MaxRequestsPerShop <= 0) throw new InvalidOperationException("CompetitorPrices:MaxRequestsPerShop must be positive.");
        foreach (var shop in Shops)
        {
            if (string.IsNullOrWhiteSpace(shop.Name)) throw new InvalidOperationException("Every CompetitorPrices:Shops entry needs a Name.");
            if (!Uri.TryCreate(shop.BaseUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
                throw new InvalidOperationException($"CompetitorPrices shop '{shop.Name}': BaseUrl must be an absolute https URL.");
        }
    }
}

public sealed class CompetitorShopOptions
{
    /// <summary>Stored as CompetitorName.</summary>
    public string Name { get; set; } = "";

    /// <summary>https://shop.example/ — product pages must be on this host.</summary>
    public string BaseUrl { get; set; } = "";

    /// <summary>Our product's ExternalId → the URL (or path) of the same product in this shop. Matching is done by people, not guessed.</summary>
    public Dictionary<string, string> Products { get; set; } = new(StringComparer.Ordinal);
}
