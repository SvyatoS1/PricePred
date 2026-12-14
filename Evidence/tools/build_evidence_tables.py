"""
Builds the machine-readable evidence tables from RAW result files (original and reproduced). Pure transformation: it reads
JSON/CSV produced by the experiments and computes statistics from raw values; it never types a measurement in by hand.

Thesis reference values (THESIS_*) are used ONLY to produce *_thesis_consistency_check.csv (match / mismatch); they are never
written into raw or processed data.

    ml/.venv/Scripts/python Evidence/tools/build_evidence_tables.py
"""
from __future__ import annotations

import gzip
import sys as _sys
_sys.dont_write_bytecode = True   # importing the original modules must not leave __pycache__ next to them
import importlib.util
import json
import math
import shutil
import sys
from pathlib import Path

import numpy as np
import pandas as pd
from scipy import stats

REPO = Path(__file__).resolve().parents[2]
EV = REPO / "Evidence"
E1, E2, E3 = EV / "E1_model_accuracy", EV / "E2_pricing_simulation", EV / "E3_performance"
DB, OX = E3 / "database_benchmark", E3 / "onnx_inference"

ORIG_S4 = REPO / "experiments" / "section4_v4_results.json"
REPR_S4 = E1 / "raw" / "reproduced_section4_results.json"
ORIG_ONNX = REPO / "experiments" / "onnx_benchmark" / "output" / "onnx_results.json"
REPR_ONNX = OX / "raw" / "reproduced_onnx_results.json"
REPR_ONNX2 = OX / "raw" / "reproduced_onnx_results_run2.json"
SRC_REPR2 = "reproduced_2026-11-30_run2_docker_stopped"
ORIG_DB_RAW = REPO / "benchmarks" / "results" / "raw_measurements.csv"
ORIG_DB_ENV = REPO / "benchmarks" / "results" / "environment_and_plans.json"
REPR_DB_RAW = DB / "raw" / "reproduced" / "raw_measurements.csv"
REPR_DB_ENV = DB / "raw" / "reproduced" / "environment_and_plans.json"
REPR_DB3_RAW = DB / "raw" / "reproduced_matched_settings" / "raw_measurements.csv"
REPR_DB3_ENV = DB / "raw" / "reproduced_matched_settings" / "environment_and_plans.json"
SRC_DB3 = "reproduced_2026-11-30_matched_settings"

SRC_ORIG, SRC_REPR = "original_2026-11-17", "reproduced_2026-11-30"
SRC_DB_ORIG = "original_benchmarks_results"

# --- thesis reference values (consistency check only; text as printed in the thesis / task)
THESIS_E1 = {  # model: (MAE, RMSE, R2, MAPE%) as "mean±std" text, None std = naive (deterministic)
    "RF14": ((2.158, 0.003), (4.250, 0.005), (0.367, 0.002), (66.6, 0.1)),
    "RF13": ((2.182, 0.003), (4.273, 0.004), (0.360, 0.001), (67.8, 0.2)),
    "RF7": ((2.307, 0.004), (4.482, 0.012), (0.296, 0.004), (73.2, 0.3)),
    "GB14": ((2.189, 0.006), (4.402, 0.025), (0.320, 0.008), (64.8, 0.3)),
    "LR14": ((2.192, 0.006), (4.332, 0.015), (0.342, 0.005), (77.0, 0.2)),
    "NAIVE_LAST": ((2.388, None), (4.791, None), (0.195, None), (92.4, None)),
}
THESIS_E2 = {  # metric: (normal, emergency, decimals)
    "mean_change_pct": (5.52, 20.00, 2), "edge_pct": (0, 100, 0), "volume_cap_pct": (100, 0, 0),
    "expected_units_change_pct": (-4.99, -16.54, 2), "expected_gross_profit_change_pct_portfolio": (8.60, 27.22, 2),
    "margin_floor_violations": (0, 0, 0),
}
THESIS_ONNX = {"latency_us_mean": 41.0, "throughput_8_threads_calls_per_s": 61352,
               ("1916", "production", 1): 0.082, ("1916", "production", 8): 0.035,
               ("10000", "production", 1): 0.548, ("10000", "production", 8): 0.198,
               ("1916", "grid", 1): 1.488, ("1916", "grid", 8): 0.761,
               ("10000", "grid", 1): 7.868, ("10000", "grid", 8): 3.835}
