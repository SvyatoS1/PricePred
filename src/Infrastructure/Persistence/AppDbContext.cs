using Microsoft.EntityFrameworkCore;
using PricePred.Domain.Entities;

namespace PricePred.Infrastructure.Persistence;

public class AppDbContext : DbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

    public DbSet<Product> Products => Set<Product>();
    public DbSet<SalesRecord> SalesRecords => Set<SalesRecord>();
    public DbSet<CompetitorPrice> CompetitorPrices => Set<CompetitorPrice>();
    public DbSet<PriceRecommendation> PriceRecommendations => Set<PriceRecommendation>();
    public DbSet<AuditLogEntry> AuditLog => Set<AuditLogEntry>();
    public DbSet<User> Users => Set<User>();
    public DbSet<PricePush> PricePushes => Set<PricePush>();
    public DbSet<ProductRuleChange> ProductRuleChanges => Set<ProductRuleChange>();
    public DbSet<DynamicsSyncRun> DynamicsSyncRuns => Set<DynamicsSyncRun>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(AppDbContext).Assembly);
    }
}
