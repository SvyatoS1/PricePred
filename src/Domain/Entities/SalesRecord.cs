namespace PricePred.Domain.Entities;

/// <summary>TimescaleDB hypertable row, partitioned on <see cref="SaleDate"/>.</summary>
public class SalesRecord
{
    public long Id { get; set; }
    public Guid ProductId { get; set; }
    public DateTime SaleDate { get; set; }
    public int Quantity { get; set; }
    public decimal Price { get; set; }
}
