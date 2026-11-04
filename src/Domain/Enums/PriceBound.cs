namespace PricePred.Domain.Enums;

/// <summary>Which limit stopped a recommendation from going further.</summary>
public enum PriceBound
{
    /// <summary>The bottom of the feasible price corridor.</summary>
    Lower = 0,

    /// <summary>The top of the feasible price corridor.</summary>
    Upper = 1,

    /// <summary>A raise stopped where expected units would fall by more than the configured share (inside the corridor).</summary>
    VolumeCap = 2,
}
