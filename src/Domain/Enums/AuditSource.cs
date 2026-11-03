namespace PricePred.Domain.Enums;

public enum AuditSource
{
    Model = 0,
    GuardrailSystem = 1,
    Manager = 2,

    /// <summary>The price was changed in Dynamics 365 Commerce and brought in by the price import.</summary>
    Dynamics = 3,
}
