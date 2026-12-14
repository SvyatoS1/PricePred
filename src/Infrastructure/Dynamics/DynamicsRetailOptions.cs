using PricePred.Infrastructure.Erp;

namespace PricePred.Infrastructure.Dynamics;

/// <summary>
/// Connection to a Dynamics 365 Commerce Scale Unit (Retail Server) with an application ("client credentials") identity.
/// Setup in the tenant (learn.microsoft.com/dynamics365/commerce/dev-itpro/consume-retail-server-api): one Entra app
/// registration that exposes the Retail Server API (its Application ID URI is <see cref="ResourceUrl"/>), one client app
/// registration with a secret, and that client registered in Commerce headquarters as a Confidential/Application relying
/// party with the resource id, followed by distribution job 1110.
/// </summary>
public sealed class DynamicsRetailOptions
{
    /// <summary>Name of the HttpClient used for Entra ID and Retail Server calls.</summary>
    internal const string HttpClientName = "dynamics365";

    public string TenantId { get; set; } = string.Empty;
    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;

    /// <summary>Application ID URI of the Retail Server app registration ("api://..."): the token's resource.</summary>
    public string ResourceUrl { get; set; } = string.Empty;

    /// <summary>The Commerce Scale Unit endpoint ("Commerce Engine Public Endpoint"), with or without the trailing "/Commerce".</summary>
    public string RetailServerUrl { get; set; } = string.Empty;

    /// <summary>Operating unit number of the channel the prices are read for (sent as the OUN header).</summary>
    public string OperatingUnitNumber { get; set; } = string.Empty;

    /// <summary>Record id of the channel (projectDomain.ChannelId in GetActivePrices).</summary>
    public long ChannelId { get; set; }

    /// <summary>Catalog record id; 0 = the channel's default prices.</summary>
    public long CatalogId { get; set; }

    public string ApiVersion { get; set; } = "7.3";
    public string AuthorityHost { get; set; } = "https://login.microsoftonline.com";
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Fails fast at startup, naming every missing setting, instead of failing on the first sync hours later.</summary>
    public void Validate()
    {
        var problems = new List<string>();
        void Require(string value, string name)
        {
            if (string.IsNullOrWhiteSpace(value)) problems.Add($"Erp:DynamicsRetail:{name} is required");
        }

        Require(TenantId, nameof(TenantId));
        Require(ClientId, nameof(ClientId));
        Require(ClientSecret, nameof(ClientSecret));
        Require(ResourceUrl, nameof(ResourceUrl));
        Require(RetailServerUrl, nameof(RetailServerUrl));
        Require(OperatingUnitNumber, nameof(OperatingUnitNumber));
        Require(ApiVersion, nameof(ApiVersion));
        if (ChannelId <= 0) problems.Add("Erp:DynamicsRetail:ChannelId must be the channel's record id (> 0)");
        if (CatalogId < 0) problems.Add("Erp:DynamicsRetail:CatalogId cannot be negative");
        if (Timeout <= TimeSpan.Zero) problems.Add("Erp:DynamicsRetail:Timeout must be positive");
        foreach (var (url, name) in new[] { (RetailServerUrl, nameof(RetailServerUrl)), (AuthorityHost, nameof(AuthorityHost)) })
        {
            if (!string.IsNullOrWhiteSpace(url) && !(Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps))
                problems.Add($"Erp:DynamicsRetail:{name} must be an absolute https:// URL");
        }

        if (problems.Count > 0)
            throw new InvalidOperationException($"Erp:Mode is '{ErpOptions.DynamicsRetailMode}' but the configuration is incomplete: {string.Join("; ", problems)}.");
    }

    /// <summary>Base of the OData API, always ending in "/Commerce".</summary>
    internal string CommerceBaseUrl
    {
        get
        {
            var url = RetailServerUrl.TrimEnd('/');
            return url.EndsWith("/Commerce", StringComparison.OrdinalIgnoreCase) ? url : url + "/Commerce";
        }
    }
}
