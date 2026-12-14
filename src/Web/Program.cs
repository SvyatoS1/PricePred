using Hangfire;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;
using PricePred.Application.Common.Interfaces;
using PricePred.Infrastructure;
using PricePred.Infrastructure.Erp;
using PricePred.Infrastructure.Identity;
using PricePred.Infrastructure.Jobs;
using PricePred.Infrastructure.Persistence;
using PricePred.Infrastructure.Seeding;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using PricePred.Web.Auth;
using PricePred.Web.Components;
using PricePred.Web.Dashboard;
using PricePred.Web.Hosting;
using PricePred.Web.Hubs;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddInfrastructure(builder.Configuration, builder.Environment.ContentRootPath);
builder.Services.AddBackgroundJobs(builder.Configuration);
builder.Services.AddSingleton<RecalculationEvents>();
builder.Services.AddSingleton<IRecalculationNotifier, SignalRRecalculationNotifier>();
builder.Services.AddScoped<IDashboardService, DashboardService>();
builder.Services.AddScoped<IAdminService, AdminService>();
builder.Services.AddCascadingAuthenticationState();
builder.Services.AddScoped<AuthenticationStateProvider, RevalidatingAuthenticationStateProvider>();

// The cookie, antiforgery tokens and the protected prerender state all depend on the Data Protection key ring. Without a
// persistent location a container restart regenerates it and every session and open page breaks.
if (builder.Configuration["DataProtection:KeysPath"] is { Length: > 0 } keysPath)
{
    builder.Services.AddDataProtection().SetApplicationName("PricePred")
        .PersistKeysToFileSystem(new DirectoryInfo(keysPath));
}

// Password guessing: both login routes allow only a few attempts per minute per client address (each attempt costs a PBKDF2
// verification, so unthrottled it would also be a CPU-exhaustion lever). Behind a reverse proxy, forward the real client IP.
var loginAttemptsPerMinute = builder.Configuration.GetValue("Auth:LoginAttemptsPerMinute", 10);
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
        HttpMethods.IsPost(ctx.Request.Method)
        && (ctx.Request.Path.Equals("/login", StringComparison.OrdinalIgnoreCase) || ctx.Request.Path.Equals("/api/auth/login", StringComparison.OrdinalIgnoreCase))
            ? RateLimitPartition.GetFixedWindowLimiter(
                ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = loginAttemptsPerMinute, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 })
            : RateLimitPartition.GetNoLimiter("not-a-login"));
});

// The UI is English, but product names can be Cyrillic (Ukrainian catalogs): let Cyrillic through unescaped (smaller HTML,
// readable view-source). <, >, & and quotes are still escaped.
builder.Services.AddWebEncoders(o => o.TextEncoderSettings = new System.Text.Encodings.Web.TextEncoderSettings(
    System.Text.Unicode.UnicodeRanges.BasicLatin, System.Text.Unicode.UnicodeRanges.Cyrillic));
builder.Services
    .AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(o =>
    {
        o.Cookie.Name = "pricepred.auth";
        o.Cookie.HttpOnly = true;
        // Strict: the browser never sends the cookie on cross-site requests, which is the CSRF defence for the JSON API.
        o.Cookie.SameSite = SameSiteMode.Strict;
        o.Cookie.SecurePolicy = builder.Environment.IsDevelopment() ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
        o.ExpireTimeSpan = TimeSpan.FromHours(8);
        o.SlidingExpiration = true;
        o.LoginPath = "/login";
        o.ReturnUrlParameter = "returnUrl";
        // Machine clients (JSON API, SignalR) get 401/403; only browser page navigations are redirected to the login page.
        static bool IsMachineRoute(PathString path) =>
            path.StartsWithSegments("/api") || path.StartsWithSegments("/pricingHub");
        o.Events.OnRedirectToLogin = ctx =>
        {
            if (IsMachineRoute(ctx.Request.Path)) ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            else ctx.Response.Redirect(ctx.RedirectUri);
            return Task.CompletedTask;
        };
        o.Events.OnRedirectToAccessDenied = async ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            if (IsMachineRoute(ctx.Request.Path)) return;
            ctx.Response.ContentType = "text/html; charset=utf-8";
            await ctx.Response.WriteAsync(AccessDeniedPage.Html);
        };
        // A cookie lives for hours; deactivating a user, changing their role or resetting their password must not have to wait
        // for it to expire. One primary-key lookup per request (static files never get here).
        o.Events.OnValidatePrincipal = async ctx =>
        {
            var authenticator = ctx.HttpContext.RequestServices.GetRequiredService<IUserAuthenticator>();
            if (ctx.Principal is null || !await AuthPrincipal.IsCurrentAsync(ctx.Principal, authenticator, ctx.HttpContext.RequestAborted))
            {
                ctx.RejectPrincipal();
                await ctx.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            }
        };
    });
