using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Serialization;
using PricePred.Domain.Entities;
using PricePred.Domain.Enums;
using PricePred.Domain.ValueObjects;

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
/// <param name="IsEmergencyDeficit">The product is in an emergency shortage: wider change, higher ceiling, no volume limit.</param>
/// <param name="EmergencyCeilingMultiplier">The ceiling during a deficit, as a multiple of MaxPrice.</param>
public sealed record ProductDetailResponse(
    Guid Id, string? ExternalId, string Name, string Category, decimal Cost, decimal MinPrice, decimal MaxPrice, decimal CurrentPrice,
    decimal MinMarginThreshold, decimal MaxPriceChangePercent, decimal AllowedLower, decimal AllowedUpper, bool RulesAreFeasible,
    bool IsEmergencyDeficit, decimal EmergencyCeilingMultiplier)
{
    public static ProductDetailResponse From(Product p, Application.Pricing.FeasibleBounds b) => new(
        p.Id, p.ExternalId, p.Name, p.Category, p.Cost, p.MinPrice, p.MaxPrice, p.CurrentPrice,
        p.MinMarginThreshold, p.MaxPriceChangePercent, b.Lower, b.Upper, b.IsFeasible, p.IsEmergencyDeficit, p.EmergencyCeilingMultiplier);
}

public sealed record AuditEntryResponse(
    long Id, DateTime Timestamp, decimal OldPrice, decimal NewPrice, string Source, string? ModelVersion, Guid? UserId, string? UserEmail);

/// <param name="DynamicsPushQueued">The new price was queued for delivery to Dynamics 365 (see GET api/products/{id}/pushes).</param>
public sealed record ConfirmedRecommendationResponse(Guid RecommendationId, Guid ProductId, decimal NewPrice, DateTime DecidedAt, bool DynamicsPushQueued);

/// <param name="Mode">Erp:Mode: "Mock", "Odoo" or "DynamicsRetail".</param>
/// <param name="LastSuccessfulImportAt">Age of the "last known good" prices the system works with.</param>
/// <param name="OldestUndeliveredSince">Creation time of the oldest price not yet in the ERP.</param>
/// <param name="LastImportAdjusted">ERP prices the latest import found outside the product's rules and corrected.</param>
/// <param name="LastImportAdjustmentDetails">Examples of those corrections (reference, ERP price, applied price, reason).</param>
public sealed record DynamicsSyncStatusResponse(
    string Mode, DateTime? LastImportAt, bool? LastImportSucceeded, string? LastImportError, DateTime? LastSuccessfulImportAt,
    int PendingPushes, int FailedPushes, DateTime? OldestUndeliveredSince, string? LatestPushError,
    int LastImportAdjusted = 0, string? LastImportAdjustmentDetails = null)
{
    public static DynamicsSyncStatusResponse From(string mode, Application.Dynamics.DynamicsSyncStatus s) => new(
        mode, s.LastImport?.FinishedAt, s.LastImport?.Succeeded, s.LastImport?.Error, s.LastSuccessfulImportAt,
        s.Pushes.Pending, s.Pushes.Failed, s.Pushes.OldestUnsettledSince, s.Pushes.LatestError,
        s.LastImport?.Adjusted ?? 0, s.LastImport?.AdjustmentDetails);
}

public sealed record PricePushResponse(
    Guid Id, string ExternalProductId, decimal Price, string Status, int Attempts, DateTime CreatedAt, DateTime NextAttemptAt,
    DateTime? LastAttemptAt, DateTime? CompletedAt, string? LastError, Guid? RecommendationId)
{
    public static PricePushResponse From(PricePush p) => new(
        p.Id, p.ExternalProductId, p.Price, p.Status.ToString(), p.Attempts, p.CreatedAt, p.NextAttemptAt,
        p.LastAttemptAt, p.CompletedAt, p.LastError, p.RecommendationId);
}

public sealed record RetryFailedPushesResponse(int Requeued);

public sealed record UpdateProductRulesRequest(
    [property: JsonRequired] decimal Cost, [property: JsonRequired] decimal MinPrice, [property: JsonRequired] decimal MaxPrice,
    [property: JsonRequired] decimal MinMarginThreshold, [property: JsonRequired] decimal MaxPriceChangePercent,
    [property: JsonRequired] bool IsActive, [property: JsonRequired] bool IsEmergencyDeficit,
    [property: JsonRequired] decimal EmergencyCeilingMultiplier, [property: JsonRequired] int ExpectedRulesVersion, bool ConfirmInfeasible = false);

/// <param name="Changed">False when the rules already were exactly these.</param>
/// <param name="AllowedLower">Lowest price the rules allow right now, at the product's current price.</param>
public sealed record RulesSavedResponse(int RulesVersion, bool Changed, decimal AllowedLower, decimal AllowedUpper, bool RulesAreFeasible);

/// <summary>422 body: why the rules were refused; <see cref="Violations"/> names each broken rule.</summary>
public sealed record InvalidRulesResponse(string Reason, IReadOnlyList<string> Violations);

public sealed record RuleChangeResponse(long Id, DateTime ChangedAt, string? UserEmail, ProductRules Before, ProductRules After);

public sealed record CreateUserRequest([Required] string Email, [property: JsonRequired] UserRole Role);

/// <param name="TemporaryPassword">Returned once; only its hash is stored.</param>
public sealed record CreatedUserResponse(Guid Id, string Email, string TemporaryPassword);

public sealed record TemporaryPasswordResponse(string TemporaryPassword);

public sealed record ChangeRoleRequest([property: JsonRequired] UserRole Role);

public sealed record SetActiveRequest([property: JsonRequired] bool IsActive);

public sealed record ChangePasswordRequest([Required] string CurrentPassword, [Required] string NewPassword);

/// <param name="JobId">Hangfire job id: follow it on the /hangfire dashboard.</param>
public sealed record JobQueuedResponse(string? JobId);

public sealed record ReasonResponse(string Reason);

/// <summary>Clients should treat <see cref="Id"/> as "what I am looking at", and send it back as the concurrency check.</summary>
public sealed record RecommendationResponse(
    Guid Id, Guid ProductId, decimal? BasePrice, decimal RecommendedPrice, float PredictedDemand, decimal ElasticityCoefficient,
    string Status, bool IsConstraintBinding, string? ConstraintBound, string? GuardrailReason, string? ModelVersion,
    DateTime CreatedAt, DateTime? DecidedAt, Guid? DecidedByUserId, JsonElement? Explanation)
{
    public static RecommendationResponse From(PriceRecommendation r) => new(
        r.Id, r.ProductId, r.BasePrice, r.RecommendedPrice, r.PredictedDemand, r.ElasticityCoefficient,
        r.Status.ToString(), r.IsConstraintBinding, r.ConstraintBound?.ToString(), r.GuardrailReason, r.ModelVersion,
        r.CreatedAt, r.DecidedAt, r.DecidedByUserId,
        string.IsNullOrWhiteSpace(r.ShapValuesJson) ? null : JsonDocument.Parse(r.ShapValuesJson).RootElement.Clone());
}
