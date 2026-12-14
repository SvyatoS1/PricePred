"""
Would PROPER validation pick the production Random Forest hyperparameters?

The production values (n_estimators=300, min_samples_leaf=10, max_features=0.6, max_depth=None) came from a small manual
exploration that looked at the test split. This script redoes the choice cleanly: models are fit on the first 75% of the
TRAINING months and compared on the last 25% of them (a temporal validation slice); the real test months are only
reported alongside, never used to choose. Production feature set (7 features) and production monotonic constraints.
Each cell is the mean over several seeds (the seed drives the synthetic features and the forest).

    cd ml/training && ../.venv/Scripts/python -u experiments/hyperparameter_check.py
"""
from __future__ import annotations

import json
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

import numpy as np
from sklearn.ensemble import RandomForestRegressor

from pricepred_ml import config, data_prep, evaluate, features
from pricepred_ml.train import RF_PARAMS, monotonic_cst

SEEDS = [1, 2, 3]
PRODUCTION = dict(n_estimators=300, min_samples_leaf=10, max_features=0.6, max_depth=None)
OUT = Path(__file__).with_name("hyperparameter_check_results.json")


def build(panel, seed):
    table, extras = features.build_feature_table(panel, np.random.default_rng(seed))
    table = table.sort_values(["product_id", "period"]).reset_index(drop=True)
    train = (table["period"] < extras["cutoff"]).to_numpy()
    periods = np.sort(table.loc[train, "period"].unique())
    val_start = periods[int(len(periods) * 0.75)]
    fit = (table["period"] < val_start).to_numpy()
    val = train & ~fit
    X = features.to_matrix(table)
    return X, table[config.TARGET].to_numpy(), fit, val, ~train, train


def evaluate_setting(datasets, seed_index, **overrides):
    X, y, fit, val, test, train = datasets[seed_index]
    params = {**RF_PARAMS, "random_state": SEEDS[seed_index], "monotonic_cst": monotonic_cst(), **PRODUCTION, **overrides}
    model = RandomForestRegressor(**params).fit(X[fit], y[fit])
    v = evaluate.regression_report(y[val], model.predict(X[val]))
    # for information only: refit on ALL training months and score the real test months
    final = RandomForestRegressor(**params).fit(X[train], y[train])
    t = evaluate.regression_report(y[test], final.predict(X[test]))
    return v["mae"], v["rmse"], t["mae"], t["rmse"]


def sweep(name, datasets, variations, results):
    print(f"\n{name}", flush=True)
    print(f"{'setting':44s} {'val MAE':>8s} {'val RMSE':>9s} | {'test MAE':>8s} {'test RMSE':>9s}", flush=True)
    rows = []
    for label, overrides in variations:
        t0 = time.time()
        scores = np.array([evaluate_setting(datasets, i, **overrides) for i in range(len(SEEDS))]).mean(axis=0)
        mark = "  <- production" if all(overrides.get(k, v) == v for k, v in PRODUCTION.items()) else ""
        print(f"{label:44s} {scores[0]:8.3f} {scores[1]:9.3f} | {scores[2]:8.3f} {scores[3]:9.3f}{mark}  ({time.time() - t0:.0f}s)", flush=True)
        rows.append({"setting": label, "overrides": {k: v for k, v in overrides.items()}, "val_mae": scores[0], "val_rmse": scores[1],
                     "test_mae": scores[2], "test_rmse": scores[3]})
    best = min(rows, key=lambda r: r["val_mae"])
    print(f"   -> best on VALIDATION MAE: {best['setting']}", flush=True)
    results[name] = rows


def main() -> None:
    panel = data_prep.build_monthly_panel(data_prep.load_olist_sales())
    datasets = [build(panel, s) for s in SEEDS]
    results: dict = {}

    sweep("min_samples_leaf (n=300, max_features=0.6, depth=None)", datasets,
          [(f"min_samples_leaf={v}", {"min_samples_leaf": v}) for v in (1, 3, 5, 10, 20, 40)], results)
    sweep("max_features (n=300, leaf=10, depth=None)", datasets,
          [(f"max_features={v}", {"max_features": v}) for v in (0.3, 0.45, 0.6, 0.8, 1.0)], results)
    sweep("n_estimators (leaf=10, max_features=0.6, depth=None)", datasets,
          [(f"n_estimators={v}", {"n_estimators": v}) for v in (50, 100, 300, 600)], results)
    sweep("max_depth (n=300, leaf=10, max_features=0.6)", datasets,
          [(f"max_depth={v}", {"max_depth": v}) for v in (6, 10, 16, None)], results)

    OUT.write_text(json.dumps(results, indent=2, default=str), encoding="utf-8")


if __name__ == "__main__":
    main()
