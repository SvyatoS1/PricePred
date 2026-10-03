using Hangfire;
using Hangfire.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PricePred.Application.Common.Interfaces;
using PricePred.Application.Pricing;
using PricePred.Application.Recommendations;
using PricePred.Infrastructure.Dynamics;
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
        services.AddSingleton(new PriceOptimizer(pricing.PriceStep));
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
            sp.GetRequiredService<ModelMetadata>().ModelVersion));

        services.AddScoped<IUserAuthenticator, UserAuthenticator>();
        services.AddScoped<ConfirmRecommendationUseCase>();
        services.AddScoped<OverrideRecommendationUseCase>();
        services.AddScoped<RecalculateAllPricesUseCase>();
        services.AddScoped<PriceRecalculationJob>();

        var dynamicsMode = configuration["Dynamics:Mode"] ?? "Mock";
        if (!string.Equals(dynamicsMode, "Mock", StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException($"Dynamics:Mode '{dynamicsMode}' is not available yet; only 'Mock' (see CLAUDE.md section 9).");
        services.AddSingleton<IDynamicsClient, MockDynamicsClient>();

        return services;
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
        services.AddHangfireServer(o => o.WorkerCount = 1); // one recalculation at a time; it parallelizes internally
        return services;
    }

    /// <summary>Registers the recurring jobs. Call once at startup, after the host is built.</summary>
    public static void ScheduleRecurringJobs(IRecurringJobManager jobs, IConfiguration configuration)
    {
        var hour = configuration.GetValue("Pricing:RecalculationHourUtc", 3);
        jobs.AddOrUpdate<PriceRecalculationJob>(
            PriceRecalculationJob.RecurringJobId, j => j.RunAsync(CancellationToken.None), Cron.Daily(hour));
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
