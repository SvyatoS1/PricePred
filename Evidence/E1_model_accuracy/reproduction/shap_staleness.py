"""
NEW (2026-11-30): how stale are the pre-computed SHAP explanations? (reviewer RT-005, plan item 5, measurement part only)

ml/models/shap_precomputed.json is computed ONCE in train.py, for each SKU's most recent month in the data, and attached
unchanged to every later recommendation (RecommendationExplanation.Build). This script measures, with the shipped model
(ml/models/random_forest_demand_model.pkl = rf-v4-8c67e80e) and no production change:

  0. reproduction: TreeSHAP on the seed-42 feature table reproduces shap_precomputed.json; additivity phi0 + sum(phi) = d_hat;
  1. serving vector, same moment: the vector the pricing run actually builds differs from the training row in price
     (catalog current price instead of the month's mean realised price) and stock_level (StockProxy: ceil(2r)+2 instead of the
     stochastic training draw). SHAP of that vector vs the pre-computed one;
  2. staleness over time: SHAP of the same SKU's vector k = 1, 3, 6 months before its latest month vs the pre-computed one
     (a proxy for an explanation that is k months old: Olist has no later data);
  3. cost: TreeSHAP seconds per SKU on this machine, extrapolated to 1 916 and 10 000 SKUs.

Metrics per comparison: mean / max |phi_a - phi_b| by feature, per-SKU Spearman rho of |phi| ranks (mean, min), share of SKUs
whose top-3 features by |phi| are the same set, share whose top-1 is the same, share where the sign of phi(price) flips.

    ml/.venv/Scripts/python -u Evidence/E1_model_accuracy/reproduction/shap_staleness.py
"""
from __future__ import annotations

import sys
sys.dont_write_bytecode = True
import json
import time
from pathlib import Path

REPO = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(REPO / "experiments"))

import joblib  # noqa: E402
import numpy as np  # noqa: E402
import pandas as pd  # noqa: E402
import shap  # noqa: E402
from scipy import stats  # noqa: E402

import run_section4_v4_benchmarks as s4  # noqa: E402

config = s4.config
F = s4.F14
OUT = REPO / "Evidence" / "E1_model_accuracy" / "shap_staleness"


def compare(a: np.ndarray, b: np.ndarray, label: str) -> tuple[dict, pd.DataFrame]:
    d = np.abs(a - b)
    rho = np.array([stats.spearmanr(np.abs(x), np.abs(y)).statistic for x, y in zip(a, b)])
    top = lambda m, k: [frozenset(np.argsort(-np.abs(r))[:k]) for r in m]  # noqa: E731
    t3a, t3b = top(a, 3), top(b, 3)
    pi = F.index("price")
    summary = {
        "comparison": label, "n_skus": int(len(a)),
        "mean_abs_diff_all_features": float(d.mean()), "max_abs_diff": float(d.max()),
        "mean_sum_abs_phi_reference": float(np.abs(b).sum(axis=1).mean()),
        "relative_l1_change_mean_pct": float(100 * (d.sum(axis=1) / np.maximum(np.abs(b).sum(axis=1), 1e-12)).mean()),
        "spearman_rho_mean": float(np.nanmean(rho)), "spearman_rho_median": float(np.nanmedian(rho)),
        "spearman_rho_min": float(np.nanmin(rho)),
        "top3_same_set_pct": float(100 * np.mean([x == y for x, y in zip(t3a, t3b)])),
        "top1_same_pct": float(100 * np.mean(np.argmax(np.abs(a), 1) == np.argmax(np.abs(b), 1))),
        "price_phi_sign_flip_pct": float(100 * np.mean(np.sign(a[:, pi]) != np.sign(b[:, pi]))),
    }
    per_feature = pd.DataFrame({"comparison": label, "feature": F, "mean_abs_diff": d.mean(0), "max_abs_diff": d.max(0),
                                "mean_abs_phi_reference": np.abs(b).mean(0)})
    return summary, per_feature


