using Microsoft.EntityFrameworkCore;
using PricePred.Application.Common.Interfaces;
using PricePred.Application.Common.Models;
using PricePred.Domain.Entities;

namespace PricePred.Infrastructure.Persistence.Repositories;

internal sealed class CompetitorPriceRepository(AppDbContext db) : ICompetitorPriceRepository
{
    public async Task<IReadOnlyList<CompetitorObservation>> GetLatestAsync(
        IReadOnlyCollection<Guid> productIds, DateTime since, CancellationToken ct = default)
    {
        var ids = productIds.ToArray();
        var rows = await db.Database.SqlQuery<LatestRow>($"""
            SELECT DISTINCT ON ("ProductId", "CompetitorName") "ProductId", "CompetitorName", "Price", "ObservedAt"
            FROM "CompetitorPrices"
            WHERE "ProductId" = ANY({ids}) AND "ObservedAt" >= {since}
            ORDER BY "ProductId", "CompetitorName", "ObservedAt" DESC
            """).ToListAsync(ct);
        return rows.Select(r => new CompetitorObservation(r.ProductId, r.CompetitorName, r.Price, r.ObservedAt)).ToList();
    }

    public async Task AddRangeAsync(IReadOnlyList<CompetitorObservation> observations, CancellationToken ct = default)
    {
        db.CompetitorPrices.AddRange(observations.Select(o => new CompetitorPrice
        {
            ProductId = o.ProductId, CompetitorName = o.CompetitorName, Price = o.Price, ObservedAt = o.ObservedAt,
        }));
        try
        {
            await db.SaveChangesAsync(ct);
        }
        finally
        {
            db.ChangeTracker.Clear();
        }
    }

    private sealed class LatestRow
    {
        public Guid ProductId { get; set; }
        public string CompetitorName { get; set; } = "";
        public decimal Price { get; set; }
        public DateTime ObservedAt { get; set; }
    }
}
