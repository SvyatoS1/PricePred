using System.Collections.Concurrent;
using PricePred.Application.Common.Interfaces;
using PricePred.Application.Common.Models;

namespace PricePred.Infrastructure.Dynamics;

/// <summary>
/// Local/demo stand-in for Dynamics 365 Commerce. Same contract as the real client: unknown products get a stable,
/// plausible price derived from their id; pushed prices are remembered and returned by later reads.
/// </summary>
public sealed class MockDynamicsClient : IDynamicsClient
{
    private readonly ConcurrentDictionary<string, decimal> _prices = new(StringComparer.Ordinal);

    public Task<IEnumerable<DynamicsPriceDto>> GetActivePricesAsync(IEnumerable<string> externalProductIds)
    {
        ArgumentNullException.ThrowIfNull(externalProductIds);
        IEnumerable<DynamicsPriceDto> prices = externalProductIds
            .Distinct(StringComparer.Ordinal)
            .Select(id => new DynamicsPriceDto(id, _prices.GetOrAdd(id, SeedPrice)))
            .ToList();
        return Task.FromResult(prices);
    }

    public Task PushRecommendedPriceAsync(string externalProductId, decimal newPrice)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(externalProductId);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(newPrice, 0m);
        _prices[externalProductId] = newPrice;
        return Task.CompletedTask;
    }

    /// <summary>Deterministic 5.00-199.99 price from a stable (not string.GetHashCode) FNV-1a hash of the id.</summary>
    private static decimal SeedPrice(string externalProductId)
    {
        uint hash = 2166136261;
        foreach (var c in externalProductId) hash = (hash ^ c) * 16777619;
        return 5m + (hash % 19500) / 100m;
    }
}
