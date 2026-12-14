"""
NEW REPRODUCTION (2026-11-30) of experiments E1 and E2 of thesis chapter 4, plus a NEW elasticity sensitivity analysis.

The original run is experiments/run_section4_v4_benchmarks.py -> experiments/section4_v4_results.json (2026-11-17).
This wrapper IMPORTS that module and calls its own functions (run_seed, aggregate, production_parity, deficit_simulation,
production_recommendation), so the data pipeline, split, seeds, models, hyper-parameters and optimizer mirror are exactly the
original ones. It does NOT modify the original module and does NOT write into experiments/: every output goes under Evidence/.

What it adds on top of the original run (the original only stored aggregates):
  * per-row test predictions of every model for every seed (E1),
  * dataset / split metadata and the feature-correlation check for the synthetic features (E1 limitations),
  * per-SKU optimizer results for normal and emergency-deficit mode (E2),
  * an elasticity sensitivity analysis (E2, reviewer requirement GAP-06) - NEW, never run before 2026-11-30,
  * a field-by-field comparison of the reproduced numbers with the original JSON.

The ONNX/.NET benchmark and the xUnit performance test of the original script are NOT run here (see E3_performance).

    cd <repo>
    ml/.venv/Scripts/python -u Evidence/E1_model_accuracy/reproduction/reproduce_e1_e2.py
"""
from __future__ import annotations

import argparse
import sys as _sys
_sys.dont_write_bytecode = True   # importing the original modules must not leave __pycache__ next to them
import hashlib
import json
import math
import platform
import subprocess
import sys
import time
from datetime import datetime, timezone
from pathlib import Path

REPO = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(REPO / "experiments"))

import numpy as np  # noqa: E402
import pandas as pd  # noqa: E402

import run_section4_v4_benchmarks as s4  # noqa: E402  (the ORIGINAL experiment module, unmodified)

EV = REPO / "Evidence"
E1 = EV / "E1_model_accuracy"
E2 = EV / "E2_pricing_simulation"
ORIGINAL_JSON = REPO / "experiments" / "section4_v4_results.json"


def log(msg: str) -> None:
    print(f"[{datetime.now(timezone.utc).strftime('%H:%M:%S')}] {msg}", flush=True)


def git_head() -> str:
    try:
        return subprocess.run(["git", "rev-parse", "HEAD"], cwd=REPO, capture_output=True, text=True).stdout.strip()
    except Exception:  # noqa: BLE001
        return "unknown"


