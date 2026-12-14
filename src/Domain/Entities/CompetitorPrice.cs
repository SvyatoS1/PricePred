namespace PricePred.Domain.Entities;

/// <summary>TimescaleDB hypertable row, partitioned on <see cref="ObservedAt"/>.</summary>
public class CompetitorPrice
{
    public long Id { get; set; }
    public Guid ProductId { get; set; }
    public DateTime ObservedAt { get; set; }
    public string CompetitorName { get; set; } = string.Empty;
    public decimal Price { get; set; }
}
