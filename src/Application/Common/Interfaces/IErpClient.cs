using PricePred.Application.Common.Models;

namespace PricePred.Application.Common.Interfaces;

/// <summary>
/// The system that masters the catalog's prices (Odoo, Dynamics 365 Commerce, ...). Products are matched by
/// <c>Product.ExternalId</c>; what that id is depends on the system (Odoo: the product's internal reference).
/// Failures are reported as <see cref="Exceptions.ErpSyncException"/>.
/// </summary>
public interface IErpClient
{
    /// <summary>The current price of each given product. Ids the system does not know (or cannot resolve to one product) are left out.</summary>
    Task<IEnumerable<ErpPriceDto>> GetActivePricesAsync(IEnumerable<string> externalProductIds);

    Task PushRecommendedPriceAsync(string externalProductId, decimal newPrice);
}
