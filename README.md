# PricePred — Dynamic Pricing Information System

Decision-support system for e-commerce pricing managers: Random Forest demand forecast → price-grid search →
elasticity → SHAP explanation → guardrails → manager review → optional push to Dynamics 365 Commerce.
Full specification: [CLAUDE.md](CLAUDE.md).

## Layout

| Path | Purpose |
|---|---|
| `src/Domain` | Entities, enums, value objects. No dependencies. |
| `src/Application` | Optimizer, guardrails, feature builder, interfaces. Depends only on Domain. |
| `src/Infrastructure` | EF Core + Npgsql, ONNX inference, (later) Hangfire jobs and Dynamics client. |
| `src/Web` | ASP.NET Core API, Blazor Server dashboard, SignalR hub (`/pricingHub`). |
| `ml/training` | Offline Python pipeline: Olist → features → RF → ONNX + SHAP. |
| `ml/models` | Training output consumed by the app (`demand_forecast_model.onnx`, `model_meta.json`, …). |
| `tests/` | xUnit: Domain, Application, Infrastructure integration. |

## Run it

```powershell
copy .env.example .env            # then set the two passwords
docker compose up -d --build      # TimescaleDB (host port 5433) + app on http://localhost:8080
dotnet test                       # all .NET tests
```

Local development without the app container: `docker compose up -d db`, then
`dotnet run --project src/Web` (Development settings point at `localhost:5433` and apply migrations on startup).

Migrations run as the DB owner in a separate one-shot `migrate` service (`web --migrate`); the `app` container only
ever gets the least-privilege role `pricepred_app`: no UPDATE/DELETE on `AuditLog`, no write access to migration
history, no CREATE on the database. A trigger additionally blocks `AuditLog` mutation for every role. The database
port is published on 127.0.0.1 only.

### Seed demo data and run a recalculation

```powershell
docker compose up -d db
$env:ASPNETCORE_ENVIRONMENT = "Development"
dotnet run --project src/Web -- --seed          # loads ml/data/processed (shifts dates to be recent), then exits
dotnet run --project src/Web                    # http://localhost:5000
curl -Method Post http://localhost:5000/dev/recalculate   # Development only; dashboard at /hangfire
```

`--seed` also creates `admin@pricepred.local` and `manager@pricepred.local`. The password comes from
`PRICEPRED_SEED_PASSWORD`; if unset, a random one is generated and printed once.

### Dashboard (Blazor Server, Ukrainian UI)

Open `http://localhost:5000/` (or `:8080` in Docker) and sign in with a seeded user. The review queue lists recommendations
awaiting a decision (current / recommended price, change, status, and a badge when the pricing policy limited the model).
Selecting a row shows the product, the allowed price range, a SHAP bar chart (blue raises predicted demand, red lowers it;
hover or focus a bar for its value, or switch to the table view), a banner when the policy — not the model — decided the
price, and two actions: **confirm** the recommended price, or enter **your own price** (validated in the browser against the
allowed range and re-validated by the server, which rejects a price that breaks the product's rules and never changes it
silently). `/products/{id}/history` shows the read-only audit log and every recommendation ever made, including superseded
ones. The queue refreshes by itself when the nightly recalculation finishes (in-process event; external clients get the
same event from the authenticated `/pricingHub` SignalR hub).

A real-browser check of all of this (Edge via Playwright, against a running seeded app) lives in
`ml/training/experiments/e2e_dashboard.py`; it is not part of `dotnet test`.

### API (cookie authentication; roles `PricingManager` and `Administrator`)

| Method | Route | Purpose |
|---|---|---|
| POST | `/api/auth/login` · `/api/auth/logout` | `{ "email", "password" }` → `HttpOnly`, `SameSite=Strict` cookie |
| GET | `/api/products/{id}/recommendation` | The current recommendation (awaiting review); `404` if none |
| GET | `/api/products/{id}/recommendations` | Full history, newest first, including `Superseded` and decided ones |
| POST | `/api/products/{id}/recommendation/confirm` | Confirm the product's **current** recommendation |
| POST | `/api/products/{id}/recommendation/override` | `{ "price", "recommendationId"? }` manual price; `422` + allowed range if it breaks the rules |
| GET | `/api/products/{id}` | Product, rules and the price range allowed right now |
| GET | `/api/products/{id}/audit` | Read-only price-change history (newest first) |
| GET | `/api/recommendations/pending` | The review queue: `search`, `category`, `bindingOnly`, `sort`, `page`, `pageSize` |

Confirm takes an optional body `{ "recommendationId": "…" }`. It is only a concurrency check ("this is the one I am
looking at"): the server always confirms whatever is currently pending for the product, answers `409` if the id no longer
matches (a newer run superseded it) and `404` if nothing is pending. A confirmation applies the price, records the
decision and appends one `AuditLog` row in a single transaction.

**Recommendation lifecycle:** `PendingReview` / `SystemAdjusted` (awaiting review; at most one per product, enforced by a
unique index) → `Confirmed` / `ManuallyAdjusted` (decided) or `Superseded` (replaced by a newer run before anyone decided).
Nothing is ever deleted. Each recommendation carries `isConstraintBinding` / `constraintBound` and an `explanation`
document: `{ "shap": {…}, "constraint": { "isBinding", "bound": "upper"|"lower"|null, "lowerBound", "upperBound" } }`.
When `isBinding` is true the model would have preferred to go further and the pricing policy limited it.

**Operational notes**
- Login is limited to `Auth:LoginAttemptsPerMinute` (default 10) attempts per client address on `/login` and `/api/auth/login`
  (`429` beyond that). Behind a reverse proxy, forward the real client IP (forwarded headers), or every user shares one limit.
- The auth cookie is `Secure` outside Development: serve the app over HTTPS (or `localhost`), otherwise browsers will not send it back.
- The Data Protection key ring (cookie, antiforgery, prerender state) is persisted to `DataProtection:KeysPath` (`/keys`, a
  named volume, in Docker). Without it a container re-create invalidates every session.
- Open dashboards are re-validated against the `Users` table every 5 minutes: a removed or demoted user is signed out.
- Times are shown in Ukrainian time (`Europe/Kyiv`) regardless of the server's zone (falls back to the server zone if the
  container has no tz data).

The recurring job `daily-price-recalculation` runs at 03:00 UTC (`Pricing:RecalculationHourUtc`). In Docker the model
directory is mounted read-only at `/models`. `Dynamics:Mode` is `Mock` until the real Retail Server client exists.

## Train the model

```powershell
py -3.12 -m venv ml/.venv
ml\.venv\Scripts\python -m pip install -r ml/training/requirements.txt
cd ml/training
..\.venv\Scripts\python -m pricepred_ml.train   # ~2 min; writes ml/models and ml/data/processed
..\.venv\Scripts\python -m pytest tests
```

### Dataset

The Olist CSVs are not committed. Download them with the Kaggle CLI (needs `~/.kaggle/kaggle.json`):

```sh
# ml/data/download.sh   (run from ml/data)
kaggle datasets download -d olistbr/brazilian-ecommerce -p ./raw --unzip
```

The pipeline looks for the CSVs in `PRICEPRED_OLIST_DIR`, then `data/`, then `ml/data/raw/`; all three are git-ignored.

The feature order (`price, competitor_price, seasonality, stock_level, category_encoded`) is defined in
`ml/training/pricepred_ml/config.py` **and** `src/Application/Pricing/FeatureVector.cs`; a pytest checks they match.
Changing it requires retraining, which bumps `ModelVersion`.
