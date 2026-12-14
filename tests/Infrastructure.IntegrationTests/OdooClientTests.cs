using System.Net;
using System.Text;
using System.Text.Json;
using PricePred.Application.Common.Exceptions;
using PricePred.Infrastructure.Erp;
using PricePred.Infrastructure.Erp.Odoo;

namespace PricePred.Infrastructure.IntegrationTests;

/// <summary>The Odoo client against a fake HTTP endpoint: the exact JSON-2 requests it sends and how it reads answers and errors.</summary>
public class OdooClientTests
{
    private sealed class FakeHandler : HttpMessageHandler
    {
        public readonly List<(HttpRequestMessage Request, string? Body)> Requests = new();
        public readonly List<long?> ContentLengths = new();   // as declared when the request was sent, before anyone buffered the body
        public Func<HttpRequestMessage, string?, HttpResponseMessage> Respond = (_, _) => new HttpResponseMessage(HttpStatusCode.OK);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ContentLengths.Add(request.Content?.Headers.ContentLength);
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            Requests.Add((request, body));
            return Respond(request, body);
        }
    }

    private sealed class FakeFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private readonly FakeHandler _handler = new();
    private readonly OdooOptions _options = new() { BaseUrl = "http://odoo.test:8069/", Database = "shop", ApiKey = "k3y" };

    private OdooClient Sut() => new(new FakeFactory(_handler), _options);

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static bool IsMethod(HttpRequestMessage r, string method) => r.RequestUri!.AbsolutePath.EndsWith("/" + method, StringComparison.Ordinal);

    [Fact]
    public async Task GetActivePrices_SendsOneAuthenticatedSearchRead_ByInternalReference()
    {
        _handler.Respond = (_, _) => Json("""[{"id":7,"default_code":"abc","list_price":19.99}]""");

        await Sut().GetActivePricesAsync(["abc", "abc", " ", "def"]);

        var (request, body) = Assert.Single(_handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("http://odoo.test:8069/json/2/product.template/search_read", request.RequestUri!.ToString());
        Assert.Equal("Bearer k3y", request.Headers.Authorization!.ToString());
        Assert.Equal("shop", Assert.Single(request.Headers.GetValues("X-Odoo-Database")));

        using var json = JsonDocument.Parse(body!);
        var clause = json.RootElement.GetProperty("domain")[0];
        Assert.Equal("default_code", clause[0].GetString());
        Assert.Equal("in", clause[1].GetString());
        Assert.Equal(["abc", "def"], clause[2].EnumerateArray().Select(e => e.GetString()));   // distinct, blanks dropped
        Assert.Equal(["default_code", "list_price"], json.RootElement.GetProperty("fields").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public async Task Requests_DeclareTheirLength_SoOdooIsNotSentAChunkedBody()
    {
        // Against a real Odoo, a streamed ("Transfer-Encoding: chunked") JSON body made every call hang until the timeout.
        _handler.Respond = (r, _) => IsMethod(r, "search_read") ? Json("""[{"id":42,"default_code":"abc"}]""") : Json("true");

        await Sut().GetActivePricesAsync(["abc"]);
        await Sut().PushRecommendedPriceAsync("abc", 10m);

        Assert.All(_handler.ContentLengths, length => Assert.True(length > 0));
        Assert.All(_handler.Requests, r => Assert.Null(r.Request.Headers.TransferEncodingChunked));
    }

    [Fact]
    public async Task GetActivePrices_ReturnsKnownProducts_AndLeavesOutUnknownAndAmbiguousOnes()
    {
        _handler.Respond = (_, _) => Json("""
            [{"id":1,"default_code":"abc","list_price":19.99},
             {"id":2,"default_code":"dup","list_price":5},
             {"id":3,"default_code":"dup","list_price":6},
             {"id":4,"default_code":false,"list_price":1}]
            """);

        var prices = (await Sut().GetActivePricesAsync(["abc", "dup", "missing"])).ToList();

        var only = Assert.Single(prices);
        Assert.Equal("abc", only.ExternalProductId);
        Assert.Equal(19.99m, only.Price);
    }

    [Fact]
    public async Task GetActivePrices_WithNoIds_DoesNotCallOdoo()
    {
        Assert.Empty(await Sut().GetActivePricesAsync([" ", ""]));
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task Push_FindsTheProduct_ThenWritesItsSalesPrice_RoundedToCents()
    {
        _handler.Respond = (r, _) => IsMethod(r, "search_read") ? Json("""[{"id":42,"default_code":"abc"}]""") : Json("true");

        await Sut().PushRecommendedPriceAsync("abc", 12.345m);

        Assert.Equal(2, _handler.Requests.Count);
        using var search = JsonDocument.Parse(_handler.Requests[0].Body!);
        Assert.Equal("=", search.RootElement.GetProperty("domain")[0][1].GetString());
        Assert.Equal("abc", search.RootElement.GetProperty("domain")[0][2].GetString());

        Assert.EndsWith("/json/2/product.template/write", _handler.Requests[1].Request.RequestUri!.AbsolutePath);
        using var write = JsonDocument.Parse(_handler.Requests[1].Body!);
        Assert.Equal([42L], write.RootElement.GetProperty("ids").EnumerateArray().Select(e => e.GetInt64()));
        Assert.Equal(12.35m, write.RootElement.GetProperty("vals").GetProperty("list_price").GetDecimal());
    }

    [Fact]
    public async Task Push_OfAnUnknownProduct_FailsPermanently_WithoutWriting()
    {
        _handler.Respond = (_, _) => Json("[]");

        var ex = await Assert.ThrowsAsync<ErpSyncException>(() => Sut().PushRecommendedPriceAsync("nope", 10m));

        Assert.False(ex.IsTransient);
        Assert.Contains("nope", ex.Message);
        Assert.Single(_handler.Requests);
    }

    [Fact]
    public async Task Push_OfAnAmbiguousReference_FailsPermanently_WithoutWriting()
    {
        _handler.Respond = (_, _) => Json("""[{"id":1,"default_code":"dup"},{"id":2,"default_code":"dup"}]""");

        var ex = await Assert.ThrowsAsync<ErpSyncException>(() => Sut().PushRecommendedPriceAsync("dup", 10m));

        Assert.False(ex.IsTransient);
        Assert.Contains("ambiguous", ex.Message);
        Assert.Single(_handler.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, false)]   // wrong or expired API key: configuration, no retry helps
    [InlineData(HttpStatusCode.Forbidden, false)]
    [InlineData(HttpStatusCode.NotFound, false)]        // wrong database or URL
    [InlineData(HttpStatusCode.TooManyRequests, true)]
    [InlineData(HttpStatusCode.ServiceUnavailable, true)]
    public async Task HttpErrors_AreClassified_AsTransientOrPermanent(HttpStatusCode status, bool transient)
    {
        _handler.Respond = (_, _) => Json("""{"name":"werkzeug.exceptions.Unauthorized","message":"Invalid apikey"}""", status);

        var read = await Assert.ThrowsAsync<ErpSyncException>(() => Sut().GetActivePricesAsync(["abc"]));
        var push = await Assert.ThrowsAsync<ErpSyncException>(() => Sut().PushRecommendedPriceAsync("abc", 10m));

        Assert.Equal(transient, read.IsTransient);
        Assert.Equal(transient, push.IsTransient);
        Assert.Contains($"HTTP {(int)status}", read.Message);
    }

    [Fact]
    public async Task AnUnreachableServer_IsATransientError()
    {
        _handler.Respond = (_, _) => throw new HttpRequestException("Connection refused");

        var ex = await Assert.ThrowsAsync<ErpSyncException>(() => Sut().GetActivePricesAsync(["abc"]));

        Assert.True(ex.IsTransient);
    }

    [Fact]
    public async Task AReplyThatIsNotAList_IsAPermanentError()
    {
        _handler.Respond = (_, _) => Json("""{"unexpected":true}""");

        var ex = await Assert.ThrowsAsync<ErpSyncException>(() => Sut().GetActivePricesAsync(["abc"]));

        Assert.False(ex.IsTransient);
    }

    [Fact]
    public void Options_NameEveryMissingSetting()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => new OdooOptions().Validate());

        Assert.Contains("Erp:Odoo:BaseUrl", ex.Message);
        Assert.Contains("Erp:Odoo:Database", ex.Message);
        Assert.Contains("Erp:Odoo:ApiKey", ex.Message);
    }

    [Fact]
    public void Options_RejectANonHttpUrl_AndAcceptAValidConfiguration()
    {
        Assert.Throws<InvalidOperationException>(() => new OdooOptions { BaseUrl = "ftp://x", Database = "d", ApiKey = "k" }.Validate());
        _options.Validate();
    }

    [Theory]
    [InlineData("Odoo", "Odoo")]
    [InlineData("DynamicsRetail", "Dynamics 365")]
    [InlineData("Mock", "ERP")]
    public void ErpOptions_NameTheConnectedSystem(string mode, string name) =>
        Assert.Equal(name, new ErpOptions { Mode = mode }.SystemName);
}
