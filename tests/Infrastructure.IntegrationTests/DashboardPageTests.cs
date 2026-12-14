using System.Net;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PricePred.Application.Common.Interfaces;
using PricePred.Domain.Entities;
using PricePred.Domain.Enums;
using PricePred.Infrastructure.Identity;
using PricePred.Infrastructure.Persistence;
using PricePred.Infrastructure.Persistence.Repositories;

namespace PricePred.Infrastructure.IntegrationTests;

/// <summary>
/// The real server-rendered dashboard over HTTP: login form, redirects, the review queue HTML, logout with CSRF protection,
/// the hub's authorization and live push. Runs in an isolated database so the queue contents are exactly known.
/// </summary>
[Collection(DatabaseCollection.Name)]
public partial class DashboardPageTests(DatabaseFixture db) : IAsyncLifetime
{
    private const string Password = "S3cret-test-password!";
    private const string Email = "ui-manager@test.local";

    private WebAppFactory _factory = null!;
    private AppDbContext _ctx = null!;
    private Product _shoes = null!;

    public async Task InitializeAsync()
    {
        _ctx = await db.CreateIsolatedOwnerContextAsync();
        _ctx.Users.Add(new User { Id = Guid.NewGuid(), Email = Email, Role = UserRole.PricingManager, PasswordHash = UserAuthenticator.Hash(Password) });
        _shoes = new Product
        {
            Id = Guid.NewGuid(), Name = "Кросівки Test", Category = "sports", Cost = 60m, MinPrice = 80m, MaxPrice = 130m, CurrentPrice = 100m,
            MinMarginThreshold = 0.15m, MaxPriceChangePercent = 0.10m,
        };
        _ctx.Products.Add(_shoes);
        await _ctx.SaveChangesAsync();
        await new PriceRecommendationRepository(_ctx).SaveRangeAsync(new[]
        {
            new PriceRecommendation
            {
                Id = Guid.NewGuid(), ProductId = _shoes.Id, RecommendedPrice = 108m, PredictedDemand = 4f, ElasticityCoefficient = -1m,
                Status = RecommendationStatus.PendingReview, CreatedAt = DateTime.UtcNow, ConstraintBound = PriceBound.Upper,
            },
        });

        // the isolated database is owned by "postgres"; the app role has no grants there, so the app connects as the owner
        _factory = new WebAppFactory(_ctx.Database.GetConnectionString()!, useTestAuth: false);
    }

    public async Task DisposeAsync()
    {
        await _factory.DisposeAsync();
        await _ctx.DisposeAsync();
    }

    /// <summary>Redirect target as path+query, whether the server sent a relative or an absolute URL.</summary>
    private static string Relative(HttpResponseMessage response) =>
        new Uri(new Uri("https://localhost"), response.Headers.Location!.OriginalString).PathAndQuery;

    private HttpClient NewClient() => _factory.CreateClient(new WebApplicationFactoryClientOptions
    {
        AllowAutoRedirect = false, HandleCookies = true, BaseAddress = new Uri("https://localhost"),
    });

    [GeneratedRegex("""<input[^>]*name="(?<name>[^"]+)"[^>]*value="(?<value>[^"]*)"[^>]*>""", RegexOptions.IgnoreCase)]
    private static partial Regex HiddenInputs();

