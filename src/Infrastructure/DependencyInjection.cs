using Hangfire;
using Hangfire.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PricePred.Application.Administration;
using PricePred.Application.Competitors;
using PricePred.Application.Common.Interfaces;
using PricePred.Application.Dynamics;
using PricePred.Application.Pricing;
using PricePred.Application.Recommendations;
using PricePred.Infrastructure.Competitors;
using PricePred.Infrastructure.Dynamics;
using PricePred.Infrastructure.Erp;
using PricePred.Infrastructure.Erp.Odoo;
using PricePred.Infrastructure.Identity;
using PricePred.Infrastructure.Jobs;
using PricePred.Infrastructure.Ml;
using PricePred.Infrastructure.Persistence;
using PricePred.Infrastructure.Persistence.Repositories;

namespace PricePred.Infrastructure;

/// <summary>Bound from the "Pricing" configuration section.</summary>
public sealed class PricingOptions
{
    /// <summary>Grid step of the price search, in the product's currency.</summary>
    public decimal PriceStep { get; set; } = PriceOptimizer.DefaultPriceStep;

    /// <summary>Largest expected drop in units a recommended raise may cause, as a fraction; 1 switches the limit off.</summary>
    public decimal MaxVolumeLoss { get; set; } = PriceOptimizer.DefaultMaxVolumeLoss;

    public int MaxDegreeOfParallelism { get; set; } = Environment.ProcessorCount;
    public int BatchSize { get; set; } = 500;
}

public static class DependencyInjection
{
    public const string DefaultConnectionName = "Default";
    public const string MigrationsConnectionName = "Migrations";

    /// <param name="contentRootPath">Base for relative paths in configuration (e.g. Ml:ModelDirectory).</param>
    public static IServiceCollection AddInfrastructure(
        this IServiceCollection services, IConfiguration configuration, string contentRootPath)
    {
        var connectionString = configuration.GetConnectionString(DefaultConnectionName)
            ?? throw new InvalidOperationException($"ConnectionStrings:{DefaultConnectionName} is not configured.");

        services.AddDbContext<AppDbContext>(o => o.UseNpgsql(connectionString));
        services.AddScoped<IProductRepository, ProductRepository>();
        services.AddScoped<IPriceRecommendationRepository, PriceRecommendationRepository>();
        services.AddScoped<IAuditLogRepository, AuditLogRepository>();
        services.AddScoped<IProductSignalsProvider, ProductSignalsProvider>();
        services.AddScoped<IRecommendationQueries, RecommendationQueries>();

        var pricing = configuration.GetSection("Pricing").Get<PricingOptions>() ?? new PricingOptions();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(pricing);
        services.AddSingleton(new RecalculationOptions
        {
            MaxDegreeOfParallelism = pricing.MaxDegreeOfParallelism,
            BatchSize = pricing.BatchSize,
        });
        services.AddSingleton(new PriceOptimizer(pricing.PriceStep, pricing.MaxVolumeLoss));
        services.AddSingleton<IPriceGuardrailService, PriceGuardrailService>();

        // ML artifacts are resolved lazily (first use), so the web app can start before a model exists;
        // the nightly job then fails loudly instead of the whole host refusing to boot.
        var modelDirectory = Path.GetFullPath(configuration["Ml:ModelDirectory"] ?? "ml/models", contentRootPath);
        services.AddSingleton(_ => ModelArtifactsLoader.Load(modelDirectory));
        services.AddSingleton<IDemandForecastService>(_ =>
            new OnnxDemandForecastService(Path.Combine(modelDirectory, "demand_forecast_model.onnx")));
        services.AddSingleton<IShapProvider>(_ => JsonShapProvider.Load(modelDirectory));
        services.AddSingleton(sp =>
        {
            var meta = sp.GetRequiredService<ModelMetadata>();
            return new FeatureVectorBuilder(meta.SeasonalityByMonth, meta.CategoryEncoding);
        });
        services.AddSingleton<IRecommendationGenerator>(sp => new RecommendationGenerator(
            sp.GetRequiredService<PriceOptimizer>(),
            sp.GetRequiredService<FeatureVectorBuilder>(),
            sp.GetRequiredService<IDemandForecastService>(),
            sp.GetRequiredService<IPriceGuardrailService>(),
            sp.GetRequiredService<IShapProvider>(),
            sp.GetRequiredService<ModelMetadata>().Elasticities,
            sp.GetRequiredService<ModelMetadata>().ModelVersion));

        var lockout = configuration.GetSection("Auth").Get<LoginLockoutOptions>() ?? new LoginLockoutOptions();
        lockout.Validate();
        services.AddSingleton(lockout);
        services.AddScoped<IUserAuthenticator, UserAuthenticator>();
        services.AddScoped<IUserDirectory, UserDirectory>();
        services.AddScoped<ManageUsersUseCase>();
        services.AddScoped<ChangeOwnPasswordUseCase>();
        services.AddScoped<IProductAdminQueries, ProductAdminQueries>();
        services.AddScoped<UpdateProductRulesUseCase>();
        services.AddScoped<ConfirmRecommendationUseCase>();
        services.AddScoped<OverrideRecommendationUseCase>();
        services.AddScoped<RecalculateAllPricesUseCase>();
        services.AddScoped<PriceRecalculationJob>();

        AddErp(services, configuration);
        AddCompetitorPrices(services, configuration);
        return services;
    }

