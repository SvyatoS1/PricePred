# Dynamic Pricing Information System — Project Spec

This file is the working specification for an information system for dynamic
pricing in e-commerce, based on ensemble learning, demand elasticity modeling,
and real-time data processing. It backs a master's thesis (chapter 3 =
implementation), but should be built as real, working, production-quality
code — not a toy demo. Read this whole file before writing code.

## 1. What this system does

A decision-support system for e-commerce pricing managers. It does **not**
replace human judgment — it recommends, explains, and lets a manager confirm
or override.

Pipeline: historical sales/competitor/seasonality data → Random Forest demand
forecast → price-grid search for the profit-maximizing price → elasticity
coefficient computed as a byproduct → SHAP explanation of the recommendation
→ business-rule (guardrail) validation → stored recommendation → manager
reviews in a dashboard → confirmed price optionally pushed to Microsoft
Dynamics 365 Commerce.

## 2. Tech stack (exact — do not substitute without asking)

| Layer | Technology |
|---|---|
| Language (app) | C# / .NET 8 |
| API | ASP.NET Core Web API |
| Dashboard | Blazor Server (same solution as API) |
| ORM | Entity Framework Core 8 + Npgsql |
| Database | PostgreSQL 16 + TimescaleDB extension |
| Background jobs | Hangfire (`Hangfire.PostgreSql` storage) |
| Real-time push | SignalR (built into ASP.NET Core) |
| ML inference | `Microsoft.ML.OnnxRuntime` |
| ML training | Python 3.12, separate from the app, offline only |
| ML libraries | scikit-learn, pandas, numpy, shap, skl2onnx, joblib |
| Unit tests | xUnit |
| Containerization | Docker + docker-compose |

**Do not** introduce Node.js, React, MongoDB, Java, or any BI/low-code
platform (Power Apps, AI Builder) as a replacement for the above — these were
evaluated and rejected (see thesis section 3.2). A Canvas-App proof-of-concept
against the same REST API may be added later as a bonus, never as a
replacement for the Blazor dashboard.

## 3. Solution structure

Follow Jason Taylor's Clean Architecture layering
(https://github.com/jasontaylordev/CleanArchitecture as the structural
reference — `dotnet new ca-sln --client-framework None` is a reasonable
starting scaffold, then add a Blazor Server project for the dashboard
instead of a SPA client).

```
/src
  /Domain            # entities, enums, domain exceptions, business rules. No dependencies on anything.
  /Application       # use cases (commands/queries), DTOs, interfaces for everything in Infrastructure
  /Infrastructure    # EF Core, ONNX inference, Dynamics client, Hangfire jobs — implements Application interfaces
  /Web               # ASP.NET Core API controllers, Blazor pages/components, SignalR hubs
/ml
  /training          # Python: dataset prep, training, SHAP, ONNX export
  /data              # Olist dataset + synthetic competitor/clickstream generator
/tests
  /Domain.UnitTests
  /Application.UnitTests
docker-compose.yml
```

Dependency rule: `Domain` depends on nothing. `Application` depends only on
`Domain`. `Infrastructure` and `Web` depend on `Application`. Never let
`Domain` or `Application` reference EF Core, ASP.NET, or any NuGet package
that isn't pure .NET/BCL.

## 4. Database schema (PostgreSQL + TimescaleDB)

Six tables. `SalesRecords` and `CompetitorPrices` are hypertables
(`create_hypertable`, partitioned on their timestamp column).