    /// <summary>Hidden fields of a server-rendered form (antiforgery token, _handler), HTML-decoded.</summary>
    private static Dictionary<string, string> HiddenFields(string html) =>
        HiddenInputs().Matches(html)
            .Where(m => m.Value.Contains("type=\"hidden\"", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(m => m.Groups["name"].Value, m => WebUtility.HtmlDecode(m.Groups["value"].Value));

    private async Task<HttpResponseMessage> LoginAsync(HttpClient client, string email, string password)
    {
        var page = await client.GetStringAsync("/login");
        var form = HiddenFields(page);
        form["Input.Email"] = email;
        form["Input.Password"] = password;
        return await client.PostAsync("/login", new FormUrlEncodedContent(form));
    }

    // ---------------------------------------------------------------- account lockout
    [RequiresDockerFact]
    public async Task TooManyWrongPasswords_TheLoginPageSaysTheAccountIsLockedAndUntilWhen_EvenForTheRightPassword()
    {
        using var client = NewClient();
        for (var i = 0; i < 5; i++) await LoginAsync(client, Email, "wrong");

        var response = await LoginAsync(client, Email, Password);
        var html = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);   // the form again, no sign-in cookie
        Assert.Contains("Забагато невдалих спроб входу. Спробуйте знову після", html);
        Assert.DoesNotContain("pricepred.auth=", string.Join(";", response.Headers.TryGetValues("Set-Cookie", out var c) ? c : Array.Empty<string>()));
    }

    // ---------------------------------------------------------------- redirects & static assets
    [RequiresDockerFact]
    public async Task AnonymousVisitors_AreSentToTheLoginPage_RememberingWhereTheyWereGoing()
    {
        using var client = NewClient();

        var home = await client.GetAsync("/");
        var history = await client.GetAsync($"/products/{_shoes.Id}/history");

        Assert.Equal(HttpStatusCode.Redirect, home.StatusCode);
        Assert.StartsWith("/login?returnUrl=", Relative(home));
        Assert.Equal(HttpStatusCode.Redirect, history.StatusCode);
        Assert.Contains(Uri.EscapeDataString($"/products/{_shoes.Id}/history"), Relative(history));
    }

    [RequiresDockerFact]
    public async Task TheStylesheet_IsServed_WithTheValidatedChartColors()
    {
        using var client = NewClient();

        var response = await client.GetAsync("/app.css");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/css", response.Content.Headers.ContentType!.MediaType);
        var css = await response.Content.ReadAsStringAsync();
        Assert.Contains("--pos: #2a78d6", css);
        Assert.Contains("--neg: #e34948", css);
        Assert.Contains("prefers-color-scheme: dark", css);
    }

    // ---------------------------------------------------------------- login form
    [RequiresDockerFact]
    public async Task LoginPage_IsAUkrainianFormWithAnAntiforgeryToken()
    {
        using var client = NewClient();

        var response = await client.GetAsync("/login");
        var html = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("lang=\"uk\"", html);
        Assert.Contains("Вхід до системи", html);
        Assert.Contains("Електронна пошта", html);
        Assert.Contains("Пароль", html);
        Assert.Contains("__RequestVerificationToken", html);
        Assert.Contains("_handler", html);
        Assert.Contains("autocomplete=\"current-password\"", html);
    }

    [RequiresDockerFact]
    public async Task WrongPassword_ShowsAnErrorAndDoesNotSignIn()
    {
        using var client = NewClient();

        var response = await LoginAsync(client, Email, "wrong-password");
        var html = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Невірна електронна пошта або пароль.", html);
        Assert.Equal(HttpStatusCode.Redirect, (await client.GetAsync("/")).StatusCode); // still anonymous
    }

    [RequiresDockerFact]
    public async Task LoginWithoutTheAntiforgeryToken_IsRejected()
    {
        using var client = NewClient();

        var response = await client.PostAsync("/login", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["_handler"] = "login", ["Input.Email"] = Email, ["Input.Password"] = Password,
        }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [RequiresDockerFact]
    public async Task EmptyForm_ShowsValidationMessages()
    {
        using var client = NewClient();

        var html = await (await LoginAsync(client, "", "")).Content.ReadAsStringAsync();

        Assert.Contains("Вкажіть електронну пошту.", html);
        Assert.Contains("Вкажіть пароль.", html);
    }

    [RequiresDockerFact]
    public async Task SuccessfulLogin_RedirectsToWhereTheUserWasGoing_AndSetsASecureHttpOnlyCookie()
    {
        using var client = NewClient();
        var page = await client.GetStringAsync($"/login?returnUrl={Uri.EscapeDataString("/products/x/history")}");
        var form = HiddenFields(page);
        form["Input.Email"] = Email;
        form["Input.Password"] = Password;

        var response = await client.PostAsync($"/login?returnUrl={Uri.EscapeDataString("/products/x/history")}", new FormUrlEncodedContent(form));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/products/x/history", Relative(response));
        var cookie = Assert.Single(response.Headers.GetValues("Set-Cookie"), c => c.StartsWith("pricepred.auth=", StringComparison.Ordinal));
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", cookie, StringComparison.OrdinalIgnoreCase);
    }

    [RequiresDockerFact]
    public async Task LoginReturnUrl_CannotBeUsedAsAnOpenRedirect()
    {
        using var client = NewClient();
        var page = await client.GetStringAsync("/login");
        var form = HiddenFields(page);
        form["Input.Email"] = Email;
        form["Input.Password"] = Password;

        var response = await client.PostAsync($"/login?returnUrl={Uri.EscapeDataString("https://evil.example/x")}", new FormUrlEncodedContent(form));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/", Relative(response));
    }

    // ---------------------------------------------------------------- the dashboard itself
    [RequiresDockerFact]
    public async Task SignedInManager_GetsTheServerRenderedReviewQueue_WithTheirNameInTheHeader()
    {
        using var client = NewClient();
        Assert.Equal(HttpStatusCode.Redirect, (await LoginAsync(client, Email, Password)).StatusCode);

        var response = await client.GetAsync("/");
        var html = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Рекомендації щодо цін", html);
        Assert.Contains("Кросівки Test", html);                 // prerendered row, no JavaScript needed for the first paint
        Assert.Contains("108,00", html);
        Assert.Contains("верхня межа", html);
        Assert.Contains("Знайдено:", html);
        Assert.Contains(Email, html);                           // current user in the header
        Assert.Contains("action=\"/auth/logout\"", html);
        Assert.Contains("blazor.web.js", html);
    }

    [RequiresDockerFact]
    public async Task UntrustedProductNames_AreHtmlEscaped_EvenWithCyrillicAllowedThrough()
    {
        const string payload = "<img src=x onerror=alert(1)> Кросівки";
        var evil = new Product
        {
            Id = Guid.NewGuid(), Name = payload, Category = "<script>alert(2)</script>", Cost = 60m, MinPrice = 80m, MaxPrice = 130m,
            CurrentPrice = 100m, MinMarginThreshold = 0.15m, MaxPriceChangePercent = 0.10m,
        };
        _ctx.Products.Add(evil);
        await _ctx.SaveChangesAsync();
        await new PriceRecommendationRepository(_ctx).SaveRangeAsync(new[]
        {
            new PriceRecommendation { Id = Guid.NewGuid(), ProductId = evil.Id, RecommendedPrice = 109m, CreatedAt = DateTime.UtcNow },
        });
        using var client = NewClient();
        await LoginAsync(client, Email, Password);

        var html = await client.GetStringAsync("/");

        Assert.DoesNotContain("<img src=x", html);
        Assert.DoesNotContain("<script>alert(2)", html);
        Assert.Contains("&lt;img src=x onerror=alert(1)&gt;", html);
        Assert.Contains("Кросівки", html);   // the Cyrillic part is not entity-encoded
    }

    [RequiresDockerFact]
    public async Task HistoryPage_ShowsTheReadOnlyAuditLogAndAllRecommendations()
    {
        using var client = NewClient();
        await LoginAsync(client, Email, Password);

        var html = await client.GetStringAsync($"/products/{_shoes.Id}/history");

        Assert.Contains("Історія змін цін: Кросівки Test", html);
        Assert.Contains("Журнал лише для читання", html);
        Assert.Contains("Змін цін ще не було.", html);
        Assert.Contains("Усі рекомендації щодо цього товару", html);
        Assert.Contains("Очікує перегляду", html);
    }

    [RequiresDockerFact]
    public async Task HistoryPage_ForAnUnknownProduct_SaysSo()
    {
        using var client = NewClient();
        await LoginAsync(client, Email, Password);

        var html = await client.GetStringAsync($"/products/{Guid.NewGuid()}/history");

        Assert.Contains("Товар не знайдено", html);
    }

    // ---------------------------------------------------------------- logout
    [RequiresDockerFact]
    public async Task Logout_WithTheAntiforgeryToken_EndsTheSession()
    {
        using var client = NewClient();
        await LoginAsync(client, Email, Password);
        var home = await client.GetStringAsync("/");
        var token = HiddenFields(home)["__RequestVerificationToken"];

        var response = await client.PostAsync("/auth/logout", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token,
        }));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/login", Relative(response));
        Assert.Equal(HttpStatusCode.Redirect, (await client.GetAsync("/")).StatusCode); // signed out
    }

    [RequiresDockerFact]
    public async Task Logout_WithoutTheToken_IsRejectedAndTheSessionSurvives()
    {
        using var client = NewClient();
        await LoginAsync(client, Email, Password);

        var response = await client.PostAsync("/auth/logout", new FormUrlEncodedContent(new Dictionary<string, string>()));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/")).StatusCode);
    }

    // ---------------------------------------------------------------- hub
    [RequiresDockerFact]
    public async Task TheHub_RequiresASignedInManager()
    {
        using var anonymous = NewClient();
        using var signedIn = NewClient();
        await LoginAsync(signedIn, Email, Password);

        var denied = await anonymous.PostAsync("/pricingHub/negotiate?negotiateVersion=1", content: null);
        var allowed = await signedIn.PostAsync("/pricingHub/negotiate?negotiateVersion=1", content: null);

        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
    }

    [RequiresDockerFact]
    public async Task ARealSignalRClient_ReceivesRecalculationCompleted_WhenTheJobNotifies()
    {
        using var client = NewClient();
        var login = await LoginAsync(client, Email, Password);
        var cookie = login.Headers.GetValues("Set-Cookie").First(c => c.StartsWith("pricepred.auth=", StringComparison.Ordinal)).Split(';')[0];

        var received = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var connection = new HubConnectionBuilder()
            .WithUrl(new Uri("https://localhost/pricingHub"), o =>
            {
                o.Transports = HttpTransportType.LongPolling;
                o.HttpMessageHandlerFactory = _ => _factory.Server.CreateHandler();
                o.Headers.Add("Cookie", cookie);
            })
            .Build();
        connection.On<int>("RecalculationCompleted", count => received.TrySetResult(count));
        await connection.StartAsync();

        await _factory.Services.GetRequiredService<IRecalculationNotifier>().NotifyCompletedAsync(7);

        Assert.Equal(7, await received.Task.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    // ---------------------------------------------------------------- JSON API still answers 401, never a redirect
    [RequiresDockerFact]
    public async Task ApiRoutes_Answer401NotARedirectToTheLoginPage()
    {
        using var client = NewClient();

        var response = await client.GetAsync($"/api/products/{_shoes.Id}/recommendation");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Null(response.Headers.Location);
        Assert.False(response.Headers.Contains("WWW-Authenticate") && response.Headers.WwwAuthenticate.Any(h => h.Scheme == "Basic"));
        Assert.NotNull(new AuthenticationHeaderValue("x").Scheme);
    }
}
