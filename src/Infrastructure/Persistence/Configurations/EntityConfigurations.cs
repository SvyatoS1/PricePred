using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using PricePred.Domain.Entities;

namespace PricePred.Infrastructure.Persistence.Configurations;

internal sealed class ProductConfiguration : IEntityTypeConfiguration<Product>
{
    public void Configure(EntityTypeBuilder<Product> b)
    {
        b.ToTable("Products", t =>
        {
            t.HasCheckConstraint("CK_Products_Cost", "\"Cost\" >= 0");
            t.HasCheckConstraint("CK_Products_CurrentPrice", "\"CurrentPrice\" > 0");
            t.HasCheckConstraint("CK_Products_PriceRange", "\"MinPrice\" > 0 AND \"MinPrice\" <= \"MaxPrice\"");
            t.HasCheckConstraint("CK_Products_MinMargin", "\"MinMarginThreshold\" >= 0 AND \"MinMarginThreshold\" < 1");
            t.HasCheckConstraint("CK_Products_MaxChange", "\"MaxPriceChangePercent\" > 0 AND \"MaxPriceChangePercent\" <= 1");
            t.HasCheckConstraint("CK_Products_EmergencyCeiling",
                $"\"EmergencyCeilingMultiplier\" >= 1 AND \"EmergencyCeilingMultiplier\" <= {Product.MaxEmergencyCeilingMultiplier}");
        });
        b.HasKey(p => p.Id);
        b.Property(p => p.ExternalId).HasMaxLength(100);
        b.Property(p => p.IsActive).HasDefaultValue(true);
        b.Property(p => p.RulesVersion).HasDefaultValue(1);
        b.Property(p => p.Name).HasMaxLength(300).IsRequired();
        b.Property(p => p.Category).HasMaxLength(100).IsRequired();
        b.Property(p => p.Cost).HasPrecision(18, 4);
        b.Property(p => p.MinPrice).HasPrecision(18, 4);
        b.Property(p => p.MaxPrice).HasPrecision(18, 4);
        b.Property(p => p.CurrentPrice).HasPrecision(18, 4);
        b.Property(p => p.MinMarginThreshold).HasPrecision(5, 4);
        b.Property(p => p.MaxPriceChangePercent).HasPrecision(5, 4);
        b.Property(p => p.IsEmergencyDeficit).HasDefaultValue(false);
        b.Property(p => p.EmergencyCeilingMultiplier).HasPrecision(5, 4).HasDefaultValue(Product.DefaultEmergencyCeilingMultiplier);
        b.HasIndex(p => p.ExternalId).IsUnique().HasFilter("\"ExternalId\" IS NOT NULL");
        b.HasIndex(p => p.Category);
    }
}

/// <summary>Hypertable on SaleDate. TimescaleDB requires the partition column in every unique index, hence the composite key.</summary>
internal sealed class SalesRecordConfiguration : IEntityTypeConfiguration<SalesRecord>
{
    public void Configure(EntityTypeBuilder<SalesRecord> b)
    {
        b.ToTable("SalesRecords", t =>
        {
            t.HasCheckConstraint("CK_SalesRecords_Quantity", "\"Quantity\" >= 0");
            t.HasCheckConstraint("CK_SalesRecords_Price", "\"Price\" > 0");
        });
        b.HasKey(s => new { s.Id, s.SaleDate });
        b.Property(s => s.Id).UseIdentityByDefaultColumn();
        b.Property(s => s.Price).HasPrecision(18, 4);
        b.HasOne<Product>().WithMany().HasForeignKey(s => s.ProductId).OnDelete(DeleteBehavior.Cascade);
        b.HasIndex(s => new { s.ProductId, s.SaleDate }).IsDescending(false, true);
    }
}

/// <summary>Hypertable on ObservedAt.</summary>
internal sealed class CompetitorPriceConfiguration : IEntityTypeConfiguration<CompetitorPrice>
{
    public void Configure(EntityTypeBuilder<CompetitorPrice> b)
    {
        b.ToTable("CompetitorPrices", t => t.HasCheckConstraint("CK_CompetitorPrices_Price", "\"Price\" > 0"));
        b.HasKey(c => new { c.Id, c.ObservedAt });
        b.Property(c => c.Id).UseIdentityByDefaultColumn();
        b.Property(c => c.CompetitorName).HasMaxLength(200).IsRequired();
        b.Property(c => c.Price).HasPrecision(18, 4);
        b.HasOne<Product>().WithMany().HasForeignKey(c => c.ProductId).OnDelete(DeleteBehavior.Cascade);
        b.HasIndex(c => new { c.ProductId, c.ObservedAt }).IsDescending(false, true);
        // Idempotency key (legal on a hypertable because it contains the partition column): re-importing the same
        // observation cannot duplicate it, and DISTINCT ON (ProductId, CompetitorName) ... ORDER BY ObservedAt DESC
        // in ProductSignalsProvider can walk this index in order.
        b.HasIndex(c => new { c.ProductId, c.CompetitorName, c.ObservedAt })
            .IsUnique().IsDescending(false, false, true).HasDatabaseName("UX_CompetitorPrices_Observation");
    }
}

