namespace PricePred.Infrastructure.Erp.Odoo;

/// <summary>
/// Connection to Odoo (Community, self-hosted, or Online) through the External JSON-2 API (Odoo 19+):
/// <c>POST {BaseUrl}/json/2/{model}/{method}</c> with an API key as bearer token. Create the key in Odoo under
/// Preferences &gt; Account Security &gt; New API Key, for a user who may read and edit products; the key acts as that user.
/// </summary>
public sealed class OdooOptions
{
    /// <summary>Name of the HttpClient used for Odoo calls.</summary>
    internal const string HttpClientName = "odoo";

    /// <summary>Root of the Odoo server, e.g. "http://localhost:8069" or "https://shop.example.com".</summary>
    public string BaseUrl { get; set; } = string.Empty;

    /// <summary>Database name (sent as X-Odoo-Database; needed when the server hosts several databases).</summary>
    public string Database { get; set; } = string.Empty;

    /// <summary>API key of the integration user. Keep it out of appsettings.json: set <c>Erp__Odoo__ApiKey</c>.</summary>
    public string ApiKey { get; set; } = string.Empty;

    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Fails fast at startup, naming every missing setting.</summary>
    public void Validate()
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(BaseUrl)) problems.Add("Erp:Odoo:BaseUrl is required");
        else if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            problems.Add("Erp:Odoo:BaseUrl must be an absolute http:// or https:// URL");
        if (string.IsNullOrWhiteSpace(Database)) problems.Add("Erp:Odoo:Database is required");
        if (string.IsNullOrWhiteSpace(ApiKey)) problems.Add("Erp:Odoo:ApiKey is required");
        if (Timeout <= TimeSpan.Zero) problems.Add("Erp:Odoo:Timeout must be positive");

        if (problems.Count > 0)
            throw new InvalidOperationException($"Erp:Mode is '{ErpOptions.OdooMode}' but the configuration is incomplete: {string.Join("; ", problems)}.");
    }
}
