namespace PricePred.Domain.Entities;

/// <summary>
/// One run of the ERP price import. Kept as history so the dashboard can say when prices were last read
/// successfully, and why the latest attempt failed.
/// </summary>
public class DynamicsSyncRun
{
    public long Id { get; set; }
    public DateTime StartedAt { get; set; }
    public DateTime FinishedAt { get; set; }

    /// <summary>True when every batch was read; partially or completely failed runs are false.</summary>
    public bool Succeeded { get; set; }

    /// <summary>Linked products asked for.</summary>
    public int Requested { get; set; }

    /// <summary>Prices the ERP returned.</summary>
    public int Received { get; set; }

    /// <summary>Products whose price changed in the ERP and was applied here as it was (within the product's rules).</summary>
    public int Updated { get; set; }

    /// <summary>
    /// Products whose ERP price broke the product's rules: the guardrails' correction was applied here instead and queued
    /// for delivery back to the ERP.
    /// </summary>
    public int Adjusted { get; set; }

    /// <summary>What the guardrails corrected (a few examples: reference, ERP price, applied price, reason); null when nothing.</summary>
    public string? AdjustmentDetails { get; set; }

    /// <summary>Products not touched because their own newer price is still on its way to the ERP, or changed meanwhile.</summary>
    public int Skipped { get; set; }

    /// <summary>Linked products the ERP returned no usable price for.</summary>
    public int Missing { get; set; }

    public string? Error { get; set; }
}