internal sealed class PriceRecommendationConfiguration : IEntityTypeConfiguration<PriceRecommendation>
{
    public void Configure(EntityTypeBuilder<PriceRecommendation> b)
    {
        b.ToTable("PriceRecommendations", t =>
        {
            t.HasCheckConstraint("CK_PriceRecommendations_Price", "\"RecommendedPrice\" > 0");
            t.HasCheckConstraint("CK_PriceRecommendations_Status",
                "\"Status\" IN ('PendingReview', 'Confirmed', 'ManuallyAdjusted', 'SystemAdjusted', 'Superseded')");
        });
        b.HasKey(r => r.Id);
        b.Ignore(r => r.IsAwaitingReview);      // computed from Status
        b.Ignore(r => r.IsConstraintBinding);   // computed from ConstraintBound
        b.Property(r => r.ConstraintBound).HasConversion<string>().HasMaxLength(10);
        b.Property(r => r.RecommendedPrice).HasPrecision(18, 4);
        b.Property(r => r.BasePrice).HasPrecision(18, 4);
        b.Property(r => r.ElasticityCoefficient).HasPrecision(18, 6);
        b.Property(r => r.DecidedPrice).HasPrecision(18, 4);
        b.Property(r => r.ShapValuesJson).HasColumnType("jsonb");
        b.Property(r => r.ModelVersion).HasMaxLength(50);
        b.Property(r => r.GuardrailReason).HasMaxLength(300);
        b.Property(r => r.Status).HasConversion<string>().HasMaxLength(20);
        b.HasOne<Product>().WithMany().HasForeignKey(r => r.ProductId).OnDelete(DeleteBehavior.Cascade);
        // Who decided must never silently disappear: users are deactivated, not deleted.
        b.HasOne<User>().WithMany().HasForeignKey(r => r.DecidedByUserId).OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(r => new { r.ProductId, r.Status });
        b.HasIndex(r => new { r.Status, r.CreatedAt });
        // "Latest recommendation of any status" per product (last-known-good fallback).
        b.HasIndex(r => new { r.ProductId, r.CreatedAt }).IsDescending(false, true);
        // At most ONE recommendation awaiting review per product, enforced by the database so concurrent runs cannot
        // duplicate it. Superseded and decided rows are history and are not constrained.
        b.HasIndex(r => r.ProductId).IsUnique()
            .HasFilter("\"Status\" IN ('PendingReview', 'SystemAdjusted')")
            .HasDatabaseName("UX_PriceRecommendations_AwaitingReview");
    }
}