```
Products
  Id (PK), ExternalId (Dynamics 365 id), Name, Category,
  Cost, MinPrice, MaxPrice, CurrentPrice,
  MinMarginThreshold (decimal, e.g. 0.15), MaxPriceChangePercent (decimal, e.g. 0.10)

SalesRecords (hypertable on SaleDate)
  Id (PK), ProductId (FK), SaleDate, Quantity, Price

CompetitorPrices (hypertable on ObservedAt)
  Id (PK), ProductId (FK), ObservedAt, CompetitorName, Price

PriceRecommendations
  Id (PK), ProductId (FK), RecommendedPrice, PredictedDemand,
  ElasticityCoefficient, ShapValuesJson, Status
    (PendingReview | Confirmed | ManuallyAdjusted | SystemAdjusted),
  CreatedAt, DecidedByUserId (FK, nullable), DecidedAt (nullable)

AuditLog (append-only — no UPDATE/DELETE permission at the DB role level)
  Id (PK), ProductId (FK), OldPrice, NewPrice, Source
    (Model | GuardrailSystem | Manager), ModelVersion, Timestamp, UserId (FK)

Users
  Id (PK), Email, PasswordHash, Role (Administrator | PricingManager)
```

## 5. Core domain interfaces (Application layer)

```csharp
public interface IDemandForecastService
{
    float PredictDemand(float[] featureVector); // order: price, competitor_price, seasonality, stock_level, category_encoded
}

public interface IPriceGuardrailService
{
    GuardrailResult Validate(Product product, decimal proposedPrice, decimal previousPrice);
}

public interface IDynamicsClient
{
    Task<IEnumerable<DynamicsPriceDto>> GetActivePricesAsync(IEnumerable<string> externalProductIds);
    Task PushRecommendedPriceAsync(string externalProductId, decimal newPrice);
}

public interface IPriceRecommendationRepository
{
    Task SaveAsync(PriceRecommendation recommendation);
    Task<PriceRecommendation?> GetPendingForProductAsync(Guid productId);
}

public interface IAuditLogRepository
{
    Task AppendAsync(AuditLogEntry entry); // never expose Update/Delete
}
```

Feature vector order (`price, competitor_price, seasonality, stock_level,
category_encoded`) must stay identical between the Python training script and
the C# inference call — this is the single most important consistency
constraint in the whole system. If you add/remove/reorder a feature, update
both sides and bump `ModelVersion`.

## 6. Core algorithm (Application layer, already designed — implement as-is)

> **Superseded (owner decision, 2026-11-04):** the forest learned "price" from comparing products with each other, so its
> demand curve put the optimum on the top edge for ~97% of products. `PriceOptimizer` now asks the forest once, at the current
> price, and moves along the category's measured elasticity: `d(p) = d(p0) * (p/p0)^e` (`ml/training/pricepred_ml/elasticity.py`,
> shipped in `model_meta.json`). `ElasticityCoefficient` stores that measured value. Raises are also capped so expected units fall
> by at most `Pricing:MaxVolumeLoss` (default 5%): a business rule shaping the recommendation, not a guardrail, and flagged as
> `PriceBound.VolumeCap`. The feature vector is 13 long (schema v3, `FeatureVector.Names`): the original 7 plus past-sales features.
> The snippet is kept for reference only.
>
> **Update (owner decision, 2026-11-11):** schema v4 adds `demand_last_7_days` (14 features). `Product.IsEmergencyDeficit` is a
> business rule set by an administrator: while on, the max change doubles, the ceiling is `MaxPrice × EmergencyCeilingMultiplier`
> and the volume cap is off. It is deliberately not a model feature (no synthetic deficits in training).

```csharp
// Price search + elasticity — grid search because the RF demand function is
// piecewise-constant, so no closed-form optimum exists.
public PriceRecommendation OptimizePrice(
    Product product, float[] baseFeatures, IDemandForecastService forecastService)
{
    decimal bestPrice = product.CurrentPrice;
    double bestProfit = double.MinValue;
    var demandCurve = new List<(decimal Price, float Demand)>();

    for (decimal price = product.MinPrice; price <= product.MaxPrice; price += PriceStep)
    {
        float[] features = ReplacePriceFeature(baseFeatures, price);
        float predictedDemand = forecastService.PredictDemand(features);
        demandCurve.Add((price, predictedDemand));

        double profit = (double)(price - product.Cost) * predictedDemand;
        if (profit > bestProfit) { bestProfit = profit; bestPrice = price; }
    }

    decimal elasticity = CalculateElasticity(demandCurve, product.CurrentPrice);
    var bestPoint = demandCurve.First(d => d.Price == bestPrice);

    return new PriceRecommendation
    {
        ProductId = product.Id,
        RecommendedPrice = bestPrice,
        PredictedDemand = bestPoint.Demand,
        ElasticityCoefficient = elasticity,
        Status = RecommendationStatus.PendingReview
    };
}

private decimal CalculateElasticity(List<(decimal Price, float Demand)> curve, decimal currentPrice)
{
    var basePoint = curve.OrderBy(c => Math.Abs(c.Price - currentPrice)).First();
    var nextPoint = curve.FirstOrDefault(c => c.Price == basePoint.Price + PriceStep);
    if (nextPoint == default || basePoint.Demand == 0) return 0m;

    double demandChangePct = (nextPoint.Demand - basePoint.Demand) / (double)basePoint.Demand;
    double priceChangePct = (double)PriceStep / (double)basePoint.Price;
    return (decimal)(demandChangePct / priceChangePct);
}
```

