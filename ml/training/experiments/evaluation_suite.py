"""
Full evaluation: configurations A / B / C of the Random Forest against three baselines, repeated over independent seeds,
with ONE shared procedure and ONE shared temporal split.

  A  RF, 5 features (price, competitor_price, seasonality, stock_level, category_encoded)
  B  RF, 7 features (A + historical_avg_price + historical_avg_demand)
  C  RF, 7 features + monotonic constraints (price decreasing, competitor_price increasing)   <- the production model
  Baselines: naive forecast (last month; and the 3-month mean), linear regression, gradient boosting (7 features each)

What changes between runs ("independent runs"): the seed that drives (1) the synthetic layer (competitor prices, simulated
stock, product costs) and (2) every model's own randomness. What never changes: the real Olist panel, the cutoff
(first 70% of calendar months train, the rest test), and the test rows. Within a run every model sees the identical
synthetic features, so differences between models are paired.

Metrics on the test months: MAE, RMSE, R2, MAPE (over months with demand > 0; undefined at zero) and the share of
recommendations that land exactly on an edge of the feasible price corridor. The latter replicates the C# optimizer
(PriceGuardrailService.ComputeFeasibleBounds + a 1.00-step grid that always includes both ends and the current price)
for every product's latest month; it is not defined for the naive forecasts (they have no price response).

    cd ml/training && ../.venv/Scripts/python -u experiments/evaluation_suite.py [n_seeds]
"""
from __future__ import annotations

import json
import math
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

import numpy as np
import pandas as pd
from sklearn.compose import ColumnTransformer
from sklearn.ensemble import HistGradientBoostingRegressor, RandomForestRegressor
from sklearn.linear_model import LinearRegression
from sklearn.pipeline import make_pipeline
from sklearn.preprocessing import OneHotEncoder, StandardScaler

from pricepred_ml import config, data_prep, evaluate, features, synthetic
from pricepred_ml.train import RF_PARAMS, monotonic_cst

HERE = Path(__file__).parent
FEATS5 = config.FEATURE_NAMES[:5]
FEATS7 = config.FEATURE_NAMES
NUMERIC7 = [f for f in FEATS7 if f != "category_encoded"]
STEP, MIN_MARGIN, MAX_CHANGE = 1.00, 0.15, 0.10

MODELS = [  # (key, display name, feature set label)
    ("A", "RF A - 5 features", "5"),
    ("B", "RF B - 7 features", "7"),
    ("C", "RF C - 7 features + monotonic", "7"),
    ("GB", "Gradient boosting", "7"),
    ("LR", "Linear regression", "7"),
    ("NAIVE_LAST", "Naive: last month", "-"),
    ("NAIVE_MEAN3", "Naive: 3-month mean", "-"),
]


def log(msg: str) -> None:
    print(msg, flush=True)


# ----------------------------------------------------------------------------- models
def random_forest(seed: int, constrained: bool) -> RandomForestRegressor:
    """Same hyperparameters as production (RF_PARAMS); only the seed and the monotonic constraints differ per configuration."""
    return RandomForestRegressor(**{**RF_PARAMS, "random_state": seed, "monotonic_cst": monotonic_cst() if constrained else None})


def gradient_boosting(seed: int) -> HistGradientBoostingRegressor:
    # fixed a priori, not tuned on the test set
    return HistGradientBoostingRegressor(max_iter=300, learning_rate=0.05, max_leaf_nodes=31, min_samples_leaf=20,
                                         l2_regularization=1.0, random_state=seed)


def linear_regression():
    # a linear model cannot use an arbitrary integer category code: one-hot it (same information, usable form)
    pre = ColumnTransformer([
        ("num", StandardScaler(), NUMERIC7),
        ("cat", OneHotEncoder(handle_unknown="ignore"), ["category_encoded"]),
    ])
    return make_pipeline(pre, LinearRegression())


# ----------------------------------------------------------------------------- price optimisation (mirror of the C# code)
def ceil_cents(x: float) -> float:
    return math.ceil(round(x * 100, 6)) / 100


def floor_cents(x: float) -> float:
    return math.floor(round(x * 100, 6)) / 100


