using PricePred.Application.Common.Models;
using PricePred.Domain.Entities;

namespace PricePred.Application.Common.Interfaces;

/// <summary>Where competitor prices come from: a simulation, or the structured data of shops the owner listed.</summary>
public interface ICompetitorPriceSource
{
    /// <summary>For logs: what kind of data this is.</summary>
    string Name { get; }

    /// <param name="products">Active products to look up.</param>
    /// <param name="latestKnown">Each competitor's most recent stored price per product, for sources that continue a series.</param>
    Task<IReadOnlyList<CompetitorObservation>> FetchAsync(
        IReadOnlyList<Product> products, IReadOnlyList<CompetitorObservation> latestKnown, CancellationToken ct = default);
}

/// <summary>The CompetitorPrices hypertable. Rows are only ever added.</summary>
public interface ICompetitorPriceRepository
{
    /// <summary>Each competitor's most recent observation per product, observed at or after <paramref name="since"/>.</summary>
    Task<IReadOnlyList<CompetitorObservation>> GetLatestAsync(IReadOnlyCollection<Guid> productIds, DateTime since, CancellationToken ct = default);

    Task AddRangeAsync(IReadOnlyList<CompetitorObservation> observations, CancellationToken ct = default);
}
