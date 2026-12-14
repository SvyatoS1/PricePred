using Microsoft.EntityFrameworkCore;
using Npgsql;
using PricePred.Infrastructure.Persistence;
using Testcontainers.PostgreSql;

namespace PricePred.Infrastructure.IntegrationTests;

/// <summary>
/// One real TimescaleDB container per test run. Mirrors production: migrations run as the owner, the application
/// connects as the least-privilege role "pricepred_app" (created like docker/initdb/01-create-app-role.sh does).
/// </summary>
public sealed class DatabaseFixture : IAsyncLifetime
{
    private const string AppRole = "pricepred_app";
    private const string AppPassword = "app-test-password";

    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("timescale/timescaledb:2.30.2-pg16")
        .WithDatabase("pricepred")
        .WithUsername("postgres")
        .WithPassword("postgres")
        .Build();

    public string OwnerConnectionString => _container.GetConnectionString();

    public string AppConnectionString =>
        new NpgsqlConnectionStringBuilder(OwnerConnectionString) { Username = AppRole, Password = AppPassword }.ConnectionString;

    public async Task InitializeAsync()
    {
        await _container.StartAsync();

        await using (var conn = new NpgsqlConnection(OwnerConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                CREATE ROLE {AppRole} LOGIN PASSWORD '{AppPassword}';
                GRANT CONNECT ON DATABASE pricepred TO {AppRole};
                GRANT USAGE ON SCHEMA public TO {AppRole};
                ALTER DEFAULT PRIVILEGES IN SCHEMA public GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO {AppRole};
                ALTER DEFAULT PRIVILEGES IN SCHEMA public GRANT USAGE, SELECT ON SEQUENCES TO {AppRole};
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        await using var owner = OwnerContext();
        await owner.Database.MigrateAsync();
    }

    public Task DisposeAsync() => _container.DisposeAsync().AsTask();

    /// <summary>A brand-new, fully migrated database in the same container, for tests that need an empty catalog.</summary>
    public async Task<AppDbContext> CreateIsolatedOwnerContextAsync()
    {
        var name = "t_" + Guid.NewGuid().ToString("N");
        await using (var conn = new NpgsqlConnection(OwnerConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"CREATE DATABASE {name}";
            await cmd.ExecuteNonQueryAsync();
        }

        var ctx = Create(new NpgsqlConnectionStringBuilder(OwnerConnectionString) { Database = name }.ConnectionString);
        await ctx.Database.MigrateAsync();
        return ctx;
    }

    public AppDbContext AppContext() => Create(AppConnectionString);

    public AppDbContext OwnerContext() => Create(OwnerConnectionString);

    private static AppDbContext Create(string connectionString) =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connectionString).Options);
}

[CollectionDefinition(Name)]
public sealed class DatabaseCollection : ICollectionFixture<DatabaseFixture>
{
    public const string Name = "database";
}

/// <summary>Skipped (with a reason) when no Docker engine is reachable.</summary>
internal sealed class RequiresDockerFactAttribute : FactAttribute
{
    public RequiresDockerFactAttribute()
    {
        var available = OperatingSystem.IsWindows()
            ? File.Exists(@"\\.\pipe\docker_engine") || File.Exists(@"\\.\pipe\dockerDesktopLinuxEngine")
            : File.Exists("/var/run/docker.sock");
        if (!available) Skip = "Docker is not running; start Docker Desktop to run the database integration tests.";
    }
}