def sha256(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest()


# ============================================================================== E1: predictions per model (same formulas as s4.run_seed)
def test_predictions(ctx: dict) -> pd.DataFrame:
    table, cutoff = ctx["table"], ctx["extras"]["cutoff"]
    train = (table["period"] < cutoff).to_numpy()
    test = ~train
    y_train = table[s4.config.TARGET].to_numpy()[train]
    out = table.loc[test, ["product_id", "period", s4.config.TARGET]].rename(columns={s4.config.TARGET: "actual"}).copy()
    for key, _, names, kind in s4.MODELS:
        if kind == "naive":
            if key == "NAIVE_LAST":
                pred = table.groupby("product_id")[s4.config.TARGET].shift(1).fillna(y_train.mean()).to_numpy()[test]
            else:
                pred = table["historical_avg_demand"].to_numpy()[test]
        else:
            model = ctx["models"][key]
            if kind == "lr":
                pred = model.predict(table.loc[test, names])
            else:
                pred = model.predict(table[names].to_numpy(dtype=np.float32)[test])
        out[f"pred_{key}"] = np.clip(pred, 0, None)
    return out.reset_index(drop=True)


def dataset_summary(panel: pd.DataFrame, ctx: dict) -> tuple[dict, dict]:
    table, cutoff = ctx["table"], ctx["extras"]["cutoff"]
    months = sorted(table["period"].unique())
    train_m = [m for m in months if m < cutoff]
    test_m = [m for m in months if m >= cutoff]
    y = table[s4.config.TARGET]
    summary = {
        "dataset": "Brazilian E-Commerce Public Dataset by Olist (Kaggle), real orders/prices; synthetic competitor price, "
                   "stock level and product cost (pricepred_ml/synthetic.py)",
        "olist_dir": str(s4.config.OLIST_DIR.relative_to(REPO)) if s4.config.OLIST_DIR.is_relative_to(REPO) else "external",
        "olist_files_sha256": {p.name: sha256(p) for p in sorted(s4.config.OLIST_DIR.glob("olist_*.csv"))},
        "valid_order_statuses": list(s4.config.VALID_ORDER_STATUSES),
        "min_units_per_product": s4.config.MIN_UNITS_PER_PRODUCT,
        "aggregation": "product x calendar month; zero months between a product's first and last sale are filled",
        "target": "units sold per product per calendar month (column 'demand')",
        "n_skus": int(table["product_id"].nunique()),
        "n_product_months_panel": int(len(panel)),
        "n_product_months_feature_table": int(len(table)),
        "first_month": str(pd.Timestamp(months[0]).date()),
        "last_month": str(pd.Timestamp(months[-1]).date()),
        "n_calendar_months": len(months),
        "total_units": float(y.sum()),
        "share_zero_demand_rows_pct": float(100 * (y == 0).mean()),
        "demand_mean": float(y.mean()), "demand_median": float(y.median()), "demand_max": float(y.max()),
        "n_categories": int(ctx["catalog"]["category"].nunique()),
    }
    split = {
        "type": "temporal, by calendar month (NOT a random split of rows)",
        "train_fraction_of_calendar_months": s4.config.TRAIN_FRACTION,
        "cutoff_test_starts": str(pd.Timestamp(cutoff).date()),
        "train_months": [str(pd.Timestamp(m).date())[:7] for m in train_m],
        "test_months": [str(pd.Timestamp(m).date())[:7] for m in test_m],
        "n_train_months": len(train_m), "n_test_months": len(test_m),
        "n_train_rows": int((table["period"] < cutoff).sum()),
        "n_test_rows": int((table["period"] >= cutoff).sum()),
        "n_test_rows_actual_gt_0": int(((table["period"] >= cutoff) & (y > 0)).sum()),
        "n_products_scored_for_pricing": int(len(ctx["base"])),
        "products_scored_definition": "latest month of every SKU whose latest month falls in the test period and that is in the catalog",
        "seeds_note": "All seeds use this ONE fixed split. Seeds vary the synthetic layer and model randomness only; they measure "
                      "stochastic training variability, not variability across independent temporal validation windows.",
    }
    return summary, split


def feature_correlations(ctx: dict) -> pd.DataFrame:
    """Provenance check of the synthetic features (thesis reports r = 0.996 and r = 0.933)."""
    table, cutoff = ctx["table"], ctx["extras"]["cutoff"]
    pairs = [("price", "competitor_price"), ("stock_level", "historical_avg_demand"), ("stock_level", "demand_lag1"),
             ("stock_level", "demand_mean6"), ("stock_level", "demand"), ("price", "historical_avg_price")]
    rows = []
    for scope, mask in (("all_rows", np.ones(len(table), bool)), ("train", (table["period"] < cutoff).to_numpy()),
                        ("test", (table["period"] >= cutoff).to_numpy())):
        sub = table.loc[mask]
        for a, b in pairs:
            rows.append({"seed": 42, "scope": scope, "feature_a": a, "feature_b": b, "n": int(len(sub)),
                         "pearson_r": float(sub[a].corr(sub[b])), "spearman_rho": float(sub[a].corr(sub[b], method="spearman"))})
    return pd.DataFrame(rows)


# ============================================================================== E2: per-SKU rows (same loop as s4.deficit_simulation)
def e2_base(ctx: dict) -> tuple[pd.DataFrame, dict]:
    meta = json.loads((s4.MODEL_DIR / "model_meta.json").read_text(encoding="utf-8"))
    el = meta["price_elasticity"]
    catalog, base, model = ctx["catalog"], ctx["base"], ctx["models"]["RF14"]
    X = base[s4.F14].to_numpy(dtype=np.float32).copy()
    X[:, 0] = catalog.loc[base.index, "current_price"].to_numpy(dtype=np.float32)
    d0 = np.clip(model.predict(X), 0, None)
    rows = []
    for (pid, _), demand0 in zip(base.iterrows(), d0):
        c = catalog.loc[pid].to_dict()
        rows.append({"product_id": pid, "category": c["category"], "cost": c["cost"], "p0": c["current_price"],
                     "current_price": c["current_price"],
                     "min_price": c["min_price"], "max_price": c["max_price"], "min_margin": c["min_margin"],
                     "max_change": c["max_change"], "d0": float(demand0),
                     "elasticity_category": float(el["by_category"].get(c["category"], el["overall"]))})
    return pd.DataFrame(rows), el


def bound_terms(r: pd.Series, emergency: bool) -> tuple[str, str]:
    """Which rule defines each side of the feasible corridor (s4.feasible_bounds)."""
    change = r["max_change"] * (s4.EMERGENCY_CHANGE_FACTOR if emergency else 1.0)
    ceiling = r["max_price"] * (s4.EMERGENCY_CEILING if emergency else 1.0)
    lows = {"min_margin_floor": r["cost"] / (1 - r["min_margin"]), "max_change_down": r["p0"] * (1 - change), "min_price": r["min_price"]}
    highs = {"max_change_up": r["p0"] * (1 + change), "max_price_ceiling" if not emergency else "emergency_ceiling": ceiling}
    return max(lows, key=lows.get), min(highs, key=highs.get)


def recommend(df: pd.DataFrame, e_decide: np.ndarray, emergency: bool, e_eval: np.ndarray | None = None) -> pd.DataFrame:
    """Runs s4.production_recommendation per SKU with elasticity e_decide; expected units evaluated with e_eval (default = e_decide)."""
    e_eval = e_decide if e_eval is None else e_eval
    out = []
    for r, ed, ee in zip(df.to_dict("records"), e_decide, e_eval):
        rec = s4.production_recommendation(r, float(ed), emergency)
        price = rec["price"]
        mult = (price / r["p0"]) ** float(ee)
        out.append({"price": price, "bound": rec["bound"], "lower": rec["lower"], "upper": rec["upper"],
                    "search_upper": rec["search_upper"], "multiplier": mult})
    return pd.DataFrame(out, index=df.index)


def summarize(df: pd.DataFrame, rec: pd.DataFrame) -> dict:
    """Same formulas as the nested summary() of s4.deficit_simulation."""
    price, d0, cost, p0 = rec["price"], df["d0"], df["cost"], df["p0"]
    change = (price / p0 - 1) * 100
    units = d0 * rec["multiplier"]
    profit_new, profit_old = (price - cost) * units, (p0 - cost) * d0
    unit_ratio = (price - cost) * rec["multiplier"] / (p0 - cost)
    margin = (price - cost) / price
    b = rec["bound"].value_counts()
    share = lambda k: float(100 * b.get(k, 0) / len(df))  # noqa: E731
    return {
        "n_products": int(len(df)),
        "mean_change_pct": float(change.mean()), "median_change_pct": float(change.median()),
        "std_change_pct": float(change.std(ddof=1)), "min_change_pct": float(change.min()), "max_change_pct": float(change.max()),
        "raises_pct": float(100 * (change > 1e-9).mean()), "cuts_pct": float(100 * (change < -1e-9).mean()),
        "lower_pct": share("Lower"), "upper_pct": share("Upper"), "volume_cap_pct": share("VolumeCap"),
        "interior_pct": share("Interior"), "edge_pct": share("Lower") + share("Upper"),
        "any_limit_pct": share("Lower") + share("Upper") + share("VolumeCap"),
        "expected_units_change_pct": float(100 * (units.sum() / d0.sum() - 1)),
        "expected_revenue_change_pct": float(100 * ((price * units).sum() / (p0 * d0).sum() - 1)),
        "expected_gross_profit_change_pct_portfolio": float(100 * (profit_new.sum() / profit_old.sum() - 1)),
        "expected_gross_profit_change_pct_mean_per_sku": float(100 * (unit_ratio - 1).mean()),
        "expected_gross_profit_change_pct_median_per_sku": float(100 * (unit_ratio - 1).median()),
        "min_margin_after_pct": float(100 * margin.min()),
        "margin_floor_violations": int((margin < df["min_margin"] - 1e-6).sum()),
    }


def per_sku_table(df: pd.DataFrame, normal: pd.DataFrame, crisis: pd.DataFrame) -> pd.DataFrame:
    out = df.copy()
    out["gross_profit_before"] = (df["p0"] - df["cost"]) * df["d0"]
    out["revenue_before"] = df["p0"] * df["d0"]
    for tag, rec, emergency in (("normal", normal, False), ("emergency", crisis, True)):
        price = rec["price"]
        units = df["d0"] * rec["multiplier"]
        margin = (price - df["cost"]) / price
        terms = [bound_terms(r, emergency) for _, r in df.iterrows()]
        out[f"{tag}_corridor_lower"] = rec["lower"]
        out[f"{tag}_corridor_upper"] = rec["upper"]
        out[f"{tag}_lower_defined_by"] = [t[0] for t in terms]
        out[f"{tag}_upper_defined_by"] = [t[1] for t in terms]
        out[f"{tag}_search_upper"] = rec["search_upper"]
        out[f"{tag}_recommended_price"] = price
        out[f"{tag}_price_change_pct"] = (price / df["p0"] - 1) * 100
        out[f"{tag}_demand_multiplier"] = rec["multiplier"]
        out[f"{tag}_predicted_demand"] = units
        out[f"{tag}_revenue_after"] = price * units
        out[f"{tag}_gross_profit_after"] = (price - df["cost"]) * units
        out[f"{tag}_gross_profit_change_pct"] = 100 * ((price - df["cost"]) * rec["multiplier"] / (df["p0"] - df["cost"]) - 1)
        out[f"{tag}_binding_bound"] = rec["bound"]
        out[f"{tag}_at_corridor_boundary"] = rec["bound"].isin(["Lower", "Upper"])
        out[f"{tag}_volume_cap_binding"] = rec["bound"].eq("VolumeCap")
        out[f"{tag}_margin_after"] = margin
        out[f"{tag}_min_margin_satisfied"] = margin >= df["min_margin"] - 1e-6
        active = []
        for b, (lo, hi) in zip(rec["bound"], terms):
            active.append({"Upper": hi, "Lower": lo, "VolumeCap": "volume_cap_5pct", "Interior": "none"}[b])
        out[f"{tag}_active_guardrail"] = active
    return out


def constraints_validation(df: pd.DataFrame, per: pd.DataFrame) -> pd.DataFrame:
    rows = []
    for tag, emergency in (("normal", False), ("emergency", True)):
        change = df["max_change"] * (s4.EMERGENCY_CHANGE_FACTOR if emergency else 1.0)
        ceiling = df["max_price"] * (s4.EMERGENCY_CEILING if emergency else 1.0)
        price = per[f"{tag}_recommended_price"]
        rel = (price / df["p0"] - 1).abs()
        checks = {
            "min_margin_violations": int((~per[f"{tag}_min_margin_satisfied"]).sum()),
            "below_min_price": int((price < df["min_price"] - 1e-9).sum()),
            "above_price_ceiling": int((price > ceiling + 1e-9).sum()),
            "max_change_exceeded": int((rel > change + 1e-9).sum()),
            "outside_feasible_corridor": int(((price < per[f"{tag}_corridor_lower"] - 1e-9) |
                                              (price > per[f"{tag}_corridor_upper"] + 1e-9)).sum()),
            "volume_loss_over_5pct": int((per[f"{tag}_demand_multiplier"] < 0.95 - 1e-9).sum()),
            "not_whole_cents": int((np.abs(price * 100 - np.round(price * 100)) > 1e-6).sum()),
        }
        for k, v in checks.items():
            expect_zero = not (k == "volume_loss_over_5pct" and emergency)
            rows.append({"mode": tag, "check": k, "violations": v, "n_products": len(df),
                         "expected": "0" if expect_zero else "allowed (volume cap is off in emergency mode)",
                         "passed": (v == 0) if expect_zero else True})
    return pd.DataFrame(rows)


# ============================================================================== E2 sensitivity (NEW)
def sensitivity(df: pd.DataFrame, el: dict) -> tuple[pd.DataFrame, pd.DataFrame]:
    overall, se = el["overall"], el["overall_se"]
    test, test_se = el["test_months"], el["test_months_se"]
    named = {"test_months_estimate": test, "train_ci95_low": overall - 1.96 * se, "train_estimate": overall,
             "train_ci95_high": overall + 1.96 * se, "test_ci95_low": test - 1.96 * test_se, "test_ci95_high": test + 1.96 * test_se}
    grid = {f"grid_{v:+.2f}": float(v) for v in np.round(np.arange(-1.80, -0.399, 0.05), 2)}
    points = {**grid, **named}
    e_cat = df["elasticity_category"].to_numpy()

    # A. decision sensitivity: the optimizer itself is given a different elasticity
    a_rows = []
    for label, e in sorted(points.items(), key=lambda kv: kv[1]):
        for variant, e_vec in (("uniform", np.full(len(df), e)), ("category_scaled", e_cat * (e / overall))):
            for mode, emergency in (("normal", False), ("emergency", True)):
                rec = recommend(df, e_vec, emergency)
                s = summarize(df, rec)
                a_rows.append({"point": label, "elasticity_overall": e, "variant": variant, "mode": mode,
                               "mean_recommended_price": float(rec["price"].mean()), **s})
    # B. robustness: prices fixed as the production run decided them (category elasticities), outcome evaluated under another true e
    b_rows = []
    for mode, emergency in (("normal", False), ("emergency", True)):
        decided = recommend(df, e_cat, emergency)
        for label, e in sorted(points.items(), key=lambda kv: kv[1]):
            e_true = e_cat * (e / overall)
            realized = decided.copy()
            realized["multiplier"] = (decided["price"] / df["p0"]) ** e_true
            s_real = summarize(df, realized)
            rule_true = summarize(df, recommend(df, e_true, emergency))  # the SAME production rule (5% cap incl.) run with e_true; NOT an unconstrained optimum
            share_loss_over_5 = float(100 * (realized["multiplier"] < 0.95 - 1e-9).mean())
            b_rows.append({"point": label, "true_elasticity_overall": e, "mode": mode, "decision_elasticity": "category (production)",
                           "expected_units_change_pct": s_real["expected_units_change_pct"],
                           "expected_revenue_change_pct": s_real["expected_revenue_change_pct"],
                           "expected_gross_profit_change_pct_portfolio": s_real["expected_gross_profit_change_pct_portfolio"],
                           "share_skus_volume_loss_over_5pct": share_loss_over_5,
                           "production_rule_with_true_e_gross_profit_change_pct": rule_true["expected_gross_profit_change_pct_portfolio"],
                           "production_rule_with_true_e_units_change_pct": rule_true["expected_units_change_pct"],
                           "profit_diff_rule_with_true_e_minus_decided_pp": rule_true["expected_gross_profit_change_pct_portfolio"]
                           - s_real["expected_gross_profit_change_pct_portfolio"]})
    return pd.DataFrame(a_rows), pd.DataFrame(b_rows)


# ============================================================================== comparison with the original JSON
def compare_with_original(rep: dict) -> pd.DataFrame:
    if not ORIGINAL_JSON.exists():
        return pd.DataFrame()
    orig = json.loads(ORIGINAL_JSON.read_text(encoding="utf-8"))
    rows = []
    for i, seed in enumerate(rep["seeds"]):
        for key in rep["runs"][i]:
            if key.startswith("_"):
                continue
            for m, v in rep["runs"][i][key].items():
                if m in ("seconds", "feature_importances") or not isinstance(v, (int, float)):
                    continue
                o = orig["runs"][i][key].get(m)
                rows.append({"section": "E1 runs", "seed": seed, "model": key, "metric": m, "original": o, "reproduced": v,
                             "abs_diff": None if o is None else abs(v - o)})
    for mode in ("normal", "emergency"):
        for m, v in rep["deficit"][mode].items():
            o = orig["deficit"][mode].get(m)
            rows.append({"section": "E2 deficit", "seed": 42, "model": mode, "metric": m, "original": o, "reproduced": v,
                         "abs_diff": None if o is None else abs(v - o)})
    for m, v in rep["production_parity"].items():
        o = orig["production_parity"].get(m)
        if isinstance(v, (int, float)) and not isinstance(v, bool):
            rows.append({"section": "parity", "seed": 42, "model": "RF14", "metric": m, "original": o, "reproduced": v,
                         "abs_diff": None if o is None else abs(v - o)})
        else:
            rows.append({"section": "parity", "seed": 42, "model": "RF14", "metric": m, "original": o, "reproduced": v,
                         "abs_diff": 0.0 if o == v else None})
    return pd.DataFrame(rows)


# ============================================================================== main
def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("--seeds", type=lambda s: [int(x) for x in s.split(",")], default=s4.SEEDS)
    args = ap.parse_args()
    for d in (E1 / "raw", E1 / "processed", E1 / "metrics", E2 / "raw", E2 / "processed", E2 / "per_sku_results", E2 / "metrics",
              E2 / "sensitivity_analysis"):
        d.mkdir(parents=True, exist_ok=True)

    started = time.time()
    started_iso = datetime.now(timezone.utc).isoformat(timespec="seconds")
    res: dict = {"generated_at": started_iso, "kind": "NEW REPRODUCTION of experiments/section4_v4_results.json",
                 "source_commit": git_head(), "seeds": args.seeds, "feature_names": s4.F14,
                 "rf_params": {k: v for k, v in s4.RF_PARAMS.items() if k != "monotonic_cst"},
                 "monotonic_cst": [s4.config.MONOTONIC_CONSTRAINTS.get(f, 0) for f in s4.F14], "notes": s4.NOTES}
    res["environment"] = s4.hardware()
    log(f"environment: {res['environment'].get('cpu')}")

    panel = s4.data_prep.build_monthly_panel(s4.data_prep.load_olist_sales())
    log(f"panel: {panel['product_id'].nunique()} SKUs, {len(panel)} product-months")

    runs, ctx42, preds = [], None, []
    for seed in args.seeds:
        t = time.time()
        out, ctx = s4.run_seed(panel, seed)
        p = test_predictions(ctx)
        for key, *_ in s4.MODELS:   # self-check: the saved predictions reproduce the metrics of run_seed exactly
            rr = s4.evaluate.regression_report(p["actual"].to_numpy(), p[f"pred_{key}"].to_numpy())
            assert abs(rr["mae"] - out[key]["mae"]) < 1e-12 and abs(rr["r2"] - out[key]["r2"]) < 1e-12, (seed, key)
        p.insert(0, "seed", seed)
        preds.append(p)
        runs.append(out)
        if seed == 42:
            ctx42 = ctx
        log(f"seed {seed:4d} ({time.time() - t:5.0f}s)  " + "  ".join(
            f"{k}: MAE {out[k]['mae']:.3f} R2 {out[k]['r2']:.3f}" for k, *_ in s4.MODELS[:5]))
    res["runs"] = runs
    res["aggregate"] = s4.aggregate(runs)
    log("production parity (seed 42 vs ml/models/demand_forecast_model.onnx) ...")
    res["production_parity"] = s4.production_parity(ctx42)
    log(f"  {res['production_parity']}")
    log("emergency deficit simulation (original function) ...")
    res["deficit"] = s4.deficit_simulation(ctx42)
    res["total_seconds_e1_e2"] = time.time() - started
    (E1 / "raw" / "reproduced_section4_results.json").write_text(json.dumps(res, indent=2, ensure_ascii=False), encoding="utf-8")

    # ---------------- E1 artifacts
    allp = pd.concat(preds, ignore_index=True)
    allp.to_csv(E1 / "raw" / "e1_test_predictions_all_seeds.csv.gz", index=False, float_format="%.6f", compression="gzip")
    allp[allp["seed"] == 42].to_csv(E1 / "raw" / "e1_test_predictions_seed42.csv", index=False, float_format="%.6f")
    summary, split = dataset_summary(panel, ctx42)
    (E1 / "processed" / "e1_dataset_summary.json").write_text(json.dumps(summary, indent=2, ensure_ascii=False), encoding="utf-8")
    (E1 / "processed" / "e1_split_metadata.json").write_text(json.dumps(split, indent=2, ensure_ascii=False), encoding="utf-8")
    feature_correlations(ctx42).to_csv(E1 / "processed" / "e1_feature_correlations.csv", index=False)
    cmp = compare_with_original(res)
    cmp.to_csv(E1 / "metrics" / "e1_e2_original_vs_reproduced.csv", index=False)
    if len(cmp):
        num = cmp.dropna(subset=["abs_diff"])
        log(f"original vs reproduced: {len(cmp)} fields, max abs diff {num['abs_diff'].max():.3g}, "
            f"fields without a numeric match: {int(cmp['abs_diff'].isna().sum())}")

    # ---------------- E2 artifacts
    df, el = e2_base(ctx42)
    normal = recommend(df, df["elasticity_category"].to_numpy(), emergency=False)
    crisis = recommend(df, df["elasticity_category"].to_numpy(), emergency=True)
    s_norm, s_crisis = summarize(df, normal), summarize(df, crisis)
    for k in s_norm:   # self-check against the original function's summary
        assert abs(s_norm[k] - res["deficit"]["normal"][k]) < 1e-9, ("normal", k)
        assert abs(s_crisis[k] - res["deficit"]["emergency"][k]) < 1e-9, ("emergency", k)
    per = per_sku_table(df, normal, crisis)
    per.to_csv(E2 / "per_sku_results" / "e2_per_sku_results.csv", index=False, float_format="%.6f")
    df.to_csv(E2 / "raw" / "e2_input_dataset.csv", index=False, float_format="%.6f")
    constraints_validation(df, per).to_csv(E2 / "metrics" / "e2_constraints_validation.csv", index=False)
    pd.DataFrame([{"mode": "normal", **s_norm}, {"mode": "emergency", **s_crisis}]).to_csv(
        E2 / "metrics" / "e2_portfolio_summary.csv", index=False)
    sq = {"mode": "status_quo (keep current price)", "mean_change_pct": 0.0, "expected_units_change_pct": 0.0,
          "expected_revenue_change_pct": 0.0, "expected_gross_profit_change_pct_portfolio": 0.0,
          "margin_floor_violations": int(((df["p0"] - df["cost"]) / df["p0"] < df["min_margin"] - 1e-6).sum())}
    keep = list(sq)
    pd.DataFrame([sq, {k: v for k, v in {"mode": "production normal (volume cap 5%)", **s_norm}.items() if k in keep},
                  {k: v for k, v in {"mode": "emergency deficit", **s_crisis}.items() if k in keep}]).to_csv(
        E2 / "metrics" / "e2_baseline_strategy_comparison.csv", index=False)
    params = {**res["deficit"]["parameters"], "elasticity_source": "ml/models/model_meta.json price_elasticity.by_category",
              "elasticity_overall": el["overall"], "elasticity_overall_se": el["overall_se"],
              "elasticity_test_months": el["test_months"], "elasticity_test_months_se": el["test_months_se"],
              "elasticity_method": el["method"], "demand_model": "seed-42 RF D (= rf-v4-8c67e80e), asked once at the current price",
              "demand_curve": "d(p) = d_RF(p0) * (p / p0) ^ e", "objective": "max (p - cost) * d(p) on a 1.00 grid",
              "volume_cap_rule": "raise stops where d(p)/d(p0) < 0.95, i.e. p <= p0 * 0.95^(1/e) (normal mode only)",
              "cost_source": "synthetic (pricepred_ml/synthetic.generate_product_catalog, seed 42 == ml/data/processed/products.csv)",
              "mean_cost_to_price_ratio": float((df["cost"] / df["p0"]).mean()),
              "median_cost_to_price_ratio": float((df["cost"] / df["p0"]).median())}
    (E2 / "processed" / "e2_parameters.json").write_text(json.dumps(params, indent=2, ensure_ascii=False), encoding="utf-8")

    log("elasticity sensitivity analysis (NEW) ...")
    a, b = sensitivity(df, el)
    a.to_csv(E2 / "sensitivity_analysis" / "e2_sensitivity_decision.csv", index=False, float_format="%.6f")
    b.to_csv(E2 / "sensitivity_analysis" / "e2_sensitivity_robustness.csv", index=False, float_format="%.6f")

    meta = {"kind": "NEW REPRODUCTION", "started_at_utc": started_iso,
            "finished_at_utc": datetime.now(timezone.utc).isoformat(timespec="seconds"),
            "total_seconds": time.time() - started, "source_commit": res["source_commit"],
            "original_experiment_uncommitted_files": ["experiments/run_section4_v4_benchmarks.py"],
            "original_script_sha256": sha256(REPO / "experiments" / "run_section4_v4_benchmarks.py"),
            "this_script_sha256": sha256(Path(__file__)),
            "onnx_model_sha256": sha256(s4.MODEL_DIR / "demand_forecast_model.onnx"),
            "model_meta_sha256": sha256(s4.MODEL_DIR / "model_meta.json"),
            "command": "ml/.venv/Scripts/python -u Evidence/E1_model_accuracy/reproduction/reproduce_e1_e2.py",
            "python": platform.python_version(), "environment": res["environment"]}
    (E2 / "processed" / "e2_run_metadata.json").write_text(json.dumps(meta, indent=2, ensure_ascii=False), encoding="utf-8")
    (E1 / "processed" / "e1_run_metadata.json").write_text(json.dumps(meta, indent=2, ensure_ascii=False), encoding="utf-8")
    log(f"done in {(time.time() - started) / 60:.1f} min")


if __name__ == "__main__":
    main()