    /// <summary>Competitor price collection: the source selected by CompetitorPrices:Mode, the use case and its job.</summary>
    private static void AddCompetitorPrices(IServiceCollection services, IConfiguration configuration)
    {
        var options = configuration.GetSection("CompetitorPrices").Get<CompetitorPriceOptions>() ?? new CompetitorPriceOptions();
        options.Validate();
        services.AddSingleton(options);
        services.AddScoped<ICompetitorPriceRepository, CompetitorPriceRepository>();
        services.AddScoped<CollectCompetitorPricesUseCase>();
        services.AddScoped<CompetitorPriceScraperJob>();

        if (options.IsWeb)
        {
            services.AddHttpClient(WebCompetitorPriceSource.HttpClientName, c =>
                {
                    c.Timeout = options.Timeout;
                    c.DefaultRequestHeaders.UserAgent.ParseAdd(options.UserAgent);
                    c.DefaultRequestHeaders.AcceptLanguage.ParseAdd("uk");
                })
                .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
                {
                    AutomaticDecompression = System.Net.DecompressionMethods.All,
                    MaxAutomaticRedirections = 3,
                    UseCookies = false,
                });
            services.AddSingleton<ICompetitorPriceSource, WebCompetitorPriceSource>();
        }
        else
        {
            // Off still needs a source for the use case to resolve; the job itself is not scheduled.
            services.AddSingleton<ICompetitorPriceSource, SimulatedCompetitorPriceSource>(
                sp => new SimulatedCompetitorPriceSource(sp.GetRequiredService<TimeProvider>()));
        }
    }

    /// <summary>ERP price sync: the outbox, import, delivery jobs, and the client selected by Erp:Mode.</summary>
    private static void AddErp(IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection("Erp");
        var options = section.Get<ErpOptions>() ?? new ErpOptions();
        var sync = section.Get<ErpSyncOptions>() ?? new ErpSyncOptions();
        sync.Validate();
        services.AddSingleton(options);
        services.AddSingleton(sync);

        services.AddScoped<IPricePushRepository, PricePushRepository>();
        services.AddScoped<IDynamicsSyncRunRepository, DynamicsSyncRunRepository>();
        services.AddScoped<PushPendingPricesUseCase>();
        services.AddScoped<ImportDynamicsPricesUseCase>();
        services.AddScoped<DynamicsSyncStatusQuery>();
        services.AddScoped<RetryFailedPushesUseCase>();
        services.AddScoped<DynamicsPushJob>();
        services.AddScoped<DynamicsPriceImportJob>();
        services.TryAddScoped<IPricePushTrigger, ScheduledOnlyPricePushTrigger>();   // AddBackgroundJobs swaps in the Hangfire trigger

        if (options.IsMock)
        {
            // The mock ERP starts from the catalog's own prices: the catalog came from the ERP, so the two agree until a price changes.
            services.AddSingleton(sp => new MockErpClient(async (ids, ct) =>
            {
                await using var scope = sp.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var wanted = ids.ToList();
                return await db.Products.AsNoTracking()
                    .Where(p => p.ExternalId != null && wanted.Contains(p.ExternalId))
                    .ToDictionaryAsync(p => p.ExternalId!, p => p.CurrentPrice, StringComparer.Ordinal, ct);
            }));
            services.AddSingleton<IErpClient>(sp => sp.GetRequiredService<MockErpClient>());
        }
        else if (options.IsOdoo)
        {
            options.Odoo.Validate();
            services.AddSingleton(options.Odoo);
            services.AddHttpClient(OdooOptions.HttpClientName, c => c.Timeout = options.Odoo.Timeout);
            services.AddSingleton<IErpClient, OdooClient>();
        }
        else if (options.IsDynamicsRetail)
        {
            options.DynamicsRetail.Validate();
            services.AddSingleton(options.DynamicsRetail);
            services.AddHttpClient(DynamicsRetailOptions.HttpClientName, c => c.Timeout = options.DynamicsRetail.Timeout);
            services.AddSingleton<DynamicsTokenProvider>();
            services.AddSingleton<IErpClient, DynamicsRetailClient>();
        }
        else
        {
            throw new NotSupportedException(
                $"Erp:Mode '{options.Mode}' is unknown; use '{ErpOptions.MockMode}', '{ErpOptions.OdooMode}' or '{ErpOptions.DynamicsRetailMode}'.");
        }
    }

    /// <summary>Hangfire with PostgreSQL storage plus an in-process server. Skipped when Hangfire:Enabled is false (e.g. tests).</summary>
    public static IServiceCollection AddBackgroundJobs(this IServiceCollection services, IConfiguration configuration)
    {
        if (!configuration.GetValue("Hangfire:Enabled", true)) return services;

        var connectionString = configuration.GetConnectionString(DefaultConnectionName)!;
        services.AddHangfire(c => c
            .SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
            .UseSimpleAssemblyNameTypeSerializer()
            .UseRecommendedSerializerSettings()
            .UsePostgreSqlStorage(o => o.UseNpgsqlConnection(connectionString)));
        // Two workers: the long nightly recalculation (which parallelizes internally) must not hold back price delivery to
        // the ERP. Each job type still runs one at a time ([DisableConcurrentExecution]).
        services.AddHangfireServer(o => o.WorkerCount = 2);
        services.Replace(ServiceDescriptor.Scoped<IPricePushTrigger, HangfirePricePushTrigger>());
        return services;
    }

    /// <summary>Registers the recurring jobs. Call once at startup, after the host is built.</summary>
    public static void ScheduleRecurringJobs(IRecurringJobManager jobs, IConfiguration configuration)
    {
        var hour = configuration.GetValue("Pricing:RecalculationHourUtc", 3);
        jobs.AddOrUpdate<PriceRecalculationJob>(
            PriceRecalculationJob.RecurringJobId, j => j.RunAsync(CancellationToken.None), Cron.Daily(hour));

        var erp = configuration.GetSection("Erp").Get<ErpOptions>() ?? new ErpOptions();
        jobs.AddOrUpdate<DynamicsPushJob>(
            DynamicsPushJob.RecurringJobId, j => j.RunAsync(CancellationToken.None), Cron.Minutely());
        jobs.AddOrUpdate<DynamicsPriceImportJob>(
            DynamicsPriceImportJob.RecurringJobId, j => j.RunAsync(CancellationToken.None), erp.ImportCron);

        var competitors = configuration.GetSection("CompetitorPrices").Get<CompetitorPriceOptions>() ?? new CompetitorPriceOptions();
        if (competitors.IsOff)
            jobs.RemoveIfExists(CompetitorPriceScraperJob.RecurringJobId);
        else
            jobs.AddOrUpdate<CompetitorPriceScraperJob>(
                CompetitorPriceScraperJob.RecurringJobId, j => j.RunAsync(CancellationToken.None), competitors.Cron);
    }

    /// <summary>
    /// Applies EF migrations using the owner-role connection (ConnectionStrings:Migrations).
    /// The runtime connection deliberately lacks DDL rights and UPDATE/DELETE on AuditLog.
    /// </summary>
    public static async Task ApplyMigrationsAsync(IConfiguration configuration, CancellationToken ct = default)
    {
        var connectionString = configuration.GetConnectionString(MigrationsConnectionName)
            ?? throw new InvalidOperationException($"ConnectionStrings:{MigrationsConnectionName} is not configured.");

        var options = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connectionString).Options;
        await using var db = new AppDbContext(options);
        await db.Database.MigrateAsync(ct);
    }
}
