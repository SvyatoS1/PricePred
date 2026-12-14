# PricePred — Dynamic Pricing Information System

Decision-support system for e-commerce pricing managers: Random Forest demand forecast → price-grid search →
elasticity → SHAP explanation → guardrails → manager review → optional push to an ERP (Odoo, Dynamics 365 Commerce).
Full specification: [CLAUDE.md](CLAUDE.md).

## Layout

| Path | Purpose |
|---|---|
| `src/Domain` | Entities, enums, value objects. No dependencies. |
| `src/Application` | Optimizer, guardrails, feature builder, interfaces. Depends only on Domain. |
| `src/Infrastructure` | EF Core + Npgsql, ONNX inference, Hangfire jobs, ERP clients behind `IErpClient` (mock, Odoo, Dynamics 365 Retail Server). |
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
curl -Method Post http://localhost:5000/dev/recalculate   # Development only, no sign-in needed
```

`--seed` also creates `admin@pricepred.local` and `manager@pricepred.local`. The password comes from
`PRICEPRED_SEED_PASSWORD`; if unset, a random one is generated and printed once.

Olist has no product names, so the training pipeline invents readable ones (`pricepred_ml/product_names.py`: a fictional
brand, a kind of product that suits the price within its category, and a variant; stable per product, unique in the catalog).
A database or Odoo seeded earlier, when products were called "Product 7c68e729", gets the names with
`python docker/apply_product_names.py` (placeholders only; `--force` replaces every name; `--skip-odoo` leaves Odoo alone).
Only names change: prices, rules and history are untouched.

Forgot a password? Administrators reset other users' passwords in the app. For your own, when you can no longer sign in:

```powershell
dotnet run --project src/Web -- --reset-password admin@pricepred.local   # prints a new temporary password, then exits
docker compose run --rm app --reset-password admin@pricepred.local       # the same in Docker
```

### Dashboard (Blazor Server, English UI)

Open `http://localhost:5000/` (or `:8080` in Docker) and sign in with a seeded user. The review queue lists recommendations
awaiting a decision (current / recommended price, change, status, and a badge when the pricing policy limited the model).
Selecting a row shows the product, the allowed price range, a SHAP bar chart (blue raises predicted demand, red lowers it;
hover or focus a bar for its value, or switch to the table view), a banner when the policy — not the model — decided the
price, and two actions: **confirm** the recommended price, or enter **your own price** (validated in the browser against the
allowed range and re-validated by the server, which rejects a price that breaks the product's rules and never changes it
silently). `/products/{id}/history` shows the read-only audit log and every recommendation ever made, including superseded
ones. The queue refreshes by itself when the nightly recalculation finishes (in-process event; external clients get the
same event from the authenticated `/pricingHub` SignalR hub).

Administrators also get two screens. `/admin/products` is the whole catalog: select a product to change its cost, price range,
minimum margin, maximum change or active state, with a live preview of the price corridor those rules allow. Rules that
contradict each other at the current price are explained and need an explicit tick. `/admin/users` adds users, changes roles,
deactivates, unlocks and resets passwords. New and reset passwords are generated and shown once; people replace them on
`/account/password`. Every rule change is recorded (who, when, old and new values) and shown on the product's history page.

Real-browser checks (Edge via Playwright, against a running seeded app) live in `ml/training/experiments/e2e_dashboard.py` and
`e2e_admin.py`; they are not part of `dotnet test`, and `e2e_admin.py` changes data, so point it at a scratch database.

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
| GET | `/api/products/{id}/pushes` | The product's decided prices sent (or waiting to be sent) to the ERP, newest first |
| GET | `/api/dynamics/status` | Sync state: last (successful) price import, undelivered / failed pushes, latest errors |
| POST | `/api/dynamics/pushes/retry-failed` | Put permanently failed pushes back in the delivery queue |
| GET | `/api/products/{id}/rule-changes` | Who changed the product's pricing rules and how, newest first |
| POST | `/api/auth/password` | `{ "currentPassword", "newPassword" }` change your own password; other sessions end |

Administrators only:

| Method | Route | Purpose |
|---|---|---|
| GET | `/api/admin/products` | The catalog, inactive products included: `search`, `category`, `activity`, `page`, `pageSize` |
| PUT | `/api/admin/products/{id}/rules` | Replace the rules: `expectedRulesVersion` is a concurrency check (`409`); invalid or contradictory rules get `422` (`confirmInfeasible` overrides the latter) |
| GET · POST | `/api/admin/users` | List users · `{ "email", "role" }` add one; the temporary password is returned once |
| PUT | `/api/admin/users/{id}/role` · `/active` | `{ "role" }` · `{ "isActive" }`; `409` for your own account or the last active administrator |
| POST | `/api/admin/users/{id}/reset-password` · `/unlock` | New temporary password, returned once · clear a lockout |
| POST | `/api/admin/jobs/{recalculate\|dynamics-import\|dynamics-push}` | Run a background job now |

Confirm takes an optional body `{ "recommendationId": "…" }`. It is only a concurrency check ("this is the one I am
looking at"): the server always confirms whatever is currently pending for the product, answers `409` if the id no longer
matches (a newer run superseded it) and `404` if nothing is pending. A confirmation applies the price, records the
decision and appends one `AuditLog` row in a single transaction.

**Recommendation lifecycle:** `PendingReview` / `SystemAdjusted` (awaiting review; at most one per product, enforced by a
unique index) → `Confirmed` / `ManuallyAdjusted` (decided) or `Superseded` (replaced by a newer run before anyone decided).
Nothing is ever deleted. Each recommendation carries `isConstraintBinding` / `constraintBound` and an `explanation`
document: `{ "shap": {…}, "constraint": { "isBinding", "bound": "upper"|"lower"|null, "lowerBound", "upperBound" } }`.
When `isBinding` is true the model would have preferred to go further and the pricing policy limited it.

**Roles.** `PricingManager` reviews, confirms and overrides prices. `Administrator` can do the same, manages product rules and
users, and runs operations: the background-jobs dashboard at `/hangfire` (history, "trigger now" for the recalculation and the
Dynamics jobs). An administrator cannot demote, deactivate or reset their own account, and the last active administrator
cannot be removed, even if two administrators act at the same moment.

**Operational notes**
- Every endpoint requires a signed-in user unless it explicitly allows anonymous access (authorization fallback policy).
  The only public ones are the login page and API, logout, `/health`, `/Error` and Blazor's client script; a test pins that list.
- Login is limited to `Auth:LoginAttemptsPerMinute` (default 10) attempts per client address on `/login` and `/api/auth/login`
  (`429` beyond that). Independently, an account is locked for `Auth:LockoutDuration` (default 15 min) after
  `Auth:MaxFailedLogins` (default 5) wrong passwords in a row; while locked even the right password is refused (`429` with
  `Retry-After` from the API, a message with the unlock time on the login page).
- Behind a TLS-terminating reverse proxy, list it in `ReverseProxy:KnownProxies` (addresses) or `ReverseProxy:KnownNetworks`
  (CIDR, e.g. the Docker network): only then are `X-Forwarded-For`/`-Proto` believed, so the per-address limit sees real
  clients and the app knows the request was HTTPS. Outside Development responses over HTTPS carry HSTS.
- The auth cookie is `Secure` outside Development: serve the app over HTTPS (or `localhost`), otherwise browsers will not send it back.
- The Data Protection key ring (cookie, antiforgery, prerender state) is persisted to `DataProtection:KeysPath` (`/keys`, a
  named volume, in Docker). Without it a container re-create invalidates every session.
- Every request checks its session against the `Users` table, and open dashboards re-check every minute: deactivating a user,
  changing their role or resetting their password ends their sessions right away, not when the 8-hour cookie expires.
- A price decision re-checks the product's price and rules version under a row lock, so a rule change or price import between the
  guardrail check and the save refuses the decision (`409`) instead of letting it through on outdated rules.
- Times are shown in the managers' time zone (`Europe/Kyiv`) regardless of the server's zone (falls back to the server zone if the
  container has no tz data).

The recurring job `daily-price-recalculation` runs at 03:00 UTC (`Pricing:RecalculationHourUtc`). In Docker the model
directory is mounted read-only at `/models`.

### ERP price sync (Odoo, Dynamics 365)

The ERP being slow or down never becomes an error of the dashboard or the API: decisions are saved, the system keeps
working with the last known prices, and the dashboard's sync strip says what is late and why. The ERP is reached through
one interface, `IErpClient`, with three implementations selected by `Erp:Mode`.

- **Prices out (outbox):** a confirmed or manual price of a product linked to the ERP (`ExternalId`) is written to
  `PricePushes` in the same transaction as the decision, then delivered by `DynamicsPushJob` (right after the decision and
  every minute). Temporary failures retry with backoff (1, 2, 4 … minutes, at most `Erp:MaxRetryDelay`); permanent ones
  are parked as `Failed` until someone retries them. A newer decision supersedes an undelivered older price, so an old price
  is never sent after a new one (at most one undelivered push per product, enforced by a unique index).
- **Prices in (import):** `DynamicsPriceImportJob` (`Erp:ImportCron`, default half past every hour, and right before
  the nightly recalculation) reads the active prices and applies changed ones with an audit row of source `Dynamics`
  (shown as "ERP"). **Guardrails apply here too**, like to every price: an ERP price outside the product's rules (margin
  floor, max change, price range) is clamped into the allowed interval, applied with an audit row of source
  `GuardrailSystem`, and the corrected price is queued in `PricePushes` in the same transaction and sent back to the ERP, so
  the shop does not keep selling at a forbidden price. The run counts these (`DynamicsSyncRuns.Adjusted`, with examples in
  `AdjustmentDetails`), the dashboard's sync strip shows them, and the job logs them as a warning. The guardrails are
  checked against the product's rules version, so a rule change in between makes the import skip the product until the next
  run. It never overwrites a newer local decision: not while its push is undelivered, and not for
  `Erp:PushSettleWindow` (default 2 h) after delivery, because some systems (Commerce channels) show a price change only
  after distribution jobs run. A decision checks the product's price under a row lock, so an import in between cannot slip a
  price past the guardrails. *(The job, table and audit-source names still say "Dynamics" from before the client became
  system-neutral; renaming them needs a migration and is left for later.)*
