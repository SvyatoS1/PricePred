"""
Would more training data reduce the error? Random Forest with the past-sales features of model_improvement.py, always scored on
the same test months, trained on growing shares of the training products and of the training months. If the curve has flattened,
more of the same data will not help. A simulation adds the noise floor: if a forecaster knew each product's true monthly rate,
sales would still scatter around it (Poisson), and that scatter is error no model can remove. It is a lower bound on the
randomness: real sales are burstier than Poisson.

    cd ml/training && ../.venv/Scripts/python -u experiments/learning_curve.py
"""
from __future__ import annotations

import json
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
sys.path.insert(0, str(Path(__file__).resolve().parent))

import numpy as np
from sklearn.ensemble import RandomForestRegressor

from model_improvement import BASE, LAGS, RF, add_real_features, constraints, load_sales_with_extras
from pricepred_ml import data_prep, evaluate, features

OUT = Path(__file__).with_name("learning_curve_results.json")
SEEDS = [1, 2, 3]
COLS = BASE + LAGS


def score(t, fit, test, seed):
    X = t[COLS].to_numpy(dtype=np.float32)
    y = t["demand"].to_numpy(dtype=float)
    model = RandomForestRegressor(**RF, random_state=seed, monotonic_cst=constraints(COLS)).fit(X[fit], y[fit])
    pred = model.predict(X[test])
    return evaluate.regression_report(y[test], pred), pred


def main() -> None:
    panel = data_prep.build_monthly_panel(data_prep.load_olist_sales())
    sales = load_sales_with_extras()
    by_products: dict[float, list] = {}
    by_months: dict[int, list] = {}
    floors = []
    for seed in SEEDS:
        table, extras = features.build_feature_table(panel, np.random.default_rng(seed))
        t = add_real_features(table, sales)
        cutoff = extras["cutoff"]
        train = (t["period"] < cutoff).to_numpy()
        test = ~train
        rng = np.random.default_rng(seed)
        products = t.loc[train, "product_id"].unique()
        for share in (0.1, 0.25, 0.5, 0.75, 1.0):
            chosen = rng.choice(products, size=int(len(products) * share), replace=False)
            report, pred = score(t, train & t["product_id"].isin(chosen).to_numpy(), test, seed)
            by_products.setdefault(share, []).append(report)
        months = np.sort(t.loc[train, "period"].unique())
        for last in (3, 6, 9, 12, len(months)):
            report, _ = score(t, train & t["period"].isin(months[-last:]).to_numpy(), test, seed)
            by_months.setdefault(last, []).append(report)

        # the same model's predictions taken as the TRUE rates: what would a perfect forecaster of those rates score?
        simulated = rng.poisson(np.maximum(pred, 0))
        floors.append(evaluate.regression_report(simulated, pred))
        print(f"seed {seed} done", flush=True)

    def avg(rows, key):
        return float(np.mean([r[key] for r in rows]))

    results = {"train_rows": int(train.sum()), "products": {}, "months": {}}
    print(f"\nshare of training products   MAE    RMSE   R2   (training rows at 100%: {results['train_rows']})")
    for share, rows in by_products.items():
        results["products"][str(share)] = {k: avg(rows, k) for k in ("mae", "rmse", "r2")}
        print(f"{share:>10.0%} {avg(rows, 'mae'):19.3f} {avg(rows, 'rmse'):7.3f} {avg(rows, 'r2'):6.3f}")
    print("\nmost recent training months  MAE    RMSE   R2")
    for last, rows in by_months.items():
        results["months"][str(last)] = {k: avg(rows, k) for k in ("mae", "rmse", "r2")}
        print(f"{last:>10d} {avg(rows, 'mae'):19.3f} {avg(rows, 'rmse'):7.3f} {avg(rows, 'r2'):6.3f}")
    results["poisson_floor"] = {k: avg(floors, k) for k in ("mae", "rmse", "r2")}
    print(f"\nnoise floor, perfect knowledge of the rate (Poisson): MAE {avg(floors, 'mae'):.3f}  RMSE {avg(floors, 'rmse'):.3f}  R2 {avg(floors, 'r2'):.3f}")
    OUT.write_text(json.dumps(results, indent=2), encoding="utf-8")


if __name__ == "__main__":
    main()
