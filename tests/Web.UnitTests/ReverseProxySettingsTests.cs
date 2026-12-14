using System.Net;
using Microsoft.Extensions.Configuration;
using PricePred.Web.Hosting;

namespace PricePred.Web.UnitTests;

public class ReverseProxySettingsTests
{
    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build();

    [Fact]
    public void NothingConfigured_MeansTheForwardedHeadersAreIgnored()
    {
        Assert.Null(ReverseProxySettings.Read(Config()));
    }

    [Fact]
    public void ProxiesAndNetworks_AreParsed()
    {
        var settings = ReverseProxySettings.Read(Config(
            ("ReverseProxy:KnownProxies:0", "10.0.0.5"), ("ReverseProxy:KnownProxies:1", "::1"),
            ("ReverseProxy:KnownNetworks:0", "172.18.0.0/16")))!;

        Assert.Equal(new[] { IPAddress.Parse("10.0.0.5"), IPAddress.IPv6Loopback }, settings.Proxies);
        var network = Assert.Single(settings.Networks);
        Assert.Equal((IPAddress.Parse("172.18.0.0"), 16), (network.Prefix, network.PrefixLength));
        Assert.True(network.Contains(IPAddress.Parse("172.18.4.20")));
    }

    [Theory]
    [InlineData("ReverseProxy:KnownProxies:0", "proxy.local")]
    [InlineData("ReverseProxy:KnownNetworks:0", "172.18.0.0")]
    [InlineData("ReverseProxy:KnownNetworks:0", "172.18.0.0/33")]
    [InlineData("ReverseProxy:KnownNetworks:0", "nonsense/8")]
    public void AMistypedEntry_StopsTheAppAtStartup_NamingIt(string key, string value)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => ReverseProxySettings.Read(Config((key, value))));

        Assert.Contains(value, ex.Message);
    }
}
