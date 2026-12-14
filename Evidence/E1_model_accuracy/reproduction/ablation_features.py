"""
NEW (2026-11-30): ablation of the two synthetic features (reviewer RT-002 / RT-003, plan items 1-2) and a train/serve
skew check of stock_level. Experiment only: the production model, ONNX, FeatureVectorBuilder and golden vectors are unchanged.

Same data pipeline, temporal split, seeds and RF hyper-parameters as E1 (experiments/run_section4_v4_benchmarks.py, imported
unmodified). Configurations (all Random Forest, 300 trees, min_samples_leaf 10, max_features 0.6):

  A0  RF D as shipped: 14 features, monotonic price -1, competitor_price +1           (control, must reproduce E1)
  A1  without competitor_price (13 features, price -1)
  A2  competitor_price replaced by price / competitor_price (price -1, ratio -1)
  A3  14 features, the +1 constraint on competitor_price removed (price -1 only)
  B1  without stock_level (13 features)
  B2  without stock_level and competitor_price (12 features)

Also, for A0 / seed 42: permutation importance on the test months (MAE), VIF of the features, a partial-dependence sweep of
competitor_price with everything else fixed, and the stock_level skew check: the model scored on the test months with the
deterministic inference formula of src/Application/Pricing/StockProxy.cs (ceil(2 r) + 2) instead of the stochastic training
formula (ceil(U(1,3) r) + Poisson(2)), r = trailing 3-month mean demand.

    ml/.venv/Scripts/python -u Evidence/E1_model_accuracy/reproduction/ablation_features.py
"""
from __future__ import annotations

import sys
sys.dont_write_bytecode = True
import json
import math
import time
from pathlib import Path

REPO = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(REPO / "experiments"))

import numpy as np  # noqa: E402
import pandas as pd  # noqa: E402
from scipy import stats  # noqa: E402
from sklearn.ensemble import RandomForestRegressor  # noqa: E402
from sklearn.inspection import permutation_importance  # noqa: E402
from sklearn.linear_model import LinearRegression  # noqa: E402

import run_section4_v4_benchmarks as s4  # noqa: E402

config, evaluate = s4.config, s4.evaluate
OUT = REPO / "Evidence" / "E1_model_accuracy" / "ablation"
F14 = s4.F14
RATIO = "price_to_competitor"


def drop(*names: str) -> list[str]:
    return [f for f in F14 if f not in names]


CONFIGS = {  # key: (features, constraints, description)
    "A0": (F14, {"price": -1, "competitor_price": 1}, "RF D as shipped (control)"),
    "A1": (drop("competitor_price"), {"price": -1}, "without competitor_price"),
    "A2": ([RATIO if f == "competitor_price" else f for f in F14], {"price": -1, RATIO: -1}, "competitor_price -> price/competitor_price"),
    "A3": (F14, {"price": -1}, "14 features, no +1 constraint on competitor_price"),
    "B1": (drop("stock_level"), {"price": -1, "competitor_price": 1}, "without stock_level"),
    "B2": (drop("stock_level", "competitor_price"), {"price": -1}, "without stock_level and competitor_price"),
}


def fit(table: pd.DataFrame, train: np.ndarray, names: list[str], cst: dict, seed: int) -> RandomForestRegressor:
    params = {**s4.RF_PARAMS, "random_state": seed, "monotonic_cst": [cst.get(n, 0) for n in names]}
    return RandomForestRegressor(**params).fit(table.loc[train, names].to_numpy(dtype=np.float32), table.loc[train, config.TARGET].to_numpy())


def report(model, table: pd.DataFrame, mask: np.ndarray, names: list[str]) -> dict:
    pred = np.clip(model.predict(table.loc[mask, names].to_numpy(dtype=np.float32)), 0, None)
    return evaluate.regression_report(table.loc[mask, config.TARGET].to_numpy(), pred)


def vif(frame: pd.DataFrame) -> pd.DataFrame:
    rows = []
    for col in frame.columns:
        others = frame.drop(columns=[col])
        r2 = LinearRegression().fit(others, frame[col]).score(others, frame[col])
        rows.append({"feature": col, "r2_on_others": r2, "vif": float("inf") if r2 >= 1 else 1 / (1 - r2)})
    return pd.DataFrame(rows)


def trailing_run_rate(table: pd.DataFrame) -> np.ndarray:
    """Exactly synthetic.simulate_stock_level's r (and ProductSignalsProvider's trailingMonthly)."""
    return table.groupby("product_id")[config.TARGET].transform(
        lambda s: s.shift(1).rolling(config.STOCK_TRAILING_MONTHS, min_periods=1).mean()).fillna(1.0).to_numpy()


