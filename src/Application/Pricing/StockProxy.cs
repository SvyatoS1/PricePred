namespace PricePred.Application.Pricing;

/// <summary>
/// Stand-in for on-hand stock until inventory is read from Dynamics 365. It mirrors the stock simulation the model was
/// trained on (ml/training synthetic.simulate_stock_level): a multiple of the trailing monthly run-rate plus noise,
/// evaluated at the midpoint of the training ranges (cover 1-3 -> 2.0, Poisson(2) -> 2).
/// </summary>
public static class StockProxy
{
    private const double Cover = 2.0;
    private const double Noise = 2.0;

    /// <summary>Training filled products without history with a run-rate of one unit per month.</summary>
    private const double NoHistoryRunRate = 1.0;

    public static float Estimate(double? trailingMonthlyDemand)
    {
        var runRate = trailingMonthlyDemand ?? NoHistoryRunRate;
        ArgumentOutOfRangeException.ThrowIfNegative(runRate);
        return (float)(Math.Ceiling(runRate * Cover) + Noise);
    }
}
