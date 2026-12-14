using System.Security.Cryptography;
using System.Text;
using PricePred.Application.Common.Interfaces;
using PricePred.Application.Common.Models;
using PricePred.Domain.Entities;

namespace PricePred.Infrastructure.Competitors;

/// <summary>
/// Stand-in for real competitor data, built like the training data (ml/training synthetic.py): each product has 2-4 competitors,
/// each keeping a persistent gap of 5-15% above or below our current price, plus up to 1% noise per observation. Gaps and the set of
/// competitors are derived from a stable hash, so they stay the same from run to run. The names say these are simulated.
/// </summary>
public sealed class SimulatedCompetitorPriceSource(TimeProvider time, Random? random = null) : ICompetitorPriceSource
{
    public static readonly IReadOnlyList<string> Competitors = Enumerable.Range(1, 8).Select(i => $"Симульований конкурент {i}").ToArray();

    public const double MinGap = 0.05;
    public const double MaxGap = 0.15;
    public const double Noise = 0.01;

    private readonly Random _random = random ?? Random.Shared;

    public string Name => "simulated";

    public Task<IReadOnlyList<CompetitorObservation>> FetchAsync(
        IReadOnlyList<Product> products, IReadOnlyList<CompetitorObservation> latestKnown, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(products);
        var now = time.GetUtcNow().UtcDateTime;
        var result = new List<CompetitorObservation>(products.Count * 3);
        foreach (var product in products)
        {
            foreach (var competitor in CompetitorsOf(product.Id))
            {
                double price = (double)product.CurrentPrice * (1 + Gap(product.Id, competitor)) * (1 + (_random.NextDouble() * 2 - 1) * Noise);
                result.Add(new CompetitorObservation(product.Id, competitor, Math.Round((decimal)price, 2), now));
            }
        }
        return Task.FromResult<IReadOnlyList<CompetitorObservation>>(result);
    }

    /// <summary>2-4 of the simulated competitors, the same ones every run.</summary>
    public static IReadOnlyList<string> CompetitorsOf(Guid productId)
    {
        var count = 2 + (int)(Hash(productId, "count") % 3);
        return Competitors.OrderBy(name => Hash(productId, name)).Take(count).ToArray();
    }

    /// <summary>The competitor's persistent gap to our price: ±5-15%.</summary>
    public static double Gap(Guid productId, string competitor)
    {
        var h = Hash(productId, competitor);
        double size = MinGap + (MaxGap - MinGap) * ((h >> 1) % 10_000) / 9_999d;
        return (h & 1) == 0 ? size : -size;
    }

    private static ulong Hash(Guid productId, string salt)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(productId.ToString("N") + "|" + salt));
        return BitConverter.ToUInt64(bytes, 0);
    }
}