def main() -> None:
    OUT.mkdir(parents=True, exist_ok=True)
    model = joblib.load(config.MODELS_DIR / "random_forest_demand_model.pkl")
    pre = json.loads((config.MODELS_DIR / "shap_precomputed.json").read_text(encoding="utf-8"))
    panel = s4.data_prep.build_monthly_panel(s4.data_prep.load_olist_sales())
    table, extras, catalog = s4.build_seed(panel, 42)
    explainer = shap.TreeExplainer(model)
    base = float(np.ravel(explainer.expected_value)[0])

    latest = table.sort_values("period").groupby("product_id").tail(1).set_index("product_id")
    ids = [p for p in latest.index if p in pre["products"]]
    latest = latest.loc[ids]
    phi_pre = np.array([[pre["products"][p][f] for f in F] for p in ids])

    # 0. reproduction + additivity
    X0 = latest[F].to_numpy(dtype=np.float32)
    t = time.time()
    phi0 = explainer.shap_values(X0)
    sec = time.time() - t
    add_err = np.abs(base + phi0.sum(1) - model.predict(X0))
    res: dict = {"model_version": pre["model_version"], "base_value": base, "base_value_json": pre["base_value"],
                 "n_skus": len(ids), "reproduces_precomputed_max_abs_diff": float(np.abs(phi0 - phi_pre).max()),
                 "additivity_max_abs_error": float(add_err.max()), "additivity_mean_abs_error": float(add_err.mean()),
                 "latest_month_in_test_period_pct": float(100 * (latest["period"] >= extras["cutoff"]).mean())}
    res["timing"] = {"skus": len(ids), "seconds": sec, "seconds_per_sku": sec / len(ids),
                     "extrapolated_seconds_10000_skus": sec / len(ids) * 10000, "n_jobs": 1,
                     "note": "shap.TreeExplainer (C++ TreeSHAP), single process, this machine"}

    summaries, per_feature = [], []

    # 1. serving vector at the same moment
    r = table.groupby("product_id")[config.TARGET].transform(
        lambda s: s.shift(1).rolling(config.STOCK_TRAILING_MONTHS, min_periods=1).mean()).fillna(1.0)
    table["stock_proxy"] = np.ceil(r * 2.0) + 2.0
    serve = latest[F].copy()
    serve["price"] = catalog.loc[ids, "current_price"].to_numpy()
    serve["stock_level"] = table.set_index(["product_id", "period"]).loc[list(zip(ids, latest["period"])), "stock_proxy"].to_numpy()
    for label, frame in (("serving: price=current_price", latest[F].assign(price=serve["price"].to_numpy())),
                         ("serving: stock=StockProxy", latest[F].assign(stock_level=serve["stock_level"].to_numpy())),
                         ("serving: both", serve)):
        phi = explainer.shap_values(frame.to_numpy(dtype=np.float32))
        s, pf = compare(phi_pre, phi, label)   # shown: pre-computed; reference (truth): SHAP of the serving vector
        summaries.append(s)
        per_feature.append(pf)

    # 2. staleness: vector k months before the latest month
    tbl = table.set_index(["product_id", "period"]).sort_index()
    for k in (1, 3, 6):
        rows, keep = [], []
        for i, (pid, per) in enumerate(zip(ids, latest["period"])):
            key = (pid, per - pd.DateOffset(months=k))
            if key in tbl.index:
                rows.append(tbl.loc[key, F].to_numpy(dtype=np.float32))
                keep.append(i)
        phi = explainer.shap_values(np.vstack(rows))
        s, pf = compare(phi, phi_pre[keep], f"stale: explanation {k} month(s) old")   # shown: k months old; reference: current
        summaries.append(s)
        per_feature.append(pf)

    res["comparisons"] = summaries
    pd.DataFrame(summaries).to_csv(OUT / "shap_staleness_summary.csv", index=False, float_format="%.6f")
    pd.concat(per_feature).to_csv(OUT / "shap_staleness_by_feature.csv", index=False, float_format="%.6f")
    (OUT / "shap_staleness.json").write_text(json.dumps(res, indent=2, ensure_ascii=False), encoding="utf-8")
    pd.set_option("display.width", 250)
    print(json.dumps({k: v for k, v in res.items() if k != "comparisons"}, indent=1))
    print(pd.DataFrame(summaries).round(3).to_string(index=False))


if __name__ == "__main__":
    main()
