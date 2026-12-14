using PricePred.Infrastructure.Dynamics;
using PricePred.Infrastructure.Erp.Odoo;

namespace PricePred.Infrastructure.Erp;

/// <summary>
/// Bound from the "Erp" configuration section: which system the prices are synchronized with, and how. The sync tuning
/// (batch sizes, retry delays, see ErpSyncOptions) lives in the same section.
/// </summary>
public sealed class ErpOptions
{
    public const string MockMode = "Mock";
    public const string OdooMode = "Odoo";
    public const string DynamicsRetailMode = "DynamicsRetail";

    /// <summary>"Mock" (in-memory, local development and demo), "Odoo" (Odoo Community or Online) or "DynamicsRetail" (Dynamics 365 Commerce).</summary>
    public string Mode { get; set; } = MockMode;

    /// <summary>When the price import runs (cron, UTC). The nightly recalculation also imports right before it starts.</summary>
    public string ImportCron { get; set; } = "30 * * * *";

    public OdooOptions Odoo { get; set; } = new();
    public DynamicsRetailOptions DynamicsRetail { get; set; } = new();

    public bool IsMock => string.Equals(Mode, MockMode, StringComparison.OrdinalIgnoreCase);
    public bool IsOdoo => string.Equals(Mode, OdooMode, StringComparison.OrdinalIgnoreCase);
    public bool IsDynamicsRetail => string.Equals(Mode, DynamicsRetailMode, StringComparison.OrdinalIgnoreCase);

    /// <summary>Product name of the connected system, for the dashboard. The mock is the stand-in for any of them.</summary>
    public string SystemName => IsOdoo ? "Odoo" : IsDynamicsRetail ? "Dynamics 365" : "ERP";
}
