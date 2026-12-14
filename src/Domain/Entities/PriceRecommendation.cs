using PricePred.Domain.Enums;

namespace PricePred.Domain.Entities;

public class PriceRecommendation
{
    public Guid Id { get; set; }
    public Guid ProductId { get; set; }
    /// <summary>
    /// The product's price at the moment this recommendation was calculated (the "previous price" its bounds and elasticity
    /// are based on). Kept for audit and explanation only: when the recommendation is decided, the rules are validated
    /// against the product's CURRENT price, which may have moved since (e.g. a Dynamics sync or another decision).
    /// Null for recommendations created before this field existed.
    /// </summary>
    public decimal? BasePrice { get; set; }

    public decimal RecommendedPrice { get; set; }
    public float PredictedDemand { get; set; }
    public decimal ElasticityCoefficient { get; set; }

    /// <summary>Pre-computed SHAP values (feature name → value) serialized as JSON. Never recomputed on the .NET side.</summary>
    public string? ShapValuesJson { get; set; }

    /// <summary>Version of the ONNX model that produced the prediction (see ml/training).</summary>
    public string? ModelVersion { get; set; }

    /// <summary>
    /// Set when the best price found sits exactly on an edge of the feasible corridor (margin floor, max change, price
    /// range): the model would prefer to go further, but policy stops it. Null when the optimum is strictly inside.
    /// </summary>
    public PriceBound? ConstraintBound { get; set; }

    /// <summary>Diagnostic flag derived from <see cref="ConstraintBound"/> (not stored separately).</summary>
    public bool IsConstraintBinding => ConstraintBound is not null;

    /// <summary>Why the guardrails changed the model's price (null when it was approved as is). Includes infeasible-constraint conflicts.</summary>
    public string? GuardrailReason { get; set; }

    public RecommendationStatus Status { get; set; } = RecommendationStatus.PendingReview;

    /// <summary>True while a manager can still act on it (PendingReview or SystemAdjusted); false once decided or superseded.</summary>
    public bool IsAwaitingReview => Status.IsAwaitingReview();

    public DateTime CreatedAt { get; set; }

    /// <summary>
    /// The price actually applied by the decision: equals <see cref="RecommendedPrice"/> when confirmed, the manager's own
    /// price when manually adjusted. Null until decided. The gap between the two is the model-vs-manager deviation.
    /// </summary>
    public decimal? DecidedPrice { get; set; }

    /// <summary>The manager who decided; null for system transitions such as <see cref="RecommendationStatus.Superseded"/>.</summary>
    public Guid? DecidedByUserId { get; set; }

    /// <summary>When the recommendation left the review queue: decided by a manager, or superseded by a newer run.</summary>
    public DateTime? DecidedAt { get; set; }
}