- **`Erp:Mode` = `Mock`** (default): an in-memory ERP that starts from the catalog's prices.
- **`Erp:Mode` = `Odoo`:** Odoo Community (free, self-hosted) or Online, through the External JSON-2 API (Odoo 19+).
  Products are matched by their *internal reference* (`default_code`) = `Product.ExternalId`; the price is the product's
  sales price (`list_price`). A reference shared by several Odoo products is never guessed: reads leave it out, pushes fail
  permanently. Settings: `Erp:Odoo:BaseUrl`, `Erp:Odoo:Database`, and the key in `Erp__Odoo__ApiKey` (environment variable).
- **`Erp:Mode` = `DynamicsRetail`:** Dynamics 365 Commerce Scale Unit, application identity (`Erp:DynamicsRetail:*`, validated
  at startup). Reads use the documented `GetActivePrices` API; **writing prices is not implemented** (Retail Server has no
  price write operation; `CalculateSalesDocument` only calculates), so pushes fail visibly as permanent errors.
- **Demo controls (Development only, mock mode):** `POST /dev/dynamics/outage?enabled=true|false` makes the mock unreachable;
  `POST /dev/dynamics/price?externalId=…&price=…` changes a price "in the ERP"; `POST /dev/dynamics/import` runs an import now.

#### Try it against a local Odoo

```powershell
# Set ODOO_DB_PASSWORD in .env (it has a local-only default, but set it). Odoo has its own PostgreSQL service; both sit
# behind the "erp" profile, so a plain "docker compose up" neither starts nor needs them.
docker compose --profile erp up -d odoo-db
docker compose --profile erp run --rm odoo odoo -d pricepred_erp -i sale_management --without-demo=all --stop-after-init --no-http   # once, ~2 min
docker compose --profile erp up -d odoo                  # http://localhost:8069 (login admin / admin: change it)
$env:ODOO_API_KEY = (sh docker/odoo/create_api_key.sh)   # shown once; stop odoo first if it complains
python docker/odoo/seed_odoo.py                          # the catalog becomes Odoo products (reference = ExternalId)

# Either the app container: put ERP_MODE=Odoo and ODOO_API_KEY=<key> in .env, then
docker compose --profile erp up -d --build             # the app reaches Odoo as http://odoo:8069 (ODOO_APP_URL overrides)

# ...or the app on the host:
$env:Erp__Mode = "Odoo"; $env:Erp__Odoo__BaseUrl = "http://localhost:8069"; $env:Erp__Odoo__Database = "pricepred_erp"
$env:Erp__Odoo__ApiKey = $env:ODOO_API_KEY
dotnet run --project src/Web
```

With `ERP_MODE=Odoo` and no `ODOO_API_KEY` the app container refuses to start and names the missing setting. Without
`ERP_MODE` it runs against the built-in mock, as before.

A price changed in Odoo (Sales > Products) arrives with the next import; a price confirmed in the dashboard is written to
the product's sales price within a minute. The API key acts as the Odoo user who created it; for anything beyond local
use, create a dedicated integration user that can only read and edit products.

