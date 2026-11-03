"""
Experiment: does enforcing economically sensible monotonicity (demand must not rise with price) fix the price response
without wrecking accuracy? Uses scikit-learn's RandomForestRegressor(monotonic_cst=...) (>= 1.4), so the model class,
the ONNX export and the C# side are unchanged: the constraint only restricts which splits training may make.

Reports test MAE/RMSE/R2 plus the price-response diagnostic (where the profit-maximizing price lands inside a +/-10% band).

    cd ml/training && ../.venv/Scripts/python -u experiments/monotonic_price.py
"""
from __future__ import annotations

import json
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

import numpy as np
from sklearn.ensemble import RandomForestRegressor

from pricepred_ml import config, data_prep, evaluate, features
from pricepred_ml.train import RF_PARAMS

OUT = Path(__file__).with_name("monotonic_price_results.json")

VARIANTS: dict[str, dict[str, int]] = {
    "unconstrained (current rf-v2)": {},
    "price decreasing": {"price": -1},
    "price decreasing + competitor_price increasing": {"price": -1, "competitor_price": 1},
    "price dec + competitor inc + historical_avg_demand inc": {"price": -1, "competitor_price": 1, "historical_avg_demand": 1},
}


def cst_vector(spec: dict[str, int]) -> list[int] | None:
    if not spec:
        return None
    unknown = set(spec) - set(config.FEATURE_NAMES)
    if unknown:
        raise ValueError(f"unknown features in monotonic spec: {unknown}")
    return [spec.get(name, 0) for name in config.FEATURE_NAMES]


def main() -> None:
    panel = data_prep.build_monthly_panel(data_prep.load_olist_sales())
    table, extras = features.build_feature_table(panel, np.random.default_rng(config.SEED))
    table = table.sort_values(["product_id", "period"]).reset_index(drop=True)
    train_mask = (table["period"] < extras["cutoff"]).to_numpy()
    X = features.to_matrix(table)
    y = table[config.TARGET].to_numpy()

    results = {}
    print(f"{'variant':58s} {'MAE':>6s} {'RMSE':>6s} {'R2':>6s} | {'upper%':>6s} {'interior%':>9s} {'lower%':>6s} {'elast<0%':>8s}", flush=True)
    for name, spec in VARIANTS.items():
        params = {**RF_PARAMS, "monotonic_cst": cst_vector(spec)}   # RF_PARAMS now carries the adopted constraints: override per variant
        model = RandomForestRegressor(**params).fit(X[train_mask], y[train_mask])
        report = evaluate.regression_report(y[~train_mask], model.predict(X[~train_mask]))
        response = evaluate.price_response_report(model, table, config.FEATURE_NAMES, ~train_mask)
        results[name] = {"monotonic_cst": spec, "test": report, "price_response": response}
        print(f"{name:58s} {report['mae']:6.3f} {report['rmse']:6.3f} {report['r2']:6.3f} | "
              f"{response['optimum_at_upper_edge_pct']:6.0f} {response['optimum_interior_pct']:9.0f} "
              f"{response['optimum_at_lower_edge_pct']:6.0f} {response['negative_elasticity_pct']:8.0f}", flush=True)

    OUT.write_text(json.dumps(results, indent=2), encoding="utf-8")


if __name__ == "__main__":
    main()