THESIS_DB_MAX_RATIO = 3.49

METRICS = ["mae", "rmse", "r2", "mape_pct_nonzero", "wape_pct"]


def load(p: Path):
    return json.loads(p.read_text(encoding="utf-8")) if p.exists() else None


def ms(a) -> tuple[float, float]:
    a = np.asarray(a, float)
    return float(a.mean()), float(a.std(ddof=1)) if len(a) > 1 else 0.0


def t_ci(a) -> tuple[float, float]:
    a = np.asarray(a, float)
    if len(a) < 2:
        return float("nan"), float("nan")
    m, s = ms(a)
    h = stats.t.ppf(0.975, len(a) - 1) * s / math.sqrt(len(a))
    return m - h, m + h


def import_module(name: str, path: Path):
    spec = importlib.util.spec_from_file_location(name, path)
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


# ============================================================================== E1
def e1() -> None:
    sources = [(SRC_ORIG, load(ORIG_S4)), (SRC_REPR, load(REPR_S4))]
    sources = [(s, d) for s, d in sources if d]
    per_seed, summary, paired, imp = [], [], [], []
    for src, d in sources:
        names = d["aggregate"]["models"]
        for seed, run in zip(d["seeds"], d["runs"]):
            for key, r in run.items():
                if key.startswith("_"):
                    continue
                per_seed.append({"source": src, "seed": seed, "model_key": key, "model_name": names[key]["name"],
                                 "n_features": names[key]["n_features"], **{m: r.get(m) for m in METRICS},
                                 "n_test_rows": r.get("n"), "n_test_rows_actual_gt_0": r.get("n_nonzero"),
                                 "edge_pct_nocap": r.get("edge_pct_nocap"), "edge_pct_cap": r.get("edge_pct_cap"),
                                 "volumecap_pct_cap": r.get("volumecap_pct_cap"), "fit_and_eval_seconds": r.get("seconds")})
                for f, v in (r.get("feature_importances") or {}).items():
                    if key == "RF14":
                        imp.append({"source": src, "seed": seed, "model_key": key, "feature": f, "mdi_importance": v})
        for p in d["aggregate"]["paired"]:
            for m in ("mae", "rmse", "r2", "mape_pct_nonzero"):
                x = p[m]
                paired.append({"source": src, "model_a": p["a"], "model_b": p["b"], "label": p["label"], "metric": m,
                               "n_seeds": len(x["values"]), "mean_diff_a_minus_b": x["mean"], "std_diff_ddof1": x["std"],
                               "ci95_low_t": x["ci95"][0], "ci95_high_t": x["ci95"][1], "p_value_paired_t": x["p_value_paired_t"],
                               "wins_a_lower_mae": p["wins_lower_mae"], "wins_a_higher_r2": p["wins_higher_r2"],
                               "per_seed_diffs": json.dumps(x["values"])})
    ps = pd.DataFrame(per_seed)
    ps.to_csv(E1 / "metrics" / "e1_metrics_per_seed.csv", index=False)
    for (src, key), g in ps.groupby(["source", "model_key"], sort=False):
        for m in METRICS:
            vals = g[m].dropna().to_numpy()
            mean, sd = ms(vals)
            lo, hi = t_ci(vals)
            summary.append({"source": src, "model_key": key, "model_name": g["model_name"].iloc[0], "metric": m, "n_seeds": len(vals),
                            "mean": mean, "std_ddof1": sd, "min": vals.min(), "max": vals.max(), "ci95_low_t": lo, "ci95_high_t": hi,
                            "aggregation": "mean and sample std (ddof=1) over seeds on ONE fixed temporal split"})
    sm = pd.DataFrame(summary)
    sm.to_csv(E1 / "metrics" / "e1_metrics_summary.csv", index=False)
    pd.DataFrame(paired).to_csv(E1 / "metrics" / "e1_paired_comparisons.csv", index=False)

    fi = pd.DataFrame(imp)
    agg = fi.groupby(["source", "feature"])["mdi_importance"].agg(["mean", lambda s: s.std(ddof=1), "count"]).reset_index()
    agg.columns = ["source", "feature", "mean_mdi", "std_mdi_ddof1", "n_seeds"]
    agg["mean_mdi_pct"] = 100 * agg["mean_mdi"]
    agg = agg.sort_values(["source", "mean_mdi"], ascending=[True, False])
    meta = load(REPO / "ml" / "models" / "model_meta.json")
    prod = pd.DataFrame({"source": "production_model_meta (rf-v4-8c67e80e, seed 42)", "feature": list(meta["feature_importances"]),
                         "mean_mdi": list(meta["feature_importances"].values())})
    prod["mean_mdi_pct"], prod["n_seeds"] = 100 * prod["mean_mdi"], 1
    pd.concat([agg, prod], ignore_index=True).to_csv(E1 / "metrics" / "e1_feature_importance.csv", index=False)
    fi.to_csv(E1 / "metrics" / "e1_feature_importance_per_seed.csv", index=False)

    # thesis consistency check (rounding to the thesis precision)
    rows = []
    for src in sm["source"].unique():
        for key, vals in THESIS_E1.items():
            for m, (tm, ts) in zip(("mae", "rmse", "r2", "mape_pct_nonzero"), vals):
                r = sm[(sm.source == src) & (sm.model_key == key) & (sm.metric == m)]
                if r.empty:
                    continue
                dec = 1 if m == "mape_pct_nonzero" else 3
                mean, sd = float(r["mean"].iloc[0]), float(r["std_ddof1"].iloc[0])
                ok = round(mean, dec) == round(tm, dec) and (ts is None or round(sd, dec) == round(ts, dec))
                rows.append({"source": src, "model_key": key, "metric": m, "thesis_mean": tm, "thesis_std": ts,
                             "evidence_mean_full_precision": mean, "evidence_std_full_precision": sd, "rounding_decimals": dec,
                             "matches_thesis_after_rounding": ok})
    pd.DataFrame(rows).to_csv(E1 / "metrics" / "e1_thesis_consistency_check.csv", index=False)

    # residual analysis from the reproduced seed-42 predictions
    pfile = E1 / "raw" / "e1_test_predictions_seed42.csv"
    if pfile.exists():
        p = pd.read_csv(pfile)
        models = [c[5:] for c in p.columns if c.startswith("pred_")]
        p["bucket"] = pd.cut(p["actual"], [-0.5, 0.5, 1.5, 3.5, 7.5, 15.5, np.inf], labels=["0", "1", "2-3", "4-7", "8-15", "16+"])
        rb, rm = [], []
        for k in models:
            res = p[f"pred_{k}"] - p["actual"]
            for b, g in p.groupby("bucket", observed=True):
                r = g[f"pred_{k}"] - g["actual"]
                rb.append({"model_key": k, "actual_demand_bucket": b, "n": len(g), "mean_actual": g["actual"].mean(),
                           "mean_residual_pred_minus_actual": r.mean(), "mae": r.abs().mean(), "rmse": float(np.sqrt((r ** 2).mean()))})
            for mth, g in p.groupby("period"):
                r = g[f"pred_{k}"] - g["actual"]
                rm.append({"model_key": k, "period": mth, "n": len(g), "sum_actual": g["actual"].sum(), "sum_pred": g[f"pred_{k}"].sum(),
                           "mean_residual_pred_minus_actual": r.mean(), "mae": r.abs().mean()})
            rb.append({"model_key": k, "actual_demand_bucket": "ALL", "n": len(p), "mean_actual": p["actual"].mean(),
                       "mean_residual_pred_minus_actual": res.mean(), "mae": res.abs().mean(), "rmse": float(np.sqrt((res ** 2).mean()))})
        pd.DataFrame(rb).to_csv(E1 / "processed" / "e1_residuals_by_demand_bucket.csv", index=False)
        pd.DataFrame(rm).to_csv(E1 / "processed" / "e1_residuals_by_month.csv", index=False)

    # model config + seeds + ONNX parity
    s4src = (REPO / "experiments" / "run_section4_v4_benchmarks.py").read_text(encoding="utf-8")
    d0 = sources[0][1]
    cfg = {
        "source_files": ["experiments/run_section4_v4_benchmarks.py (make_model, MODELS)", "ml/training/pricepred_ml/train.py (RF_PARAMS)",
                         "ml/training/pricepred_ml/config.py (FEATURE_NAMES, MONOTONIC_CONSTRAINTS)"],
        "production_model_version": meta["model_version"], "feature_schema_version": meta["feature_schema_version"],
        "feature_names_v4_14": d0["feature_names"], "feature_names_v3_13": d0["feature_names"][:13],
        "feature_names_v2_7": d0["feature_names"][:7],
        "models": {
            "RF14 (RF D, production)": {"class": "sklearn.ensemble.RandomForestRegressor", "params": d0["rf_params"],
                                        "monotonic_cst": d0["monotonic_cst"], "features": "v4 (14)"},
            "RF13 (schema v3)": {"class": "RandomForestRegressor", "params": "same as RF14", "monotonic_cst": d0["monotonic_cst"][:13]},
            "RF7 (schema v2)": {"class": "RandomForestRegressor", "params": "same as RF14", "monotonic_cst": d0["monotonic_cst"][:7]},
            "GB14": {"class": "sklearn.ensemble.GradientBoostingRegressor",
                     "params": {"n_estimators": 300, "learning_rate": 0.05, "max_depth": 3, "min_samples_leaf": 20, "subsample": 0.8,
                                "random_state": "seed"}, "monotonic_cst": "not supported (none)",
                     "tuning": "fixed a priori, not tuned on the test months"},
            "LR14": {"class": "Pipeline(ColumnTransformer(StandardScaler(numeric), OneHotEncoder(category_encoded)), LinearRegression())"},
            "NAIVE_LAST": {"definition": "previous month's demand of the same product (first month: training mean)"},
            "NAIVE_MEAN3": {"definition": "historical_avg_demand = mean demand of the 3 prior months"},
        },
        "postprocessing": "predictions clipped at 0 before metrics",
        "metrics": {"MAE": "mean |y - yhat|", "RMSE": "sqrt(mean (y - yhat)^2)", "R2": "sklearn r2_score",
                    "MAPE": "mean |y - yhat| / y over rows with y > 0 only, in %", "WAPE": "sum |y - yhat| / sum y, in %"},
        "original_script_contains_make_model": "def make_model" in s4src,
    }
    (E1 / "processed" / "e1_model_config.json").write_text(json.dumps(cfg, indent=2, ensure_ascii=False), encoding="utf-8")
    seeds = {"seeds": d0["seeds"], "production_seed": 42,
             "what_a_seed_controls": ["numpy default_rng(seed) for the synthetic layer: competitor prices, simulated stock level, "
                                      "synthetic product cost / corridor (pricepred_ml.features.build_feature_table, synthetic.generate_product_catalog)",
                                      "random_state of RandomForestRegressor / GradientBoostingRegressor (LinearRegression has no randomness)"],
             "what_a_seed_does_not_control": ["the real Olist panel", "the temporal cutoff (2018-01-01)", "the test rows"],
             "interpretation": "5 seeds = stochastic training variability on ONE fixed temporal split; NOT 5 independent temporal "
                               "validation splits. Sample std (ddof=1, n=5) understates real-world variance.",
             "seed_42_equals_production_model": "verified: see e1_onnx_parity.json"}
    (E1 / "processed" / "e1_random_seeds.json").write_text(json.dumps(seeds, indent=2, ensure_ascii=False), encoding="utf-8")
    parity = {src: d.get("production_parity") for src, d in sources}
    onnx = REPO / "ml" / "models" / "demand_forecast_model.onnx"
    import hashlib
    h = hashlib.sha256(onnx.read_bytes()).hexdigest()
    parity["onnx_file"] = {"path": "ml/models/demand_forecast_model.onnx", "sha256": h, "sha256_prefix": h[:8],
                           "expected_prefix": "8c67e80e", "prefix_matches": h[:8] == "8c67e80e",
                           "model_meta_version": meta["model_version"]}
    (E1 / "processed" / "e1_onnx_parity.json").write_text(json.dumps(parity, indent=2, ensure_ascii=False), encoding="utf-8")