### Competitor prices

`CompetitorPriceScraperJob` (`CompetitorPrices:Cron`, default every 12 hours) stores competitor prices in the `CompetitorPrices`
hypertable, where the next recalculation reads them. Implausible observations (more than 50% from our price, bad names) are dropped.
`CompetitorPrices:Mode` selects the source:

- `Simulated` (default): 2-4 competitors per product with a persistent ±5-15% gap to our price, like the training data. Names say
  they are simulated.
- `Web`: reads the schema.org Product offer (JSON-LD, via AngleSharp) from product pages listed per shop in `CompetitorPrices:Shops`
  (our `ExternalId` → the shop's URL, matched by people). It sends an honest user agent, obeys robots.txt and Crawl-delay, waits
  `RequestDelay` (at least 1 s) between requests, and leaves a shop alone for the run after a 403 or 429 or a hidden robots.txt.
  List only shops whose terms allow automated collection, or that agreed in writing: Rozetka and Comfy block automated clients, and
  Prom.ua, Hotline and Epicentr forbid automated collection in their terms (checked 2026-11-04).
- `Off`: the recurring job is removed.

## Continuous integration

`.github/workflows/ci.yml` runs on pushes to `develop`, `main` and `feature/**`, and on pull requests: the .NET build (warnings are errors) and
every .NET test including the Testcontainers integration tests, the Python pipeline tests (synthetic data, no Olist needed),
and the Docker image build.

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

The feature order (`price, competitor_price, seasonality, stock_level, category_encoded, historical_avg_price,
historical_avg_demand, demand_lag1, demand_lag2, demand_lag3, demand_mean6, months_since_first_sale, active_share3,
demand_last_7_days`; schema v4, 14 features) is defined in
`ml/training/pricepred_ml/config.py` **and** `src/Application/Pricing/FeatureVector.cs`; a pytest checks they match. Changing it
requires retraining, which bumps `ModelVersion`. The past-sales features are computed twice, by `add_lag_features` for training and
`ProductSignalsProvider` for inference, and both are tested against the same known values. `demand_last_7_days` is the units sold in
the 7 days before the month starts (`data_prep.recent_units`), from the real Olist order dates; on the same forest it lowers test MAE
from 2.186 to 2.158 (R² 0.357 → 0.367, better in 5 of 5 seeds).

**How a price is chosen.** The forest forecasts how much a product will sell at its current price. It is not asked what happens at
other prices, because it learned "price" from comparing products with each other. That comes from an **elasticity measured per
category** from each product's own price changes (`pricepred_ml/elasticity.py`, training months only, shipped in `model_meta.json`):
`d(p) = d(p0) * (p/p0)^e`. The optimizer then takes the most profitable price within the corridor, capped so that expected units
fall by at most `Pricing:MaxVolumeLoss` (default 5%; 1 switches it off). That cap is a business rule, not a finding about demand.
It only shapes the recommendation: a manager may enter a higher price, and the guardrails still check every price.

**Emergency deficit.** An administrator can flag a product as an emergency deficit (for example, its warehouse was destroyed) on
the product's rules screen; the change is versioned and kept in the rule history like any other rule. While flagged, the allowed
single-step change doubles, the ceiling becomes `MaxPrice × EmergencyCeilingMultiplier` (default 1.5, between 1 and 3), and the
volume cap is off, so the optimizer may raise the price to slow panic buying. The margin floor and `MinPrice` stay, every price is
still checked, and the recommendation records that the flag was on. This is a business rule only: the model is not trained on
invented deficits, because it would then just learn the rule written into the data.
Because the forecast only scales the curve, the price depends on cost, elasticity and limits, while the forecast decides expected
volume. The SHAP chart explains that forecast. `experiments/model_improvement.py` and `experiments/learning_curve.py` hold the
evidence on Olist; `experiments/dunnhumby_method_check.py` repeats the method on data with real price changes.

The forest is trained with **monotonic constraints** (`MONOTONIC_CONSTRAINTS` in `config.py`): predicted demand may never
rise when the product's own price rises, nor fall when a competitor's price rises. This is a training-time restriction only
(the ONNX graph and the C# side are unchanged; a test proves the property survives the export). Training also reports a
"price response" diagnostic (where the profit-maximizing price lands inside a ±10% band) next to MAE/RMSE/R².
Evidence for the choice: `ml/training/experiments/monotonic_price.py`.