builder.Services.AddAuthorization(o =>
{
    // Secure by default: every endpoint needs a signed-in user unless it explicitly allows anonymous access (login, logout,
    // health, the error page). A new endpoint someone forgets to annotate is therefore closed, not open.
    o.FallbackPolicy = new AuthorizationPolicyBuilder()
        .RequireAssertion(ctx => ctx.User.Identity?.IsAuthenticated == true || PublicFrameworkPaths.Allows(ctx.Resource as HttpContext))
        .Build();
    o.AddPolicy(AuthPrincipal.AdministratorsPolicy, p => p.RequireRole(nameof(PricePred.Domain.Enums.UserRole.Administrator)));
});

// Behind a TLS-terminating reverse proxy the app must learn the client's address (per-address login limit) and the original
// scheme (Secure cookie, HSTS) from X-Forwarded-*. Only proxies listed here are believed: trusting the headers from anyone
// would let a client pick its own address and walk around the login limit.
var forwarding = ReverseProxySettings.Read(builder.Configuration);
if (forwarding is not null)
{
    builder.Services.Configure<ForwardedHeadersOptions>(o =>
    {
        o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        o.KnownProxies.Clear();
        o.KnownNetworks.Clear();
        foreach (var proxy in forwarding.Proxies) o.KnownProxies.Add(proxy);
        foreach (var network in forwarding.Networks) o.KnownNetworks.Add(network);
    });
}
builder.Services.AddControllers().AddJsonOptions(o => o.JsonSerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter()));
builder.Services.AddSignalR();
builder.Services.AddRazorComponents().AddInteractiveServerComponents()
    // The prerendered page state (a 50-row queue) is sent back to the server when the circuit starts. SignalR's default 32 KB
    // limit makes the server drop that connection silently; 256 KB is comfortably above a page and still tightly bounded.
    .AddHubOptions(o => o.MaximumReceiveMessageSize = 256 * 1024);

var app = builder.Build();

// `--migrate`: apply EF migrations with the owner connection (ConnectionStrings:Migrations) and exit.
// Production runs this as a separate one-shot service so the web process never holds owner credentials.
if (args.Contains("--migrate"))
{
    await DependencyInjection.ApplyMigrationsAsync(builder.Configuration);
    Console.WriteLine("Migrations applied.");
    return;
}

if (builder.Configuration.GetValue<bool>("Database:ApplyMigrationsOnStartup"))
{
    // Development convenience only; see --migrate for deployments.
    await DependencyInjection.ApplyMigrationsAsync(builder.Configuration);
}

// `dotnet run --project src/Web -- --seed [processedDir]`: load the pipeline's CSVs, then exit.
var seedIndex = Array.IndexOf(args, "--seed");
if (seedIndex >= 0)
{
    var explicitDir = args.ElementAtOrDefault(seedIndex + 1);
    var dir = explicitDir is { } d && !d.StartsWith("--", StringComparison.Ordinal)
        ? d
        : Path.GetFullPath("../../ml/data/processed", builder.Environment.ContentRootPath);
    using var scope = app.Services.CreateScope();
    var today = DateOnly.FromDateTime(DateTime.UtcNow);
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var result = await OlistSeeder.SeedAsync(db, dir, today);

    // Local users: the password comes from PRICEPRED_SEED_PASSWORD, otherwise a random one is generated and printed once.
    var seedPassword = Environment.GetEnvironmentVariable("PRICEPRED_SEED_PASSWORD");
    var generated = string.IsNullOrEmpty(seedPassword);
    seedPassword = generated ? Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(10)) : seedPassword;
    var newUsers = await DevUserSeeder.EnsureAsync(db, seedPassword!);
    if (newUsers.Count > 0)
        Console.WriteLine($"Created users {string.Join(", ", newUsers)}" + (generated ? $" with generated password: {seedPassword}" : " with the password from PRICEPRED_SEED_PASSWORD"));
    Console.WriteLine(result.Skipped
        ? "Seed skipped: products already exist."
        : $"Seeded {result.Products} products, {result.SalesRecords} sales rows, {result.CompetitorPrices} competitor prices (dates shifted +{result.YearsShifted}y).");
    if (result.IsStale(today))
        Console.WriteLine($"WARNING: newest seeded record is {result.NewestRecord:yyyy-MM-dd}; signal windows are 90-180 days, so recommendations will fall back to defaults.");
    return;
}