# ============================================================================== E2
def e2() -> None:
    rows = []
    for src, d in ((SRC_ORIG, load(ORIG_S4)), (SRC_REPR, load(REPR_S4))):
        if d and d.get("deficit"):
            for mode in ("normal", "emergency"):
                rows.append({"source": src, "mode": mode, **d["deficit"][mode]})
    if not rows:
        return
    df = pd.DataFrame(rows)
    df.to_csv(E2 / "metrics" / "e2_portfolio_summary.csv", index=False)
    chk = []
    for src in df["source"].unique():
        for m, (tn, te, dec) in THESIS_E2.items():
            for mode, tv in (("normal", tn), ("emergency", te)):
                v = float(df[(df.source == src) & (df["mode"] == mode)][m].iloc[0])
                chk.append({"source": src, "mode": mode, "metric": m, "thesis_value": tv, "evidence_full_precision": v,
                            "rounding_decimals": dec, "matches_thesis_after_rounding": round(v, dec) == round(tv, dec)})
    pd.DataFrame(chk).to_csv(E2 / "metrics" / "e2_thesis_consistency_check.csv", index=False)


# ============================================================================== E3 ONNX
def onnx() -> None:
    batch, thr, lat = [], [], []
    for src, path in ((SRC_ORIG, ORIG_ONNX), (SRC_REPR + "_run1_docker_running", REPR_ONNX), (SRC_REPR2, REPR_ONNX2)):
        d = load(path)
        if not d:
            continue
        for c in d["catalog"]:
            for i, s in enumerate(c["seconds_all"], 1):
                batch.append({"source": src, "skus": c["skus"], "algorithm": c["mode"], "parallel": c["parallel"], "threads": c["threads"],
                              "model_calls": c["model_calls"], "calls_per_sku": c["calls_per_sku"], "repeat": i, "seconds": s})
        for k in ("throughput_parallel_default_session", "throughput_parallel_intra_op_1"):
            t = d[k]
            for i, s in enumerate(t.get("seconds_all") or [None], 1):
                thr.append({"source": src, "session": k.replace("throughput_parallel_", ""), "threads": t["threads"], "calls": t["calls"],
                            "repeat": i if s is not None else None, "seconds": s,
                            "calls_per_second_this_repeat": t["calls"] / s if s else None,
                            "summary_seconds_mean": t["seconds_mean"], "summary_seconds_std": t["seconds_std"],
                            "summary_calls_per_second": t["calls_per_second"],
                            "note": "" if s is not None else "per-repeat times were not stored by the original run; only mean/std"})
        for k in ("latency_default_session", "latency_intra_op_1"):
            lat.append({"source": src, "session": k.replace("latency_", ""), **d[k]})
    if not batch:
        return
    b = pd.DataFrame(batch)
    b.to_csv(OX / "raw" / "batch_recalculation_results.csv", index=False)
    g = b.groupby(["source", "skus", "algorithm", "threads", "model_calls"])["seconds"]
    bs = g.agg(n="count", mean="mean", std=lambda s: s.std(ddof=1), median="median", min="min", max="max").reset_index()
    bs.to_csv(OX / "processed" / "batch_recalculation_summary.csv", index=False)
    pd.DataFrame(thr).to_csv(OX / "raw" / "onnx_throughput_raw.csv", index=False)
    ls = pd.DataFrame(lat)
    ls.to_csv(OX / "processed" / "onnx_latency_summary.csv", index=False)

    # raw latencies (reproduction only) -> one combined CSV + summary recomputed from raw
    frames = []
    for run, rawdir in (("run1_docker_running", OX / "raw" / "reproduced_raw"), ("run2_docker_stopped", OX / "raw" / "reproduced_raw_run2")):
        for f in sorted(rawdir.glob("onnx_latency_raw_*.csv")):
            x = pd.read_csv(f)
            x.insert(0, "session", f.stem.replace("onnx_latency_raw_", ""))
            x.insert(0, "run", run)
            frames.append(x)
    if frames:
        raw = pd.concat(frames, ignore_index=True)
        with gzip.open(OX / "raw" / "onnx_latency_raw.csv.gz", "wt", newline="", encoding="utf-8") as fh:
            raw.to_csv(fh, index=False)
        rs = raw.groupby(["run", "session"])["latency_us"].agg(
            n="count", mean="mean", std=lambda s: s.std(ddof=1), median="median",
            p95=lambda s: s.quantile(0.95), p99=lambda s: s.quantile(0.99), min="min", max="max").reset_index()
        rs.insert(0, "source", SRC_REPR + " (recomputed from raw per-call values)")
        rs.to_csv(OX / "processed" / "onnx_latency_from_raw.csv", index=False)

    chk = []
    for src in ls["source"].unique():
        l = ls[(ls.source == src) & (ls.session == "default_session")].iloc[0]
        t = [r for r in thr if r["source"] == src and r["session"] == "default_session"][0]
        chk.append({"source": src, "item": "single-call latency mean, us", "thesis": THESIS_ONNX["latency_us_mean"],
                    "evidence": l["us_mean"], "matches_after_rounding": round(l["us_mean"], 1) == THESIS_ONNX["latency_us_mean"]})
        chk.append({"source": src, "item": "throughput 8 threads, calls/s", "thesis": THESIS_ONNX["throughput_8_threads_calls_per_s"],
                    "evidence": t["summary_calls_per_second"],
                    "matches_after_rounding": round(t["summary_calls_per_second"]) == THESIS_ONNX["throughput_8_threads_calls_per_s"]})
        for _, r in bs[bs.source == src].iterrows():
            key = (str(r["skus"]), r["algorithm"], int(r["threads"]) if r["threads"] == 1 else 8)
            tv = THESIS_ONNX.get(key)
            if tv is not None:
                chk.append({"source": src, "item": f"catalog {key[0]} SKUs, {key[1]}, {r['threads']} thread(s), s", "thesis": tv,
                            "evidence": r["mean"], "matches_after_rounding": round(r["mean"], 3) == tv})
    pd.DataFrame(chk).to_csv(OX / "processed" / "onnx_thesis_consistency_check.csv", index=False)