> **Superseded (owner decision):** the sequential version below is replaced by `PriceGuardrailService`, which clamps
> into the feasible interval `[max(margin floor, -MaxChange, MinPrice), min(+MaxChange, MaxPrice)]`, rounds to the cent
> in the safe direction, and returns `GuardrailResult.ConstraintsConflict` (margin floor wins) when infeasible.
> The snippet is kept for reference only.

Guardrails run **after** optimization, on every price regardless of origin
(model output or manager's manual entry) — never bypass this check:

```csharp
public GuardrailResult Validate(Product product, decimal proposedPrice, decimal previousPrice)
{
    decimal margin = (proposedPrice - product.Cost) / proposedPrice;
    if (margin < product.MinMarginThreshold)
        return GuardrailResult.Adjusted(
            product.Cost / (1 - product.MinMarginThreshold), "Minimum margin violated");

    decimal changePct = Math.Abs(proposedPrice - previousPrice) / previousPrice;
    if (changePct > product.MaxPriceChangePercent)
        return GuardrailResult.Adjusted(
            previousPrice * (1 + Math.Sign(proposedPrice - previousPrice) * product.MaxPriceChangePercent),
            "Max price change exceeded");

    return GuardrailResult.Approved(proposedPrice);
}
```

## 7. ONNX inference (Infrastructure layer)

```csharp
public class OnnxDemandForecastService : IDemandForecastService, IDisposable
{
    private readonly InferenceSession _session;
    public OnnxDemandForecastService(string modelPath) => _session = new InferenceSession(modelPath);

    public float PredictDemand(float[] featureVector)
    {
        var inputTensor = new DenseTensor<float>(featureVector, new[] { 1, featureVector.Length });
        var inputs = new List<NamedOnnxValue> { NamedOnnxValue.CreateFromTensor("float_input", inputTensor) };
        using var results = _session.Run(inputs);
        return results.First().AsTensor<float>().First();
    }
    public void Dispose() => _session.Dispose();
}
```

`"float_input"` is skl2onnx's default input tensor name for a converted
sklearn regressor — use it exactly, it is not a placeholder.

Reference implementation for the whole Python-train → ONNX → .NET-infer
pattern: https://github.com/gnovack/sklearn-dotnet — read this before
implementing this layer.

## 8. Python training pipeline (`/ml/training`)

```python
import shap, joblib
from sklearn.ensemble import RandomForestRegressor
from skl2onnx import convert_sklearn
from skl2onnx.common.data_types import FloatTensorType

feature_names = ["price", "competitor_price", "seasonality", "stock_level", "category_encoded"]

# 1. train on Olist-derived dataset (70/30 temporal split, not random split)
model = RandomForestRegressor(...)
model.fit(X_train, y_train)
joblib.dump(model, "random_forest_demand_model.pkl")

# 2. SHAP — computed once here, stored as JSON alongside each recommendation,
#    never recomputed at request time by the .NET side
explainer = shap.TreeExplainer(model)
def compute_shap_for_product(feature_vector):
    values = explainer.shap_values(feature_vector.reshape(1, -1))
    return dict(zip(feature_names, values[0].tolist()))

# 3. export to ONNX — "float_input" name is required, must match C# side
initial_type = [("float_input", FloatTensorType([None, len(feature_names)]))]
onnx_model = convert_sklearn(model, initial_types=initial_type)
with open("demand_forecast_model.onnx", "wb") as f:
    f.write(onnx_model.SerializeToString())
```

Dataset: Brazilian E-Commerce Public Dataset (Olist, Kaggle). Competitor
prices and clickstream do not exist in any public dataset — generate them
synthetically (Faker/Bogus-equivalent in Python: `Faker` library) layered on
top of real Olist prices (±5–15% random deviation for competitors).

Report MAE, RMSE, MAPE, R² after training. Expect MAPE ~20–30% and R² ~0.7–0.8
on this limited dataset — that is a normal, defensible result for SKU-level
retail demand forecasting on one public dataset, not a bug to "fix" by
overfitting.

## 9. Dynamics 365 integration — build against a mock first

> **Update (owner decision, 2026-11-22):** a Dynamics 365 Commerce trial could not be obtained, so the ERP side is now behind a
> system-neutral `IErpClient` (was `IDynamicsClient`; `ErpPriceDto`, `ErpSyncException`, `MockErpClient`, config section `Erp`)
> with three implementations selected by `Erp:Mode`: `Mock`, `Odoo` (Odoo Community, free and self-hosted, JSON-2 API,
> products matched by internal reference = `ExternalId`, price = `list_price`; works end to end including writes) and
> `DynamicsRetail` (the client described below, unchanged, still without a write path). The Dynamics 365 integration remains
> the thesis's reference design; Odoo is what can actually be run and verified. Sync jobs, tables and the audit source keep their
> "Dynamics" names for now.
>
> **Update (owner decision, 2026-11-25):** prices imported from the ERP pass the guardrails too (§11.3, "whatever its origin"):
> one outside the rules is clamped, recorded with audit source `GuardrailSystem`, and the correction is queued in `PricePushes`
> in the same transaction to bring the ERP back within the rules (`DynamicsSyncRuns.Adjusted` / `AdjustmentDetails`). The app
> container selects the ERP with `ERP_MODE` / `ODOO_API_KEY` in `.env`.

Do **not** wire up a live Dynamics 365 tenant on day one. Build
`IDynamicsClient` with two implementations from the start:

1. `MockDynamicsClient` — returns realistic fake data matching the real
   contract shape, used for all local development and most of the demo.
2. `DynamicsRetailClient` — the real implementation (OAuth 2.0 client
   credentials flow + Retail Server API), wired in later once a
   Power Platform Developer Plan trial tenant is available.

```csharp
public async Task<string> GetAccessTokenAsync()
{
    var body = new Dictionary<string, string> {
        ["grant_type"] = "client_credentials",
        ["client_id"] = _options.ClientId,
        ["client_secret"] = _options.ClientSecret,
        ["resource"] = _options.ResourceUrl
    };
    var response = await _httpClient.PostAsync(
        $"https://login.microsoftonline.com/{_options.TenantId}/oauth2/token",
        new FormUrlEncodedContent(body));
    response.EnsureSuccessStatusCode();
    return (await response.Content.ReadFromJsonAsync<TokenResponse>())!.AccessToken;
}
```

Real endpoint: Retail Server API, method `GetActivePrices` for reads,
`CalculateSalesDocument` for writing recommended prices back. Official
sample repo for reference: https://github.com/microsoft/Dynamics365Commerce.Solutions

## 10. Scheduling + real-time notification

```csharp
// Hangfire job, registered once at startup:
// RecurringJob.AddOrUpdate<PriceRecalculationJob>("daily-price-recalculation", j => j.RunAsync(), Cron.Daily(3));
public class PriceRecalculationJob
{
    public async Task RunAsync()
    {
        var products = await _productRepository.GetActiveProductsAsync();
        int count = 0;
        foreach (var product in products)
        {
            var rec = await _pricingUseCase.GenerateRecommendationAsync(product);
            await _recommendationRepository.SaveAsync(rec);
            count++;
        }
        await _hubContext.Clients.All.SendAsync("RecalculationCompleted", count);
    }
}
```

Blazor component subscribes via `HubConnectionBuilder` to `/pricingHub` and
listens for `"RecalculationCompleted"` to refresh the recommendations list
without a page reload.

## 11. Functional requirements (acceptance criteria)

Implement as five vertical slices, in this order — each should be usable
end-to-end (with the mock Dynamics client) before starting the next:

1. **Generate recommendation** — scheduled job pulls product data → builds
   feature vector → calls `IDemandForecastService` → runs `OptimizePrice` →
   computes SHAP (read from pre-computed JSON, not live Python call) → saves
   with status `PendingReview`.
2. **Manager review** — dashboard lists pending recommendations (current /
   predicted / recommended price); clicking a row shows a SHAP bar chart;
   "Confirm" or manual price entry (validated against the allowed range
   client-side, re-validated server-side).
3. **Guardrails** — every price, whatever its origin, passes through
   `IPriceGuardrailService` before persistence; violations get
   auto-corrected and flagged `SystemAdjusted`.
4. **Dynamics 365 sync** — read product/price/sales data in; push confirmed
   prices out; on failure, keep serving from last-known-good data and log
   the sync error (don't throw up to the UI).
5. **Audit log** — every price change writes one immutable `AuditLog` row;
   expose a read-only history view per product.

## 12. Non-functional constraints

- Full catalog recalculation (~10k SKUs) should complete in a bounded time —
  design `OptimizePrice` calls to be parallelizable (`Parallel.ForEach` or
  a bounded `Task` pool) rather than a naive sequential loop over 10k
  products × ~10+ price points each.
- If the ONNX inference service throws, fall back to the last known good
  recommendation for that product rather than failing the whole batch job.
- `AuditLog` table: revoke UPDATE/DELETE at the database role level, not
  just at the application layer.
- Keep Domain/Application layers 100% unit-testable without a database or
  network — mock `IDemandForecastService`, `IDynamicsClient`, repositories.

## 13. What to build first (suggested order for Claude Code sessions)

1. Solution scaffold (Clean Architecture layout above) + `docker-compose.yml`
   (Postgres+TimescaleDB, app) + EF Core migrations for the schema in §4.
2. Domain entities + `Application` interfaces from §5 + unit tests for
   `CalculateElasticity` and `PriceGuardrailService.Validate` using known
   input/output pairs (no infra needed for these).
3. Python training pipeline (§8) against a downloaded/prepared Olist subset
   → produces `demand_forecast_model.onnx` + a sample SHAP JSON.
4. `OnnxDemandForecastService` (§7) + `OptimizePrice` wired together, tested
   against the exported model with a few known products.
5. EF Core repositories + `MockDynamicsClient` + the Hangfire job (§10).
6. Web API controllers exposing recommendations, confirm/override, audit
   history.
7. Blazor dashboard consuming the API + SignalR notification.
8. Swap in the real `DynamicsRetailClient` once a trial tenant exists.
9. Load-test the TimescaleDB hypertable query pattern described in the
   thesis (price-history-by-product-by-date-range) against a plain
   PostgreSQL table at 10k/100k/1M synthetic rows, and record actual numbers
   to replace the placeholder figures in the thesis.

## 14. Explicitly out of scope for v1

- Reinforcement-learning pricing, Bayesian pricing, or any TensorHouse model
  swap-in — Random Forest is the settled choice (thesis chapter 2); use
  TensorHouse notebooks only as a cross-check for the elasticity/optimization
  math (`ikatsov/tensor-house`, `demand-forecasting/price-regression-elasticity.ipynb`
  and `pricing/price-optimization-multiple-products.ipynb`), not as a model
  source.
- AI Builder, Canvas Apps, or any low-code Power Platform component as a
  replacement for custom code.
- Multi-tenant support, i18n (the UI is English only; it was Ukrainian until 2026-12-14, owner decision), mobile apps.
