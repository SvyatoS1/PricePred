namespace PricePred.Domain.Entities;

/// <summary>
/// One run of the Dynamics 365 price import. Kept as history so the dashboard can say when prices were last read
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

    /// <summary>Prices Dynamics 365 returned.</summary>
    public int Received { get; set; }

    /// <summary>Products whose price changed in Dynamics 365 and was applied here.</summary>
    public int Updated { get; set; }

    /// <summary>Products not touched because their own newer price is still on its way to Dynamics 365, or changed meanwhile.</summary>
    public int Skipped { get; set; }

    /// <summary>Linked products Dynamics 365 returned no usable price for.</summary>
    public int Missing { get; set; }

    public string? Error { get; set; }
}