def grid_for(price: float, cost: float, min_price: float, max_price: float) -> np.ndarray:
    margin_floor = cost / (1 - MIN_MARGIN)
    lower = ceil_cents(max(margin_floor, price * (1 - MAX_CHANGE), min_price))
    upper = floor_cents(min(price * (1 + MAX_CHANGE), max_price))
    if lower > upper:                                  # rules contradict each other: single fallback point (margin floor wins)
        return np.array([ceil_cents(margin_floor)])
    points = {round(lower, 4), round(upper, 4)}
    p = lower + STEP
    while p < upper:
        points.add(round(p, 4))
        p += STEP
    if lower <= price <= upper:
        points.add(round(price, 4))                    # the current price is always on the grid (exact elasticity base)
    return np.array(sorted(points))


def boundary_share(predict, base: pd.DataFrame, catalog: pd.DataFrame, feature_names: list[str]) -> dict[str, float]:
    """Share of products whose profit-maximising grid price is the lower or upper edge of the feasible corridor."""
    grids, rows, meta = [], [], []
    for pid, row in base.iterrows():
        c = catalog.loc[pid]
        g = grid_for(float(c["current_price"]), float(c["cost"]), float(c["min_price"]), float(c["max_price"]))
        feats = np.repeat(row[feature_names].to_numpy(dtype=np.float32)[None, :], len(g), axis=0)
        feats[:, feature_names.index("price")] = g
        grids.append(g)
        rows.append(feats)
        meta.append((float(c["cost"]), len(g)))
    demand = np.clip(predict(np.vstack(rows)), 0, None)
    upper_edge = lower_edge = interior = 0
    start = 0
    for g, (cost, n) in zip(grids, meta):
        d = demand[start:start + n]
        start += n
        best = int(np.argmax((g - cost) * d))          # first maximum wins, like the C# strict ">"
        if n == 1 or best == n - 1:
            upper_edge += 1 if n > 1 else 0
            lower_edge += 1 if n == 1 else 0
        elif best == 0:
            lower_edge += 1
        else:
            interior += 1
    total = len(grids)
    return {"boundary_pct": 100 * (upper_edge + lower_edge) / total, "upper_pct": 100 * upper_edge / total,
            "lower_pct": 100 * lower_edge / total, "interior_pct": 100 * interior / total}


# ----------------------------------------------------------------------------- one independent run
def run_seed(panel: pd.DataFrame, seed: int) -> dict[str, dict[str, float]]:
    table, extras = features.build_feature_table(panel, np.random.default_rng(seed))
    table = table.sort_values(["product_id", "period"]).reset_index(drop=True)
    train = (table["period"] < extras["cutoff"]).to_numpy()
    test = ~train
    y = table[config.TARGET].to_numpy()
    y_train, y_test = y[train], y[test]

    # naive forecasts need no training: previous month's demand / the trailing 3-month mean (already a feature)
    last_month = table.groupby("product_id")[config.TARGET].shift(1)
    naive_last = last_month.fillna(y_train.mean()).to_numpy()
    naive_mean3 = table["historical_avg_demand"].to_numpy()

    catalog = synthetic.generate_product_catalog(panel, np.random.default_rng(seed + 1000)).set_index("external_id")
    latest = table.sort_values("period").groupby("product_id").tail(1).set_index("product_id")
    latest_in_test = latest[latest["period"] >= extras["cutoff"]]
    base = latest_in_test.loc[latest_in_test.index.intersection(catalog.index)]

    X5, X7 = table[FEATS5].to_numpy(dtype=np.float32), table[FEATS7].to_numpy(dtype=np.float32)
    out: dict[str, dict[str, float]] = {}

    def record(key: str, pred_test: np.ndarray, predict=None, feature_names=None) -> None:
        metrics = evaluate.regression_report(y_test, np.clip(pred_test, 0, None))
        row = {k: metrics[k] for k in ("mae", "rmse", "r2", "mape_pct_nonzero")}
        if predict is not None:
            row.update(boundary_share(predict, base, catalog, feature_names))
        out[key] = row

    # A, B, C: Random Forests
    for key, X, names, constrained in (("A", X5, FEATS5, False), ("B", X7, FEATS7, False), ("C", X7, FEATS7, True)):
        model = random_forest(seed, constrained).fit(X[train], y_train)
        record(key, model.predict(X[test]), model.predict, names)

    gb = gradient_boosting(seed).fit(X7[train], y_train)
    record("GB", gb.predict(X7[test]), gb.predict, FEATS7)

    lr = linear_regression().fit(table.loc[train, FEATS7], y_train)
    record("LR", lr.predict(table.loc[test, FEATS7]),
           lambda m: lr.predict(pd.DataFrame(m, columns=FEATS7)), FEATS7)

    record("NAIVE_LAST", naive_last[test])
    record("NAIVE_MEAN3", naive_mean3[test])
    out["_split"] = {"n_train": int(train.sum()), "n_test": int(test.sum()), "n_products_scored": int(len(base))}
    return out


