using System.Globalization;
using System.Net;
using ProxyNetwork = Microsoft.AspNetCore.HttpOverrides.IPNetwork;

namespace PricePred.Web.Hosting;

/// <summary>
/// The reverse proxies whose X-Forwarded-For / X-Forwarded-Proto headers are believed ("ReverseProxy:KnownProxies" = addresses,
/// "ReverseProxy:KnownNetworks" = CIDR ranges such as a Docker network). Nothing configured means the app is reached directly
/// and the headers are ignored.
/// </summary>
internal sealed record ReverseProxySettings(IReadOnlyList<IPAddress> Proxies, IReadOnlyList<ProxyNetwork> Networks)
{
    public static ReverseProxySettings? Read(IConfiguration configuration)
    {
        var proxies = configuration.GetSection("ReverseProxy:KnownProxies").Get<string[]>() ?? Array.Empty<string>();
        var networks = configuration.GetSection("ReverseProxy:KnownNetworks").Get<string[]>() ?? Array.Empty<string>();
        if (proxies.Length == 0 && networks.Length == 0) return null;

        return new ReverseProxySettings(
            proxies.Select(p => IPAddress.TryParse(p.Trim(), out var address)
                ? address
                : throw new InvalidOperationException($"ReverseProxy:KnownProxies: '{p}' is not an IP address.")).ToList(),
            networks.Select(ParseNetwork).ToList());
    }

    private static ProxyNetwork ParseNetwork(string cidr)
    {
        var parts = cidr.Trim().Split('/');
        if (parts.Length == 2 && IPAddress.TryParse(parts[0], out var prefix)
            && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var length)
            && length <= (prefix.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? 128 : 32))
        {
            return new ProxyNetwork(prefix, length);
        }
        throw new InvalidOperationException($"ReverseProxy:KnownNetworks: '{cidr}' is not a CIDR range such as 172.18.0.0/16.");
    }
}