# ============================================================================== E3 database
def db() -> None:
    bench = import_module("timescale_vs_postgres", REPO / "benchmarks" / "timescale_vs_postgres.py")
    frames = []
    for src, path in ((SRC_DB_ORIG, ORIG_DB_RAW), (SRC_REPR + "_autotuned_settings", REPR_DB_RAW), (SRC_DB3, REPR_DB3_RAW)):
        if path.exists():
            x = pd.read_csv(path)
            x.insert(0, "source", src)
            frames.append(x)
    raw = pd.concat(frames, ignore_index=True)
    raw = raw.rename(columns={"rows_in_table": "dataset_rows", "table": "implementation", "run": "repetition",
                              "client_ms": "duration_ms_client"})
    raw["implementation"] = raw["implementation"].map({"hypertable": "TimescaleDB hypertable", "plain": "PostgreSQL plain table"})
    raw["timestamp"] = "not recorded by benchmarks/timescale_vs_postgres.py"
    raw.to_csv(DB / "raw" / "benchmark_raw_results.csv", index=False)

    g = raw.groupby(["source", "dataset_rows", "query", "implementation"])["duration_ms_client"]
    s = g.agg(n="count", mean_ms="mean", std_ms=lambda v: v.std(ddof=1), median_ms="median", min_ms="min", max_ms="max",
              p95_ms=lambda v: v.quantile(0.95)).reset_index()
    s.to_csv(DB / "processed" / "benchmark_summary.csv", index=False)
    s[["source", "dataset_rows", "query", "implementation", "n", "mean_ms", "std_ms"]].to_csv(DB / "processed" / "benchmark_mean_std.csv", index=False)
    piv = s.pivot_table(index=["source", "dataset_rows", "query"], columns="implementation", values=["mean_ms", "median_ms", "min_ms"])
    ratio = pd.DataFrame({
        "timescale_mean_ms": piv[("mean_ms", "TimescaleDB hypertable")], "postgres_mean_ms": piv[("mean_ms", "PostgreSQL plain table")],
        "ratio_mean_timescale_over_postgres": piv[("mean_ms", "TimescaleDB hypertable")] / piv[("mean_ms", "PostgreSQL plain table")],
        "ratio_median_timescale_over_postgres": piv[("median_ms", "TimescaleDB hypertable")] / piv[("median_ms", "PostgreSQL plain table")],
        "ratio_min_timescale_over_postgres": piv[("min_ms", "TimescaleDB hypertable")] / piv[("min_ms", "PostgreSQL plain table")],
    }).reset_index()
    ratio["faster"] = np.where(ratio["ratio_mean_timescale_over_postgres"] < 1, "TimescaleDB", "PostgreSQL plain")
    # server-side execution time from EXPLAIN ANALYZE (one execution per series)
    srv = []
    for src, path in ((SRC_DB_ORIG, ORIG_DB_ENV), (SRC_REPR + "_autotuned_settings", REPR_DB_ENV), (SRC_DB3, REPR_DB3_ENV)):
        d = load(path)
        if not d:
            continue
        for size, v in d["sizes"].items():
            for q, plans in v["plans"].items():
                for kind, pl in plans.items():
                    srv.append({"source": src, "dataset_rows": int(size), "query": q, "table": kind,
                                "server_execution_ms": pl["server_execution_ms"], "server_planning_ms": pl["server_planning_ms"],
                                "chunks_in_plan": pl["chunks_in_plan"]})
                    folder = DB / "explain_plans" / src
                    folder.mkdir(parents=True, exist_ok=True)
                    (folder / f"{size}_{q}_{kind}.txt").write_text(pl["plan"], encoding="utf-8")
    sv = pd.DataFrame(srv)
    sv.to_csv(DB / "processed" / "explain_analyze_server_times.csv", index=False)
    sp = sv.pivot_table(index=["source", "dataset_rows", "query"], columns="table", values="server_execution_ms").reset_index()
    sp["ratio_server_exec_timescale_over_postgres"] = sp["hypertable"] / sp["plain"]
    ratio = ratio.merge(sp[["source", "dataset_rows", "query", "ratio_server_exec_timescale_over_postgres"]],
                        on=["source", "dataset_rows", "query"], how="left")
    ratio.to_csv(DB / "processed" / "benchmark_ratio_timescale_vs_postgres.csv", index=False)
    chk = []
    for src, g2 in ratio.groupby("source"):
        for col in ("ratio_mean_timescale_over_postgres", "ratio_median_timescale_over_postgres", "ratio_min_timescale_over_postgres",
                    "ratio_server_exec_timescale_over_postgres"):
            mx = g2[col].max()
            chk.append({"source": src, "ratio_column": col, "max_ratio": mx, "thesis_max_ratio": THESIS_DB_MAX_RATIO,
                        "matches_after_rounding_2dp": round(mx, 2) == THESIS_DB_MAX_RATIO,
                        "postgres_faster_in_all_series": bool((g2[col] > 1).all())})
    pd.DataFrame(chk).to_csv(DB / "processed" / "benchmark_thesis_consistency_check.csv", index=False)

    # SQL and configuration
    lines = ["-- Queries of benchmarks/timescale_vs_postgres.py (QUERIES), rendered for both tables.",
             "-- {t} = \"SalesRecords\" (TimescaleDB hypertable) or \"SalesRecords_plain\" (plain PostgreSQL table).",
             "-- %s = bound parameter (psycopg, server-side prepare disabled). __ALL_PRODUCT_IDS__ = array of all 1000 product ids.", ""]
    for q, (tpl, params) in bench.QUERIES.items():
        lines += [f"-- {q}; parameters: {list(params)}", tpl.replace("{t}", '"SalesRecords"') + ";",
                  tpl.replace("{t}", '"SalesRecords_plain"') + ";", ""]
    (DB / "sql" / "benchmark_queries.sql").write_text("\n".join(lines), encoding="utf-8")
    gen = {"source": "benchmarks/timescale_vs_postgres.py load()", "products": bench.PRODUCTS, "span_start": bench.SPAN_START,
           "span_end": bench.SPAN_END, "dataset_rows": bench.SIZES, "random_seed_sql": "SELECT setseed(0.42)",
           "product_id": "md5('bench-product-'||(1+floor(random()*1000)))::uuid (uniform over 1000 products)",
           "sale_date": "uniform over [span_start, span_end)", "quantity": "1 + floor(random()*20) (1..20)",
           "price": "round(5 + random()*495, 2) (5..500)", "plain_table_load": "INSERT INTO SalesRecords_plain SELECT * FROM SalesRecords",
           "after_load": "VACUUM ANALYZE on both tables and Products",
           "products_rows": "cat (g % 20), Cost 50, MinPrice 60, MaxPrice 200, CurrentPrice 100, margin 0.15, max change 0.10"}
    (DB / "processed" / "data_generator_config.json").write_text(json.dumps(gen, indent=2), encoding="utf-8")
    cfgs = {}
    for src, path in ((SRC_DB_ORIG, ORIG_DB_ENV), (SRC_REPR + "_autotuned_settings", REPR_DB_ENV), (SRC_DB3, REPR_DB3_ENV)):
        d = load(path)
        if d:
            cfgs[src] = {"runs_per_series": d["runs_per_series"], "warmups": d["warmups"], "environment": d["environment"],
                         "load": {k: v["load"] for k, v in d["sizes"].items()}}
    cfgs["method"] = {"timing": "client wall-clock around execute()+fetchall() (psycopg3, prepare_threshold=None), warm cache",
                      "order": "interleaved; order alternates every run (even: hypertable first, odd: plain first)",
                      "explain": "EXPLAIN (ANALYZE, BUFFERS, TIMING OFF), one execution per query/table/size, before warm-up",
                      "schema": "hypertable = application EF migrations; plain = CREATE TABLE (LIKE SalesRecords INCLUDING ...) + FK",
                      "compression": "NOT enabled", "continuous_aggregates": "NOT used"}
    (DB / "processed" / "database_benchmark_config.json").write_text(json.dumps(cfgs, indent=2, default=str), encoding="utf-8")


def main() -> None:
    for fn in (e1, e2, onnx, db):
        try:
            fn()
            print(f"{fn.__name__}: ok")
        except Exception as exc:  # noqa: BLE001
            print(f"{fn.__name__}: FAILED {exc!r}")
            raise


if __name__ == "__main__":
    main()
