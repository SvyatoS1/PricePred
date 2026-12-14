using PricePred.Application.Common.Models;
using PricePred.Domain.Entities;

namespace PricePred.Application.Pricing;

/// <summary>Builds one price recommendation for one product. Pure and thread-safe: no I/O, no shared mutable state.</summary>
public interface IRecommendationGenerator
{
    PriceRecommendation Generate(Product product, ProductSignals signals, DateOnly asOf);
}
