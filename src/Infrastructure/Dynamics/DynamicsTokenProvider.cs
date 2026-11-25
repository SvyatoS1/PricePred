using System.Globalization;
using System.Net;
using System.Text.Json;
using PricePred.Application.Common.Exceptions;
using PricePred.Infrastructure.Erp;

namespace PricePred.Infrastructure.Dynamics;

/// <summary>
/// OAuth 2.0 client-credentials tokens from Microsoft Entra ID (v1 endpoint, "resource" = the Retail Server's Application ID
/// URI, as in Microsoft's Retail Server sample). Tokens are cached until shortly before they expire and refreshed by one
/// caller at a time.
/// </summary>
internal sealed class DynamicsTokenProvider(IHttpClientFactory httpClients, DynamicsRetailOptions options, TimeProvider time)
{
    /// <summary>Refresh this long before expiry, so a token never runs out in the middle of a batch.</summary>
    internal static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(5);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private CachedToken? _cached;   // read with Volatile.Read, replaced with Volatile.Write / Interlocked

    private sealed record CachedToken(string Value, DateTimeOffset ExpiresAt);

    public async Task<string> GetAccessTokenAsync(CancellationToken ct = default)
    {
        if (Fresh(Volatile.Read(ref _cached)) is { } token) return token;

        await _gate.WaitAsync(ct);
        try
        {
            if (Fresh(Volatile.Read(ref _cached)) is { } refreshedMeanwhile) return refreshedMeanwhile;
            var acquired = await RequestAsync(ct);
            Volatile.Write(ref _cached, acquired);
            return acquired.Value;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Forget <paramref name="rejectedToken"/> (Retail Server refused it, e.g. revoked); the next call fetches a new one. Only
    /// that token is dropped: a caller holding an older token must not throw away one another caller just fetched.
    /// </summary>
    public void Invalidate(string rejectedToken)
    {
        var cached = Volatile.Read(ref _cached);
        if (cached is not null && cached.Value == rejectedToken) Interlocked.CompareExchange(ref _cached, null, cached);
    }

    private string? Fresh(CachedToken? token) =>
        token is not null && token.ExpiresAt - RefreshMargin > time.GetUtcNow() ? token.Value : null;

    private async Task<CachedToken> RequestAsync(CancellationToken ct)
    {
        var url = $"{options.AuthorityHost.TrimEnd('/')}/{Uri.EscapeDataString(options.TenantId)}/oauth2/token";
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["client_id"] = options.ClientId,
                ["client_secret"] = options.ClientSecret,
                ["resource"] = options.ResourceUrl,
            }),
        };

        using var response = await ErpHttp.SendAsync(httpClients, DynamicsRetailOptions.HttpClientName, request, "Microsoft Entra ID token request", ct);
        if (!response.IsSuccessStatusCode)
        {
            // 400/401 here means wrong tenant, client id, secret or resource: no retry fixes configuration.
            throw await ErpHttp.ErrorAsync(response, "Microsoft Entra ID token request", ct,
                transient: response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout || (int)response.StatusCode >= 500);
        }

        using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        var root = json.RootElement;
        if (!root.TryGetProperty("access_token", out var accessToken) || accessToken.GetString() is not { Length: > 0 } value)
            throw new ErpSyncException("Microsoft Entra ID returned no access_token.", isTransient: false);

        // The v1 endpoint sends expires_in as a string ("3599"), v2 as a number; accept both. Unknown: assume a short life.
        var seconds = root.TryGetProperty("expires_in", out var expiresIn) ? ReadSeconds(expiresIn) : null;
        return new CachedToken(value, time.GetUtcNow().AddSeconds(seconds ?? RefreshMargin.TotalSeconds * 2));
    }

    private static double? ReadSeconds(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Number when value.TryGetDouble(out var n) => n,
        JsonValueKind.String when double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var s) => s,
        _ => null,
    };
}
