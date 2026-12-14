using PricePred.Application.Common.Models;
using PricePred.Domain.Entities;

namespace PricePred.Application.Common.Interfaces;

/// <summary>Supplies the market/stock inputs of the feature vector. Bulk by design: one round-trip for the whole catalog.</summary>
public interface IProductSignalsProvider
{
    Task<IReadOnlyDictionary<Guid, ProductSignals>> GetSignalsAsync(
        IReadOnlyCollection<Product> products, DateOnly asOf, CancellationToken ct = default);
}
