using PricePred.Domain.Entities;
using PricePred.Domain.ValueObjects;

namespace PricePred.Application.Common.Interfaces;

public interface IPriceGuardrailService
{
    /// <summary>Validates every price regardless of origin (model output or manual entry).</summary>
    GuardrailResult Validate(Product product, decimal proposedPrice, decimal previousPrice);
}
