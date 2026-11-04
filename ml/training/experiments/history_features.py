"""
Experiment: do historical_avg_price / historical_avg_demand fix the model's price response?

Both features use ONLY months before the row being predicted (so they can be computed from SalesRecords at inference):
  historical_avg_demand = mean monthly demand over the previous W months   (no history -> 1.0, as in training)
  historical_avg_price  = unit-weighted mean price over the previous W months (no sales in window -> the row's own price)

The window W is chosen on a validation slice carved from the TRAINING period; the test set is only used for the final
report. Also reports a price-response diagnostic: with a +/-10% price band around the current price, where does the
profit-maximizing price land? ("upper edge" for nearly every product = the model sees no real price response.)

    cd ml/training && ../.venv/Scripts/python -u experiments/history_features.py
"""
from __future__ import annotations

import json
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

import numpy as np
import pandas as pd
from sklearn.ensemble import RandomForestRegressor

from pricepred_ml import config, data_prep, evaluate, features
from pricepred_ml.train import RF_PARAMS

OUT = Path(__file__).with_name("history_features_results.json")
WINDOWS = [3, 6, 12, 0]  # 0 = expanding (all prior months)
BASE = config.FEATURE_NAMES[:5]   # the original 5-feature contract (v1), kept here as the experiment's baseline
HIST = config.FEATURE_NAMES[5:7]   # historical_avg_price, historical_avg_demand
BAND, STEPS, COST_RATIO = 0.10, 21, 0.6
history_features = features.add_history_features  # the production implementation, so the experiment cannot drift from it


def fit_eval(table, cols, train_mask, eval_mask):
    X = table[cols].to_numpy(dtype=np.float32)
    y = table[config.TARGET].to_numpy()
    model = RandomForestRegressor(**RF_PARAMS).fit(X[train_mask], y[train_mask])
    return model, evaluate.regression_report(y[eval_mask], model.predict(X[eval_mask]))


def price_response(model, table, cols, mask) -> dict:
    """Profit-optimal price inside a +/-BAND corridor around the current price, per product (latest row)."""
    latest = table[mask].sort_values("period").groupby("product_id").tail(1)
    mult = np.linspace(1 - BAND, 1 + BAND, STEPS)
    base = latest[cols].to_numpy(dtype=np.float32)
    n = len(latest)
    grid = np.repeat(base[:, None, :], STEPS, axis=1)
    price0 = latest["price"].to_numpy(dtype=np.float32)
    grid[:, :, cols.index("price")] = price0[:, None] * mult[None, :]
    demand = model.predict(grid.reshape(-1, len(cols))).reshape(n, STEPS)
    prices = price0[:, None] * mult[None, :]
    profit = (prices - COST_RATIO * price0[:, None]) * demand
    best = profit.argmax(axis=1)
    mid = STEPS // 2
    elasticity = (demand[:, -1] - demand[:, 0]) / np.maximum(demand[:, mid], 1e-6) / (2 * BAND)
    return {
        "products": int(n),
        "best_at_upper_edge_pct": float((best == STEPS - 1).mean() * 100),
        "best_at_lower_edge_pct": float((best == 0).mean() * 100),
        "best_interior_pct": float(((best > 0) & (best < STEPS - 1)).mean() * 100),
        "negative_elasticity_pct": float((elasticity < 0).mean() * 100),
        "positive_elasticity_pct": float((elasticity > 0).mean() * 100),
        "median_elasticity": float(np.median(elasticity)),
    }


def main() -> None:
    panel = data_prep.build_monthly_panel(data_prep.load_olist_sales())
    table, extras = features.build_feature_table(panel, np.random.default_rng(config.SEED))
    table = table.sort_values(["product_id", "period"]).reset_index(drop=True)
    cutoff = extras["cutoff"]
    train_mask = (table["period"] < cutoff).values
    test_mask = ~train_mask

    # validation slice = last 25% of the training periods
    train_periods = np.sort(table.loc[train_mask, "period"].unique())
    val_start = train_periods[int(len(train_periods) * 0.75)]
    fit_mask = (table["period"] < val_start).values
    val_mask = train_mask & ~fit_mask

    base_cols = BASE
    results: dict = {"windows": {}}

    _, r = fit_eval(table, base_cols, fit_mask, val_mask)
    print(f"{'5 features (baseline)':32s} val MAE {r['mae']:.3f} RMSE {r['rmse']:.3f} R2 {r['r2']:.3f}", flush=True)
    results["baseline_val"] = r

    best_w, best_mae = None, np.inf
    tables = {}
    for w in WINDOWS:
        t = history_features(table, w)
        tables[w] = t
        _, r = fit_eval(t, base_cols + HIST, fit_mask, val_mask)
        results["windows"][str(w)] = {"val": r}
        print(f"{'+ history, window=' + (str(w) if w else 'expanding'):32s} val MAE {r['mae']:.3f} RMSE {r['rmse']:.3f} R2 {r['r2']:.3f}", flush=True)
        if r["mae"] < best_mae:
            best_w, best_mae = w, r["mae"]
    print(f"-> window chosen on validation: {best_w if best_w else 'expanding'}", flush=True)
    results["chosen_window"] = best_w

    t = tables[best_w]
    t["price_vs_hist"] = t["price"] / t["historical_avg_price"]  # exploratory only: NOT one of the requested features

    for name, cols in (
        ("5 features (baseline)", base_cols),
        (f"+ history (window {best_w})", base_cols + HIST),
        ("+ history + price_vs_hist (exploratory)", base_cols + HIST + ["price_vs_hist"]),
    ):
        model, test_report = fit_eval(t, cols, train_mask, test_mask)
        response = price_response(model, t, cols, test_mask)
        results[name] = {"test": test_report, "price_response": response}
        print(f"\n{name}\n  test  MAE {test_report['mae']:.3f}  RMSE {test_report['rmse']:.3f}  R2 {test_report['r2']:.3f}", flush=True)
        print(f"  price response over +/-{BAND:.0%}: optimum at upper edge {response['best_at_upper_edge_pct']:.0f}%, "
              f"lower edge {response['best_at_lower_edge_pct']:.0f}%, interior {response['best_interior_pct']:.0f}%; "
              f"elasticity<0 for {response['negative_elasticity_pct']:.0f}% (median {response['median_elasticity']:.2f})", flush=True)

    OUT.write_text(json.dumps(results, indent=2), encoding="utf-8")


if __name__ == "__main__":
    main()
