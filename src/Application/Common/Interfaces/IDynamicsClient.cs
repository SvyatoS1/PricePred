using PricePred.Application.Common.Models;

namespace PricePred.Application.Common.Interfaces;

public interface IDynamicsClient
{
    Task<IEnumerable<DynamicsPriceDto>> GetActivePricesAsync(IEnumerable<string> externalProductIds);

    Task PushRecommendedPriceAsync(string externalProductId, decimal newPrice);
}