// `dotnet run --project src/Web -- --reset-password <email>`: the way back in when nobody can sign in. Prints a new temporary
// password once, then exits.
var resetIndex = Array.IndexOf(args, "--reset-password");
if (resetIndex >= 0)
{
    using var scope = app.Services.CreateScope();
    var temporary = await PasswordRecovery.ResetAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), args.ElementAtOrDefault(resetIndex + 1));
    Console.WriteLine(temporary is null ? "No user with that email. Usage: --reset-password <email>" : $"Temporary password: {temporary}");
    Environment.ExitCode = temporary is null ? 1 : 0;
    return;
}

if (builder.Configuration.GetValue("Hangfire:Enabled", true))
{
    DependencyInjection.ScheduleRecurringJobs(app.Services.GetRequiredService<IRecurringJobManager>(), builder.Configuration);
}

if (forwarding is not null) app.UseForwardedHeaders();   // first: everything after it sees the real client and scheme

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();   // sent on HTTPS responses only (directly or via a trusted proxy)
}

app.UseStaticFiles();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();

app.MapControllers();
app.MapHub<PricingHub>(PricingHub.Route);

// Browser logout (a plain form POST from the layout). The antiforgery token is validated by hand because this endpoint
// binds no form fields, so the framework would not do it.
app.MapPost("/auth/logout", async (HttpContext ctx, IAntiforgery antiforgery) =>
{
    try { await antiforgery.ValidateRequestAsync(ctx); }
    catch (AntiforgeryValidationException) { return Results.BadRequest(); }

    await ctx.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    return Results.Redirect("/login");
}).AllowAnonymous();
app.MapGet("/health", async (AppDbContext db, CancellationToken ct) =>
    await db.Database.CanConnectAsync(ct)
        ? Results.Ok(new { status = "healthy" })
        : Results.Json(new { status = "database unreachable" }, statusCode: StatusCodes.Status503ServiceUnavailable))
    .AllowAnonymous();   // probes (docker compose, load balancers) carry no cookie

if (builder.Configuration.GetValue("Hangfire:Enabled", true))
{
    // Background jobs (recalculation, Dynamics import and delivery, with "trigger now" and their history): administrators only.
    // Hangfire's own filter (local requests only) is replaced by the app's role policy.
    app.MapHangfireDashboard("/hangfire", new DashboardOptions
    {
        Authorization = Array.Empty<Hangfire.Dashboard.IDashboardAuthorizationFilter>(),
        AppPath = "/",
        DashboardTitle = "PricePred — background jobs",
    }).RequireAuthorization(AuthPrincipal.AdministratorsPolicy);
}

if (app.Environment.IsDevelopment())
{
    // Development-only shortcuts, deliberately without sign-in so they can be driven by curl. Production equivalents are the
    // administrators' /hangfire dashboard and /api/admin/jobs/*. They never exist outside Development.
    var dev = app.MapGroup("/dev").AllowAnonymous();
    if (builder.Configuration.GetValue("Hangfire:Enabled", true))
    {
        dev.MapPost("/recalculate", (IBackgroundJobClient jobs) =>
            Results.Accepted(value: new { jobId = jobs.Enqueue<PriceRecalculationJob>(j => j.RunAsync(CancellationToken.None)) }));
        dev.MapPost("/dynamics/import", (IBackgroundJobClient jobs) =>
            Results.Accepted(value: new { jobId = jobs.Enqueue<DynamicsPriceImportJob>(j => j.RunAsync(CancellationToken.None)) }));
    }

    // Demo controls for the imitation of the ERP (they do nothing against a real system):
    // make it unreachable, or change a price "in headquarters" so the next import picks it up.
    dev.MapPost("/dynamics/outage", (bool enabled, IServiceProvider services) =>
    {
        if (services.GetService<MockErpClient>() is not { } mock) return Results.NotFound(new { reason = "Erp:Mode is not Mock." });
        mock.SimulateOutage = enabled;
        return Results.Ok(new { simulatedOutage = enabled });
    });
    dev.MapPost("/dynamics/price", (string externalId, decimal price, IServiceProvider services) =>
    {
        if (services.GetService<MockErpClient>() is not { } mock) return Results.NotFound(new { reason = "Erp:Mode is not Mock." });
        if (string.IsNullOrWhiteSpace(externalId) || price <= 0m) return Results.BadRequest(new { reason = "externalId and a positive price are required." });
        mock.SetPrice(externalId, price);
        return Results.Ok(new { externalId, price });
    });
}

app.MapRazorComponents<App>().AddInteractiveServerRenderMode();

app.Run();

public partial class Program;