def main() -> None:
    OUT.mkdir(parents=True, exist_ok=True)
    started = time.time()
    panel = s4.data_prep.build_monthly_panel(s4.data_prep.load_olist_sales())
    rows, extra = [], {}
    for seed in s4.SEEDS:
        table, extras, catalog = s4.build_seed(panel, seed)
        table[RATIO] = table["price"] / table["competitor_price"]
        cutoff = extras["cutoff"]
        train = (table["period"] < cutoff).to_numpy()
        test = ~train
        for key, (names, cst, desc) in CONFIGS.items():
            t = time.time()
            model = fit(table, train, names, cst, seed)
            r = report(model, table, test, names)
            rows.append({"seed": seed, "config": key, "description": desc, "n_features": len(names), **r,
                         "seconds": time.time() - t})
            print(f"seed {seed:4d} {key}: MAE {r['mae']:.4f} RMSE {r['rmse']:.4f} R2 {r['r2']:.4f} WAPE {r['wape_pct']:.2f} "
                  f"({time.time() - t:.0f}s)", flush=True)
            if seed == 42 and key == "A0":
                extra = seed42_diagnostics(model, table, train, test, names)
    per_seed = pd.DataFrame(rows)
    per_seed.to_csv(OUT / "ablation_metrics_per_seed.csv", index=False, float_format="%.6f")

    # aggregate + paired differences against A0 (same seed), t-based 95% CI as table 4.2
    metrics = ["mae", "rmse", "r2", "wape_pct", "mape_pct_nonzero"]
    agg = per_seed.groupby(["config", "description", "n_features"])[metrics].agg(["mean", "std"])
    agg.columns = [f"{m}_{s}" for m, s in agg.columns]
    agg.reset_index().to_csv(OUT / "ablation_metrics_summary.csv", index=False, float_format="%.6f")
    n = len(s4.SEEDS)
    tcrit = float(stats.t.ppf(0.975, n - 1))
    pivot = per_seed.set_index(["seed", "config"])
    paired = []
    for key in CONFIGS:
        if key == "A0":
            continue
        row = {"comparison": f"{key} - A0", "description": CONFIGS[key][2]}
        for m in metrics:
            d = np.array([pivot.loc[(s, key), m] - pivot.loc[(s, "A0"), m] for s in s4.SEEDS])
            mean, sd = float(d.mean()), float(d.std(ddof=1))
            half = tcrit * sd / math.sqrt(n)
            row.update({f"{m}_diff_mean": mean, f"{m}_diff_std": sd, f"{m}_ci95_low": mean - half, f"{m}_ci95_high": mean + half,
                        f"{m}_ci_excludes_0": bool(mean - half > 0 or mean + half < 0),
                        f"{m}_p_paired_t": float(stats.ttest_1samp(d, 0.0).pvalue) if sd > 0 else float("nan")})
        paired.append(row)
    pd.DataFrame(paired).to_csv(OUT / "ablation_paired_vs_A0.csv", index=False, float_format="%.6f")

    # A0 must reproduce E1 (RF14)
    e1 = pd.read_csv(REPO / "Evidence" / "E1_model_accuracy" / "metrics" / "e1_metrics_per_seed.csv")
    extra["control_reproduces_e1"] = control_check(per_seed, e1)
    extra["total_seconds"] = time.time() - started
    (OUT / "ablation_diagnostics_seed42.json").write_text(json.dumps(extra, indent=2, ensure_ascii=False), encoding="utf-8")

    pd.set_option("display.width", 250)
    print(agg.round(4).to_string())
    print(pd.DataFrame(paired)[["comparison"] + [c for c in pd.DataFrame(paired).columns if c.startswith(("mae_", "r2_"))]]
          .round(4).to_string(index=False))
    print(json.dumps({k: v for k, v in extra.items() if k != "partial_dependence_competitor_price"}, indent=1, ensure_ascii=False))


def control_check(per_seed: pd.DataFrame, e1: pd.DataFrame) -> dict:
    a0 = per_seed[per_seed["config"] == "A0"].set_index("seed")
    rf = e1[(e1["model_key"] == "RF14") & e1["source"].str.startswith("original")].set_index("seed")
    out = {"a0_mae_mean": float(a0["mae"].mean()), "a0_mae_std": float(a0["mae"].std(ddof=1)),
           "max_abs_diff_mae_vs_e1_original": float((a0["mae"] - rf.loc[a0.index, "mae"]).abs().max()),
           "max_abs_diff_r2_vs_e1_original": float((a0["r2"] - rf.loc[a0.index, "r2"]).abs().max())}
    return out


