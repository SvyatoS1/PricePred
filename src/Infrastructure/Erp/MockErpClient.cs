using System.Collections.Concurrent;
using PricePred.Application.Common.Exceptions;
using PricePred.Application.Common.Interfaces;
using PricePred.Application.Common.Models;

namespace PricePred.Infrastructure.Erp;

/// <summary>
/// Local/demo stand-in for an ERP (Odoo, Dynamics 365 Commerce), with the same contract as the real clients. It knows a product from the
/// moment it is first asked about, starting from the price the catalog was loaded with (in a real deployment the catalog
/// comes from the ERP, so the two agree until someone changes a price); ids it cannot find are left out of the answer,
/// as the real clients do. Pushed prices are remembered and returned by later reads.
/// </summary>
public sealed class MockErpClient : IErpClient
{
    /// <summary>Finds the catalog price of the given ERP ids (unknown ids are simply absent from the result).</summary>
    public delegate Task<IReadOnlyDictionary<string, decimal>> CatalogLookup(IReadOnlyCollection<string> externalIds, CancellationToken ct);

    private static readonly IReadOnlyDictionary<string, decimal> NoProducts = new Dictionary<string, decimal>();

    private readonly ConcurrentDictionary<string, decimal> _prices = new(StringComparer.Ordinal);
    private readonly CatalogLookup _catalog;
    private volatile bool _simulateOutage;

    /// <summary>An ERP that knows no products until prices are pushed or set.</summary>
    public MockErpClient() : this(static (_, _) => Task.FromResult(NoProducts)) { }

    public MockErpClient(CatalogLookup catalog) => _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));

    /// <summary>Demo switch: while on, every call fails like an unreachable ERP (a temporary error).</summary>
    public bool SimulateOutage
    {
        get => _simulateOutage;
        set => _simulateOutage = value;
    }

    public async Task<IEnumerable<ErpPriceDto>> GetActivePricesAsync(IEnumerable<string> externalProductIds)
    {
        ArgumentNullException.ThrowIfNull(externalProductIds);
        ThrowIfOutage();

        var ids = externalProductIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToList();
        var firstSeen = ids.Where(id => !_prices.ContainsKey(id)).ToList();
        if (firstSeen.Count > 0)
        {
            foreach (var (id, price) in await _catalog(firstSeen, CancellationToken.None))
                _prices.TryAdd(id, price);   // TryAdd: a push that raced in first is newer and wins
        }

        return ids
            .Where(id => _prices.ContainsKey(id))
            .Select(id => new ErpPriceDto(id, _prices[id]))
            .ToList();
    }

    public Task PushRecommendedPriceAsync(string externalProductId, decimal newPrice)
    {
        Validate(externalProductId, newPrice);
        ThrowIfOutage();
        _prices[externalProductId] = newPrice;
        return Task.CompletedTask;
    }

    /// <summary>Demo hook: a price changed directly in the ERP, to be picked up by the next import.</summary>
    public void SetPrice(string externalProductId, decimal price)
    {
        Validate(externalProductId, price);
        _prices[externalProductId] = price;
    }

    private static void Validate(string externalProductId, decimal price)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(externalProductId);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(price, 0m);
    }

    private void ThrowIfOutage()
    {
        if (_simulateOutage)
            throw new ErpSyncException("The ERP is unreachable (simulated outage of the mock client).", isTransient: true);
    }
}