# ----------------------------------------------------------------------------- reporting
def mean_std(values: list[float]) -> tuple[float, float]:
    arr = np.asarray(values, dtype=float)
    return float(arr.mean()), float(arr.std(ddof=1)) if len(arr) > 1 else 0.0


def fmt(values: list[float] | None, digits: int) -> str:
    if not values:
        return "n/a"
    m, s = mean_std(values)
    return f"{m:.{digits}f} ± {s:.{digits}f}"


def markdown_table(runs: list[dict]) -> str:
    n = len(runs)
    lines = [
        f"Test set: {runs[0]['_split']['n_test']} product-months (temporal split at {config.TRAIN_FRACTION:.0%} of calendar months), "
        f"{n} independent runs, mean ± sample std.",
        "",
        "| Model | Features | MAE ↓ | RMSE ↓ | R² ↑ | MAPE % ↓ (demand>0) | At corridor edge % |",
        "|---|:-:|---:|---:|---:|---:|---:|",
    ]
    for key, name, feats in MODELS:
        col = lambda metric: [r[key][metric] for r in runs if metric in r[key]]  # noqa: E731
        lines.append(
            f"| {name} | {feats} | {fmt(col('mae'), 3)} | {fmt(col('rmse'), 3)} | {fmt(col('r2'), 3)} | "
            f"{fmt(col('mape_pct_nonzero'), 1)} | {fmt(col('boundary_pct'), 1)} |")
    return "\n".join(lines)


def paired_table(runs: list[dict]) -> str:
    pairs = [("B", "A", "7 features vs 5 features"), ("C", "B", "monotonic constraints vs none"),
             ("C", "GB", "production RF vs gradient boosting"), ("C", "NAIVE_MEAN3", "production RF vs 3-month-mean naive")]
    lines = ["| Paired difference (first − second) | ΔMAE | ΔRMSE | ΔR² | wins (lower MAE) |", "|---|---:|---:|---:|---:|"]
    for a, b, label in pairs:
        d = {m: [r[a][m] - r[b][m] for r in runs] for m in ("mae", "rmse", "r2")}
        wins = sum(r[a]["mae"] < r[b]["mae"] for r in runs)
        lines.append(f"| {a} − {b}: {label} | {fmt(d['mae'], 3)} | {fmt(d['rmse'], 3)} | {fmt(d['r2'], 3)} | {wins}/{len(runs)} |")
    return "\n".join(lines)


def main() -> None:
    n_seeds = int(sys.argv[1]) if len(sys.argv) > 1 else 10
    seeds = list(range(1, n_seeds + 1))
    panel = data_prep.build_monthly_panel(data_prep.load_olist_sales())
    log(f"panel: {panel['product_id'].nunique()} SKUs, {len(panel)} product-months; seeds {seeds}")

    runs = []
    for seed in seeds:
        t = time.time()
        runs.append(run_seed(panel, seed))
        line = "  ".join(f"{k}:{runs[-1][k]['mae']:.3f}" for k, *_ in MODELS)
        log(f"seed {seed:2d} ({time.time() - t:4.0f}s)  MAE  {line}")
        (HERE / "evaluation_results.json").write_text(json.dumps({"seeds": seeds[:len(runs)], "runs": runs}, indent=2), encoding="utf-8")

    table, paired = markdown_table(runs), paired_table(runs)
    (HERE / "evaluation_table.md").write_text(table + "\n\n" + paired + "\n", encoding="utf-8")
    log("\n" + table + "\n\n" + paired)


if __name__ == "__main__":
    main()