def seed42_diagnostics(model, table, train, test, names) -> dict:
    out: dict = {}
    X_test = table.loc[test, names].to_numpy(dtype=np.float32)
    y_test = table.loc[test, config.TARGET].to_numpy()

    # permutation importance on the test months
    t = time.time()
    pi = permutation_importance(model, X_test, y_test, scoring="neg_mean_absolute_error", n_repeats=5, random_state=42, n_jobs=1)
    perm = pd.DataFrame({"feature": names, "mae_increase_mean": pi.importances_mean, "mae_increase_std": pi.importances_std,
                         "mdi_pct": 100 * model.feature_importances_}).sort_values("mae_increase_mean", ascending=False)
    perm.to_csv(OUT / "permutation_importance_seed42.csv", index=False, float_format="%.6f")
    out["permutation_importance_seconds"] = time.time() - t

    # VIF (training rows, numeric features; category_encoded is nominal and left out)
    num = [f for f in names if f != "category_encoded"]
    v = vif(table.loc[train, num].astype(float))
    v.to_csv(OUT / "vif_train_seed42.csv", index=False, float_format="%.6f")
    out["vif_price_features"] = v[v["feature"].isin(["price", "competitor_price", "historical_avg_price"])].set_index("feature")["vif"].to_dict()

    # partial dependence of competitor_price at fixed price (all other features fixed), test months
    ci = names.index("competitor_price")
    base_pred = model.predict(X_test).mean()
    pd_rows = []
    for k in (0.80, 0.85, 0.90, 0.95, 1.00, 1.05, 1.10, 1.15, 1.20):
        Xk = X_test.copy()
        Xk[:, ci] = Xk[:, ci] * k
        p = model.predict(Xk)
        pd_rows.append({"competitor_price_multiplier": k, "mean_prediction": float(p.mean()),
                        "change_vs_actual_pct": float(100 * (p.mean() / base_pred - 1))})
    pd.DataFrame(pd_rows).to_csv(OUT / "partial_dependence_competitor_price_seed42.csv", index=False, float_format="%.6f")
    out["partial_dependence_competitor_price"] = pd_rows

    # stock_level train/serve skew
    r = trailing_run_rate(table)
    det = np.ceil(r * 2.0) + 2.0
    X_det = X_test.copy()
    si = names.index("stock_level")
    X_det[:, si] = det[test]
    p_sto = np.clip(model.predict(X_test), 0, None)
    p_det = np.clip(model.predict(X_det), 0, None)
    diff = p_det - p_sto
    rel = np.abs(diff) / np.maximum(p_sto, 1e-9)
    big = p_sto >= 0.5
    m_sto, m_det = evaluate.regression_report(y_test, p_sto), evaluate.regression_report(y_test, p_det)
    # the rows the pricing run actually scores: latest month of each SKU whose latest month is in the test period
    last = table.loc[test].groupby("product_id")["period"].transform("max").eq(table.loc[test, "period"]).to_numpy()
    stoch_stock = table.loc[test, "stock_level"].to_numpy()
    out["stock_level_skew"] = {
        "formula_train": "ceil(U(1,3) * r) + Poisson(2)", "formula_inference": "ceil(2 * r) + 2 (StockProxy.Estimate)",
        "n_test_rows": int(len(y_test)),
        "stock_mean_train_formula": float(stoch_stock.mean()), "stock_mean_inference_formula": float(det[test].mean()),
        "stock_sd_train_formula": float(stoch_stock.std()), "stock_sd_inference_formula": float(det[test].std()),
        "mean_abs_pred_change": float(np.abs(diff).mean()), "max_abs_pred_change": float(np.abs(diff).max()),
        "mean_signed_pred_change": float(diff.mean()),
        "total_units_change_pct": float(100 * (p_det.sum() / p_sto.sum() - 1)),
        "share_rows_rel_change_gt_10pct_pred_ge_0_5": float(100 * (rel[big] > 0.10).mean()),
        "n_rows_pred_ge_0_5": int(big.sum()),
        "mae_train_formula": m_sto["mae"], "mae_inference_formula": m_det["mae"], "delta_mae": m_det["mae"] - m_sto["mae"],
        "r2_train_formula": m_sto["r2"], "r2_inference_formula": m_det["r2"], "delta_r2": m_det["r2"] - m_sto["r2"],
        "latest_month_rows": int(last.sum()),
        "latest_month_share_rel_change_gt_10pct": float(100 * (rel[last & big] > 0.10).mean()) if (last & big).any() else None,
        "latest_month_mean_abs_pred_change": float(np.abs(diff[last]).mean()),
    }
    return out


if __name__ == "__main__":
    main()
