using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using PricePred.Domain.Entities;

namespace PricePred.Web.Contracts;

public sealed record LoginRequest([Required] string Email, [Required] string Password);

public sealed record LoginResponse(string Email, string Role);

/// <param name="RecommendationId">
/// Optional optimistic-concurrency check: the recommendation the client believes is displayed. The server always
/// confirms the product's CURRENT pending recommendation; if this id no longer matches it, the answer is 409.
/// </param>
public sealed record ConfirmRecommendationRequest(Guid? RecommendationId);

/// <param name="Price">The manager's own price; must satisfy the product's rules (margin floor, max change, price range).</param>
/// <param name="RecommendationId">Optional optimistic-concurrency check, as for confirm.</param>
public sealed record OverrideRecommendationRequest([property: System.Text.Json.Serialization.JsonRequired] decimal Price, Guid? RecommendationId);

/// <summary>422 body: why the price was rejected and the range that would have been accepted.</summary>
public sealed record InvalidPriceResponse(string Reason, decimal? LowerBound, decimal? UpperBound);

/// <param name="AllowedLower">Lowest price the rules allow right now (client-side validation uses [AllowedLower, AllowedUpper]; the server re-validates).</param>
public sealed record ProductDetailResponse(
    Guid Id, string? ExternalId, string Name, string Category, decimal Cost, decimal MinPrice, decimal MaxPrice, decimal CurrentPrice,
    decimal MinMarginThreshold, decimal MaxPriceChangePercent, decimal AllowedLower, decimal AllowedUpper, bool RulesAreFeasible)
{
    public static ProductDetailResponse From(Product p, Application.Pricing.FeasibleBounds b) => new(
        p.Id, p.ExternalId, p.Name, p.Category, p.Cost, p.MinPrice, p.MaxPrice, p.CurrentPrice,
        p.MinMarginThreshold, p.MaxPriceChangePercent, b.Lower, b.Upper, b.IsFeasible);
}

public sealed record AuditEntryResponse(
    long Id, DateTime Timestamp, decimal OldPrice, decimal NewPrice, string Source, string? ModelVersion, Guid? UserId, string? UserEmail);

public sealed record ConfirmedRecommendationResponse(Guid RecommendationId, Guid ProductId, decimal NewPrice, DateTime DecidedAt);

public sealed record ReasonResponse(string Reason);

/// <summary>Clients should treat <see cref="Id"/> as "what I am looking at", and send it back as the concurrency check.</summary>
public sealed record RecommendationResponse(
    Guid Id, Guid ProductId, decimal RecommendedPrice, float PredictedDemand, decimal ElasticityCoefficient,
    string Status, bool IsConstraintBinding, string? ConstraintBound, string? GuardrailReason, string? ModelVersion,
    DateTime CreatedAt, DateTime? DecidedAt, Guid? DecidedByUserId, JsonElement? Explanation)
{
    public static RecommendationResponse From(PriceRecommendation r) => new(
        r.Id, r.ProductId, r.RecommendedPrice, r.PredictedDemand, r.ElasticityCoefficient,
        r.Status.ToString(), r.IsConstraintBinding, r.ConstraintBound?.ToString(), r.GuardrailReason, r.ModelVersion,
        r.CreatedAt, r.DecidedAt, r.DecidedByUserId,
        string.IsNullOrWhiteSpace(r.ShapValuesJson) ? null : JsonDocument.Parse(r.ShapValuesJson).RootElement.Clone());
}
