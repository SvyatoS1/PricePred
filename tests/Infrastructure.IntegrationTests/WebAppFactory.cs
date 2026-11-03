using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace PricePred.Infrastructure.IntegrationTests;

/// <summary>
/// The real web app (controllers, auth pipeline, DI) wired to the test TimescaleDB container.
/// With <paramref name="useTestAuth"/> requests authenticate through headers (X-Test-User / X-Test-Role);
/// without it the real cookie scheme is used, so login can be tested end to end.
/// </summary>
public sealed class WebAppFactory(
    string appConnectionString, bool useTestAuth = true, IReadOnlyDictionary<string, string>? settings = null,
    Action<IServiceCollection>? services = null) : WebApplicationFactory<Program>
{
    public const string UserHeader = "X-Test-User";
    public const string RoleHeader = "X-Test-Role";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Production");
        builder.UseSetting("ConnectionStrings:Default", appConnectionString);
        builder.UseSetting("Hangfire:Enabled", "false");
        builder.UseSetting("Database:ApplyMigrationsOnStartup", "false");
        builder.UseSetting("Ml:ModelDirectory", ModelFixture.ModelDirectory);
        foreach (var (key, value) in settings ?? new Dictionary<string, string>()) builder.UseSetting(key, value);

        builder.ConfigureLogging(l => l.ClearProviders());
        if (services is not null) builder.ConfigureTestServices(services);
        if (!useTestAuth) return;

        builder.ConfigureTestServices(services =>
            services.AddAuthentication(o =>
            {
                o.DefaultScheme = TestAuthHandler.SchemeName;
                o.DefaultAuthenticateScheme = TestAuthHandler.SchemeName;
                o.DefaultChallengeScheme = TestAuthHandler.SchemeName;
            }).AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, _ => { }));
    }

    public HttpClient CreateClientFor(Guid userId, string role = "PricingManager")
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Add(UserHeader, userId.ToString());
        client.DefaultRequestHeaders.Add(RoleHeader, role);
        return client;
    }
}

internal sealed class TestAuthHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "Test";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue(WebAppFactory.UserHeader, out var user))
            return Task.FromResult(AuthenticateResult.NoResult());

        var claims = new[]
        {
            new Claim(ClaimTypes.NameIdentifier, user.ToString()),
            new Claim(ClaimTypes.Role, Request.Headers[WebAppFactory.RoleHeader].ToString()),
        };
        var ticket = new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, SchemeName)), SchemeName);
        return Task.FromResult(AuthenticateResult.Success(ticket));
    }
}