internal sealed class AuditLogEntryConfiguration : IEntityTypeConfiguration<AuditLogEntry>
{
    public void Configure(EntityTypeBuilder<AuditLogEntry> b)
    {
        b.ToTable("AuditLog", t =>
        {
            t.HasCheckConstraint("CK_AuditLog_Prices", "\"OldPrice\" > 0 AND \"NewPrice\" > 0");
            t.HasCheckConstraint("CK_AuditLog_Source", "\"Source\" IN ('Model', 'GuardrailSystem', 'Manager', 'Dynamics')");
        });
        b.HasKey(a => a.Id);
        b.Property(a => a.Id).UseIdentityByDefaultColumn();
        b.Property(a => a.OldPrice).HasPrecision(18, 4);
        b.Property(a => a.NewPrice).HasPrecision(18, 4);
        b.Property(a => a.Source).HasConversion<string>().HasMaxLength(20);
        b.Property(a => a.ModelVersion).HasMaxLength(50);
        // Audit rows must outlive products and users: never cascade.
        b.HasOne<Product>().WithMany().HasForeignKey(a => a.ProductId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<User>().WithMany().HasForeignKey(a => a.UserId).OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(a => new { a.ProductId, a.Timestamp }).IsDescending(false, true);
    }
}

/// <summary>Outbox of decided (or guardrail-corrected) prices for the ERP. Never deleted: it is also the delivery history.</summary>
internal sealed class PricePushConfiguration : IEntityTypeConfiguration<PricePush>
{
    public void Configure(EntityTypeBuilder<PricePush> b)
    {
        b.ToTable("PricePushes", t =>
        {
            t.HasCheckConstraint("CK_PricePushes_Price", "\"Price\" > 0");
            t.HasCheckConstraint("CK_PricePushes_Attempts", "\"Attempts\" >= 0");
            t.HasCheckConstraint("CK_PricePushes_Status", "\"Status\" IN ('Pending', 'Succeeded', 'Failed', 'Superseded')");
        });
        b.HasKey(p => p.Id);
        b.Ignore(p => p.IsUnsettled);   // computed from Status
        b.Property(p => p.ExternalProductId).HasMaxLength(100).IsRequired();
        b.Property(p => p.Price).HasPrecision(18, 4);
        b.Property(p => p.Status).HasConversion<string>().HasMaxLength(20);
        b.Property(p => p.LastError).HasMaxLength(1000);
        b.HasOne<Product>().WithMany().HasForeignKey(p => p.ProductId).OnDelete(DeleteBehavior.Cascade);
        b.HasOne<PriceRecommendation>().WithMany().HasForeignKey(p => p.RecommendationId).OnDelete(DeleteBehavior.SetNull);
        // The delivery queue: Pending rows by due time.
        b.HasIndex(p => new { p.Status, p.NextAttemptAt });
        b.HasIndex(p => new { p.ProductId, p.CreatedAt }).IsDescending(false, true);
        // At most ONE undelivered price per product, enforced by the database: a newer decision supersedes the older push in
        // the same transaction, so a stale price can never be sent after a newer one.
        b.HasIndex(p => p.ProductId).IsUnique()
            .HasFilter("\"Status\" IN ('Pending', 'Failed')")
            .HasDatabaseName("UX_PricePushes_Unsettled");
    }
}

internal sealed class DynamicsSyncRunConfiguration : IEntityTypeConfiguration<DynamicsSyncRun>
{
    public void Configure(EntityTypeBuilder<DynamicsSyncRun> b)
    {
        b.ToTable("DynamicsSyncRuns", t => t.HasCheckConstraint("CK_DynamicsSyncRuns_Counts",
            "\"Requested\" >= 0 AND \"Received\" >= 0 AND \"Updated\" >= 0 AND \"Skipped\" >= 0 AND \"Missing\" >= 0 AND \"Adjusted\" >= 0"));
        b.HasKey(r => r.Id);
        b.Property(r => r.Id).UseIdentityByDefaultColumn();
        b.Property(r => r.Error).HasMaxLength(2000);
        b.Property(r => r.AdjustmentDetails).HasMaxLength(2000);
        b.HasIndex(r => r.FinishedAt).IsDescending();
    }
}

/// <summary>Who changed a product's pricing rules. Append-only: the runtime role may only read and add (see the migration).</summary>
internal sealed class ProductRuleChangeConfiguration : IEntityTypeConfiguration<ProductRuleChange>
{
    public void Configure(EntityTypeBuilder<ProductRuleChange> b)
    {
        b.ToTable("ProductRuleChanges");
        b.HasKey(c => c.Id);
        b.Property(c => c.Id).UseIdentityByDefaultColumn();
        b.Ignore(c => c.Before);   // computed from the columns
        b.Ignore(c => c.After);
        foreach (var money in new[] { nameof(ProductRuleChange.OldCost), nameof(ProductRuleChange.NewCost), nameof(ProductRuleChange.OldMinPrice),
                     nameof(ProductRuleChange.NewMinPrice), nameof(ProductRuleChange.OldMaxPrice), nameof(ProductRuleChange.NewMaxPrice) })
            b.Property<decimal>(money).HasPrecision(18, 4);
        foreach (var fraction in new[] { nameof(ProductRuleChange.OldMinMarginThreshold), nameof(ProductRuleChange.NewMinMarginThreshold),
                     nameof(ProductRuleChange.OldMaxPriceChangePercent), nameof(ProductRuleChange.NewMaxPriceChangePercent),
                     nameof(ProductRuleChange.OldEmergencyCeilingMultiplier), nameof(ProductRuleChange.NewEmergencyCeilingMultiplier) })
            b.Property<decimal>(fraction).HasPrecision(5, 4);
        // Rows written before the emergency rule existed had it off, at the default ceiling.
        foreach (var flag in new[] { nameof(ProductRuleChange.OldIsEmergencyDeficit), nameof(ProductRuleChange.NewIsEmergencyDeficit) })
            b.Property<bool>(flag).HasDefaultValue(false);
        foreach (var multiplier in new[] { nameof(ProductRuleChange.OldEmergencyCeilingMultiplier), nameof(ProductRuleChange.NewEmergencyCeilingMultiplier) })
            b.Property<decimal>(multiplier).HasDefaultValue(Product.DefaultEmergencyCeilingMultiplier);
        // Like the price audit log, these rows must outlive products and users: never cascade.
        b.HasOne<Product>().WithMany().HasForeignKey(c => c.ProductId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<User>().WithMany().HasForeignKey(c => c.UserId).OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(c => new { c.ProductId, c.ChangedAt }).IsDescending(false, true);
    }
}

internal sealed class UserConfiguration : IEntityTypeConfiguration<User>
{
    public void Configure(EntityTypeBuilder<User> b)
    {
        b.ToTable("Users", t =>
        {
            t.HasCheckConstraint("CK_Users_Role", "\"Role\" IN ('Administrator', 'PricingManager')");
            t.HasCheckConstraint("CK_Users_FailedLoginCount", "\"FailedLoginCount\" >= 0");
        });
        b.HasKey(u => u.Id);
        b.Property(u => u.Email).HasMaxLength(320).IsRequired();
        b.Property(u => u.PasswordHash).HasMaxLength(500).IsRequired();
        b.Property(u => u.Role).HasConversion<string>().HasMaxLength(20);
        b.Property(u => u.IsActive).HasDefaultValue(true);
        b.Property(u => u.SecurityStamp).HasDefaultValueSql("gen_random_uuid()");
        b.HasIndex(u => u.Email).IsUnique();
    }
}
