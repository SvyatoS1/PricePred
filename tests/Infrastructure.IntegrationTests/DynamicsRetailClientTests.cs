using System.Net;
using System.Text;
using System.Text.Json;
using PricePred.Application.Common.Exceptions;
using PricePred.Infrastructure.Dynamics;

namespace PricePred.Infrastructure.IntegrationTests;

/// <summary>The Retail Server client against a fake HTTP endpoint: the exact requests it sends and how it reads answers and errors.</summary>
public class DynamicsRetailClientTests
{
    private sealed class FakeHandler : HttpMessageHandler
    {
        public readonly List<(HttpRequestMessage Request, string? Body)> Requests = new();
        public Func<HttpRequestMessage, HttpResponseMessage> Respond = _ => new HttpResponseMessage(HttpStatusCode.OK);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add((request, request.Content is null ? null : await request.Content.ReadAsStringAsync(ct)));
            return Respond(request);
        }
    }

    private sealed class FakeFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class ManualTime : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 10, 25, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private const string Prices = """
        {"@odata.context":"https://scu/Commerce/$metadata#Collection(ProductPrice)","value":[
          {"ProductId":68719489871,"BasePrice":19.99,"TradeAgreementPrice":0,"AdjustedPrice":17.5,"CustomerContextualPrice":15,"CurrencyCode":"USD"},
          {"ProductId":22,"BasePrice":30,"AdjustedPrice":0},
          {"ProductId":999,"BasePrice":1,"AdjustedPrice":1}
        ]}
        """;

    private readonly FakeHandler _handler = new();
    private readonly ManualTime _time = new();
    private readonly DynamicsRetailOptions _options = new()
    {
        TenantId = "contoso.onmicrosoft.com", ClientId = "client-id", ClientSecret = "s3cret", ResourceUrl = "api://retail-server",
        RetailServerUrl = "https://scu.commerce.dynamics.com/", OperatingUnitNumber = "128", ChannelId = 5637144592,
    };

    private DynamicsRetailClient Sut()
    {
        var factory = new FakeFactory(_handler);
        return new DynamicsRetailClient(factory, new DynamicsTokenProvider(factory, _options, _time), _options, _time);
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static bool IsTokenRequest(HttpRequestMessage r) => r.RequestUri!.Host == "login.microsoftonline.com";

    private int _tokensIssued;

    /// <summary>Entra ID issues numbered tokens (expires_in as the v1 endpoint sends it: a string); Retail Server answers with <paramref name="retail"/>.</summary>
    private void Respond(Func<HttpResponseMessage> retail, string expiresIn = "\"3599\"") =>
        _handler.Respond = r => IsTokenRequest(r)
            ? Json($$"""{"token_type":"Bearer","expires_in":{{expiresIn}},"access_token":"tok-{{++_tokensIssued}}"}""")
            : retail();

    private List<(HttpRequestMessage Request, string? Body)> RetailRequests => _handler.Requests.Where(r => !IsTokenRequest(r.Request)).ToList();

    [Fact]
    public async Task GetActivePrices_AuthenticatesAsTheApplication_WithTheClientCredentialsGrant()
    {
        Respond(() => Json(Prices));

        await Sut().GetActivePricesAsync(new[] { "68719489871" });

        var (token, body) = _handler.Requests[0];
        Assert.Equal(HttpMethod.Post, token.Method);
        Assert.Equal("https://login.microsoftonline.com/contoso.onmicrosoft.com/oauth2/token", token.RequestUri!.ToString());
        var form = body!.Split('&').Select(kv => kv.Split('=')).ToDictionary(kv => kv[0], kv => Uri.UnescapeDataString(kv[1]));
        Assert.Equal("client_credentials", form["grant_type"]);
        Assert.Equal("client-id", form["client_id"]);
        Assert.Equal("s3cret", form["client_secret"]);
        Assert.Equal("api://retail-server", form["resource"]);
    }

    [Fact]
    public async Task GetActivePrices_SendsTheDocumentedPricingRequest()
    {
        Respond(() => Json(Prices));

        await Sut().GetActivePricesAsync(new[] { "68719489871", "22" });

        var (request, body) = Assert.Single(RetailRequests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://scu.commerce.dynamics.com/Commerce/Products/GetActivePrices?api-version=7.3", request.RequestUri!.ToString());
        Assert.Equal("Bearer tok-1", request.Headers.Authorization!.ToString());
        Assert.Equal("128", Assert.Single(request.Headers.GetValues("OUN")));

        using var json = JsonDocument.Parse(body!);
        var root = json.RootElement;
        Assert.Equal(5637144592, root.GetProperty("projectDomain").GetProperty("ChannelId").GetInt64());   // PascalCase inside, as documented
        Assert.Equal(0, root.GetProperty("projectDomain").GetProperty("CatalogId").GetInt64());
        Assert.Equal(new long[] { 68719489871, 22 }, root.GetProperty("productIds").EnumerateArray().Select(e => e.GetInt64()));
        Assert.Equal(_time.Now, root.GetProperty("activeDate").GetDateTimeOffset());
        Assert.False(root.GetProperty("includeSimpleDiscountsInContextualPrice").GetBoolean());
    }

    [Fact]
    public async Task GetActivePrices_ReadsTheAdjustedPrice_FallsBackToTheBasePrice_AndIgnoresProductsNotAskedFor()
    {
        Respond(() => Json(Prices));

        var prices = (await Sut().GetActivePricesAsync(new[] { "68719489871", "00022" })).ToList();

        Assert.Equal(2, prices.Count);
        Assert.Equal(17.5m, prices.Single(p => p.ExternalProductId == "68719489871").Price);   // not the discounted contextual price
        Assert.Equal(30m, prices.Single(p => p.ExternalProductId == "00022").Price);          // the caller's own spelling comes back
    }

    [Fact]
    public async Task IdsThatAreNotRecordIds_AreNeverSent_AndNoCallIsMadeForNone()
    {
        Respond(() => Json(Prices));

        Assert.Empty(await Sut().GetActivePricesAsync(new[] { "4e8f7a2b9c", "", "-5" }));
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task TheTokenIsReused_UntilItIsAboutToExpire()
    {
        Respond(() => Json(Prices), expiresIn: "3600");   // the v2 endpoint's numeric form is read too
        var sut = Sut();

        await sut.GetActivePricesAsync(new[] { "22" });
        _time.Now = _time.Now.AddMinutes(50);
        await sut.GetActivePricesAsync(new[] { "22" });
        Assert.Equal(1, _tokensIssued);

        _time.Now = _time.Now.AddMinutes(6);   // 56 minutes: inside the 5-minute refresh margin
        await sut.GetActivePricesAsync(new[] { "22" });

        Assert.Equal(2, _tokensIssued);
        Assert.Equal("Bearer tok-2", RetailRequests[^1].Request.Headers.Authorization!.ToString());
    }

    [Fact]
    public async Task WrongCredentials_AreAPermanentError_ThatNamesTheStep()
    {
        _handler.Respond = r => IsTokenRequest(r)
            ? Json("""{"error":"invalid_client","error_description":"AADSTS7000215: Invalid client secret provided."}""", HttpStatusCode.Unauthorized)
            : Json(Prices);

        var ex = await Assert.ThrowsAsync<DynamicsSyncException>(() => Sut().GetActivePricesAsync(new[] { "22" }));

        Assert.False(ex.IsTransient);
        Assert.Contains("Microsoft Entra ID token request", ex.Message);
        Assert.Contains("401", ex.Message);
        Assert.Contains("AADSTS7000215", ex.Message);
        Assert.DoesNotContain("s3cret", ex.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, true)]
    [InlineData(HttpStatusCode.TooManyRequests, true)]
    [InlineData(HttpStatusCode.RequestTimeout, true)]
    [InlineData(HttpStatusCode.BadRequest, false)]
    [InlineData(HttpStatusCode.NotFound, false)]
    public async Task RetailServerErrors_AreClassifiedAsTemporaryOrPermanent(HttpStatusCode status, bool transient)
    {
        Respond(() => Json("""{"error":{"code":"x","message":"something"}}""", status));

        var ex = await Assert.ThrowsAsync<DynamicsSyncException>(() => Sut().GetActivePricesAsync(new[] { "22" }));

        Assert.Equal(transient, ex.IsTransient);
        Assert.Contains(((int)status).ToString(), ex.Message);
    }

    [Fact]
    public async Task ARejectedToken_IsDropped_SoTheNextCallAuthenticatesAgain()
    {
        var calls = 0;
        Respond(() => ++calls == 1 ? new HttpResponseMessage(HttpStatusCode.Unauthorized) : Json(Prices));
        var sut = Sut();

        Assert.True((await Assert.ThrowsAsync<DynamicsSyncException>(() => sut.GetActivePricesAsync(new[] { "22" }))).IsTransient);
        await sut.GetActivePricesAsync(new[] { "22" });

        Assert.Equal(2, _tokensIssued);
    }

    [Fact]
    public async Task NetworkFailures_AreTemporary()
    {
        _handler.Respond = _ => throw new HttpRequestException("No such host is known.");

        var ex = await Assert.ThrowsAsync<DynamicsSyncException>(() => Sut().GetActivePricesAsync(new[] { "22" }));

        Assert.True(ex.IsTransient);
    }

    [Fact]
    public async Task AnAnswerWithoutAValueArray_IsAPermanentError()
    {
        Respond(() => Json("""{"unexpected":true}"""));

        Assert.False((await Assert.ThrowsAsync<DynamicsSyncException>(() => Sut().GetActivePricesAsync(new[] { "22" }))).IsTransient);
    }

    [Fact]
    public async Task ABaseUrlThatAlreadyEndsInCommerce_IsNotDoubled()
    {
        _options.RetailServerUrl = "https://scu.commerce.dynamics.com/Commerce";
        Respond(() => Json(Prices));

        await Sut().GetActivePricesAsync(new[] { "22" });

        Assert.StartsWith("https://scu.commerce.dynamics.com/Commerce/Products/", RetailRequests[0].Request.RequestUri!.ToString());
    }

    [Fact]
    public async Task WritingAPrice_FailsPermanently_WithAnExplanation_UntilAWritePathIsChosen()
    {
        var ex = await Assert.ThrowsAsync<DynamicsSyncException>(() => Sut().PushRecommendedPriceAsync("22", 10m));

        Assert.False(ex.IsTransient);
        Assert.Contains("CalculateSalesDocument", ex.Message);
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public void IncompleteConfiguration_NamesEveryMissingSetting()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => new DynamicsRetailOptions { RetailServerUrl = "http://insecure" }.Validate());

        foreach (var name in new[] { "TenantId", "ClientId", "ClientSecret", "ResourceUrl", "OperatingUnitNumber", "ChannelId" })
            Assert.Contains(name, ex.Message);
        Assert.Contains("https://", ex.Message);
    }

    [Fact]
    public void CompleteConfiguration_IsAccepted()
    {
        _options.Validate();
    }
}
