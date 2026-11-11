namespace PricePred.Application.Common.Models;

/// <summary>One competitor's price for one of our products at one moment.</summary>
public sealed record CompetitorObservation(Guid ProductId, string CompetitorName, decimal Price, DateTime ObservedAt);
