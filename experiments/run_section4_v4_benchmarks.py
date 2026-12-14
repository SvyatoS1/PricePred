"""
Section 4 measurements for the production demand model (schema v4, 14 features, rf-v4-*), with the procedure of section 2:
the real Olist panel, the production feature pipeline (ml/training/pricepred_ml) and ONE temporal split.

  E1/E2  RF D (schema v4, 14 features, monotonic price -1 / competitor_price +1, production hyperparameters) against
         RF v3 (13 features) and RF v2 (7 features), both with the same constraints (the previous production configurations),
         GradientBoostingRegressor and LinearRegression on the same 14 features, and two naive forecasts. Five seeds.
  Deficit  The production optimizer (PriceOptimizer + PriceGuardrailService, mirrored here) in normal mode and in emergency
         deficit mode (IsEmergencyDeficit), on the test period, with the seed-42 forest (= the production model).
  ONNX   experiments/onnx_benchmark: the production OnnxDemandForecastService + PriceOptimizer in .NET on the exported model,
         plus the existing xUnit 10k-SKU test as a cross-check.

What a seed changes (as in ml/training/experiments/evaluation_suite.py): (1) the synthetic layer (competitor prices, simulated
stock, product costs) and (2) each model's own randomness. The real Olist panel, the cutoff and the test rows never change, and
within a seed every model sees identical features, so the differences between models are paired. Seed 42 reproduces the
production model exactly (checked below against ml/models/demand_forecast_model.onnx).

    ml/.venv/Scripts/python -u experiments/run_section4_v4_benchmarks.py [--skip-dotnet] [--skip-xunit]

Writes experiments/section4_v4_results.json and experiments/section4_v4_results.md.
"""
from __future__ import annotations

import argparse
import hashlib
import json
import math
import platform
import re
import subprocess
import sys
import time
from datetime import datetime, timezone
from pathlib import Path

REPO = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(REPO / "ml" / "training"))

import numpy as np  # noqa: E402
import onnxruntime as ort  # noqa: E402
import pandas as pd  # noqa: E402
import scipy  # noqa: E402
import sklearn  # noqa: E402
from scipy import stats  # noqa: E402
from sklearn.compose import ColumnTransformer  # noqa: E402
from sklearn.ensemble import GradientBoostingRegressor, RandomForestRegressor  # noqa: E402
from sklearn.linear_model import LinearRegression  # noqa: E402
from sklearn.pipeline import make_pipeline  # noqa: E402
from sklearn.preprocessing import OneHotEncoder, StandardScaler  # noqa: E402

from pricepred_ml import config, data_prep, evaluate, features, synthetic  # noqa: E402
from pricepred_ml.train import RF_PARAMS  # noqa: E402

HERE = Path(__file__).resolve().parent
BENCH_DIR = HERE / "onnx_benchmark"
MODEL_DIR = config.MODELS_DIR
OUT_JSON = HERE / "section4_v4_results.json"
OUT_MD = HERE / "section4_v4_results.md"

SEEDS = [42, 100, 2024, 7, 99]
F14 = list(config.FEATURE_NAMES)   # schema v4: the production contract
F13 = F14[:13]                     # schema v3
F7 = F14[:7]                       # schema v2
assert len(F14) == 14 and F14[-1] == "demand_last_7_days"

STEP_CENTS = 100                   # PriceOptimizer.DefaultPriceStep = 1.00
MAX_VOLUME_LOSS = 0.05             # PriceOptimizer.DefaultMaxVolumeLoss / Pricing:MaxVolumeLoss
EMERGENCY_CHANGE_FACTOR = 2.0      # PriceGuardrailService.EmergencyChangeFactor
EMERGENCY_CEILING = 1.5            # Product.DefaultEmergencyCeilingMultiplier

MODELS = [  # key, display name, features, kind
    ("RF14", "RF D — Schema v4 + монотонні обмеження (production)", F14, "rf"),
    ("RF13", "RF — Schema v3 (13 ознак) + монотонні", F13, "rf"),
    ("RF7", "RF — Schema v2 (7 ознак) + монотонні", F7, "rf"),
    ("GB14", "GradientBoostingRegressor", F14, "gb"),
    ("LR14", "LinearRegression (one-hot категорії)", F14, "lr"),
    ("NAIVE_LAST", "Наївний: попередній місяць", None, "naive"),
    ("NAIVE_MEAN3", "Наївний: середнє 3 міс.", None, "naive"),
]
PAIRS = [("RF14", "RF13", "v4 проти v3 (+demand_last_7_days)"), ("RF14", "RF7", "v4 проти v2 (+минулі продажі)"),
         ("RF14", "GB14", "RF D проти градієнтного бустингу"), ("RF14", "LR14", "RF D проти лінійної регресії"),
         ("RF14", "NAIVE_LAST", "RF D проти наївного (попередній місяць)"),
         ("RF14", "NAIVE_MEAN3", "RF D проти наївного (середнє 3 міс.)")]


if hasattr(sys.stdout, "reconfigure"):  # a redirected stdout on Windows defaults to cp1252
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")


def log(msg: str) -> None:
    print(msg, flush=True)


# ============================================================================== models
def make_model(kind: str, names: list[str], seed: int):
    if kind == "rf":
        cst = [config.MONOTONIC_CONSTRAINTS.get(n, 0) for n in names]
        return RandomForestRegressor(**{**RF_PARAMS, "random_state": seed, "monotonic_cst": cst})
    if kind == "gb":
        # fixed a priori, not tuned on the test months; subsample < 1 so the seed matters (stochastic gradient boosting)
        return GradientBoostingRegressor(n_estimators=300, learning_rate=0.05, max_depth=3, min_samples_leaf=20,
                                         subsample=0.8, random_state=seed)
    if kind == "lr":
        pre = ColumnTransformer([
            ("num", StandardScaler(), [f for f in names if f != "category_encoded"]),
            ("cat", OneHotEncoder(handle_unknown="ignore"), ["category_encoded"]),
        ])
        return make_pipeline(pre, LinearRegression())
    raise ValueError(kind)


def predictor(model, kind: str, names: list[str]):
    if kind == "lr":
        return lambda m: model.predict(pd.DataFrame(m, columns=names))
    return model.predict


# ============================================================================== optimizer mirror (C#, in integer cents)
def ceil_cents(x: float) -> int:
    return int(math.ceil(round(x * 100, 6)))


def floor_cents(x: float) -> int:
    return int(math.floor(round(x * 100, 6)))


def feasible_bounds(c: dict, emergency: bool) -> tuple[int, int, bool]:
    """PriceGuardrailService.ComputeFeasibleBounds, previous price = current price. Returns (lower, upper, feasible) in cents."""
    change = c["max_change"] * (EMERGENCY_CHANGE_FACTOR if emergency else 1.0)
    ceiling = c["max_price"] * (EMERGENCY_CEILING if emergency else 1.0)
    margin_floor = c["cost"] / (1 - c["min_margin"])
    p0 = c["current_price"]
    lower = ceil_cents(max(margin_floor, p0 * (1 - change), c["min_price"]))
    upper = floor_cents(min(p0 * (1 + change), ceiling))
    if lower > upper:
        fb = ceil_cents(margin_floor)
        return fb, fb, False
    return lower, upper, True


def search_grid(lower: int, upper: int, p0_cents: int) -> list[int]:
    """PriceOptimizer.SearchGrid: lower, every step up, the upper bound, plus the current price if inside."""
    points = {lower, upper}
    p = lower + STEP_CENTS
    while p < upper:
        points.add(p)
        p += STEP_CENTS
    if lower <= p0_cents <= upper:
        points.add(p0_cents)
    return sorted(points)


def classify(best: int, lower: int, upper: int, search_upper: int, feasible: bool) -> str:
    """PriceOptimizer.BindingBound."""
    if not feasible:
        return "Lower"
    if best == upper:
        return "Upper"
    if best == lower:
        return "Lower"
    if best == search_upper:
        return "VolumeCap"
    return "Interior"


def production_recommendation(c: dict, elasticity: float, emergency: bool) -> dict:
    """PriceOptimizer.OptimizePrice: profit per unit of forecast along d(p) = d(p0) * (p/p0)^e, raises capped by MaxVolumeLoss."""
    lower, upper, feasible = feasible_bounds(c, emergency)
    p0 = c["current_price"]
    p0c = int(round(p0 * 100))
    if emergency:
        search_upper = upper
    else:
        limit = p0 * (1 - MAX_VOLUME_LOSS) ** (1 / elasticity)
        search_upper = upper if limit * 100 >= upper else max(lower, floor_cents(limit))
    best, best_profit = lower, -math.inf
    for pc in search_grid(lower, search_upper, p0c):
        p = pc / 100
        profit = (p - c["cost"]) * (p / p0) ** elasticity
        if profit > best_profit:
            best, best_profit = pc, profit
    return {"price": best / 100, "bound": classify(best, lower, upper, search_upper, feasible),
            "multiplier": (best / 100 / p0) ** elasticity, "lower": lower / 100, "upper": upper / 100,
            "search_upper": search_upper / 100}


# ============================================================================== forest's own price response ("edge %")
def model_grid_edges(predict, base: pd.DataFrame, catalog: pd.DataFrame, names: list[str]) -> dict:
    """
    The original algorithm of spec section 6, inside the normal (+/-10%) feasible corridor: the MODEL is asked at every grid
    node (only `price` changes: the v4 contract has no other price-derived feature), profit = (p - cost) * d(p), first maximum
    wins. Reported without and with the 5% volume cap, the cap judged by the model itself: the search stops at the first node
    above the current price where the model's demand falls below 95% of its demand at the current price.
    """
    price_idx = names.index("price")
    blocks, meta = [], []
    for pid, row in base.iterrows():
        c = catalog.loc[pid].to_dict()
        lower, upper, feasible = feasible_bounds(c, emergency=False)
        p0c = int(round(c["current_price"] * 100))
        grid = search_grid(lower, upper, p0c)
        pts = sorted(set(grid) | {p0c})
        m = np.repeat(row[names].to_numpy(dtype=np.float32)[None, :], len(pts), axis=0)
        m[:, price_idx] = np.asarray(pts, dtype=np.float32) / 100
        blocks.append(m)
        meta.append((c["cost"], lower, upper, feasible, p0c, grid, pts))
    demand_all = np.clip(predict(np.vstack(blocks)), 0, None)

    counts = {"nocap": dict.fromkeys(("Lower", "Upper", "VolumeCap", "Interior"), 0),
              "cap": dict.fromkeys(("Lower", "Upper", "VolumeCap", "Interior"), 0)}
    zero_base, start = 0, 0
    for cost, lower, upper, feasible, p0c, grid, pts in meta:
        d_at = dict(zip(pts, demand_all[start:start + len(pts)]))
        start += len(pts)
        d0 = float(d_at[p0c])
        zero_base += d0 <= 1e-9
        # volume cap judged by the model: highest contiguous node above p0 keeping >= 95% of d0
        search_upper = upper
        if d0 > 1e-9:
            for pc in grid:
                if pc > p0c and d_at[pc] < (1 - MAX_VOLUME_LOSS) * d0:
                    search_upper = max(lower, max([g for g in grid if g < pc], default=lower))
                    break
        for key, top in (("nocap", upper), ("cap", search_upper)):
            best, best_profit = lower, -math.inf
            for pc in grid:
                if pc > top:
                    break
                profit = (pc / 100 - cost) * float(d_at[pc])
                if profit > best_profit:
                    best, best_profit = pc, profit
            counts[key][classify(best, lower, upper, top, feasible)] += 1
    n = len(meta)
    out = {"n_products": n, "zero_forecast_at_current_price": int(zero_base)}
    for key, c in counts.items():
        out[f"edge_pct_{key}"] = 100 * (c["Lower"] + c["Upper"]) / n
        out[f"any_limit_pct_{key}"] = 100 * (c["Lower"] + c["Upper"] + c["VolumeCap"]) / n
        for k, v in c.items():
            out[f"{k.lower()}_pct_{key}"] = 100 * v / n
    return out


# ============================================================================== one seed
def build_seed(panel: pd.DataFrame, seed: int):
    """Exactly train.py's order: one rng drives the feature table, then the product catalog."""
    rng = np.random.default_rng(seed)
    table, extras = features.build_feature_table(panel, rng)
    catalog = synthetic.generate_product_catalog(panel, rng).set_index("external_id")
    catalog["min_margin"] = catalog["min_margin_threshold"]
    catalog["max_change"] = catalog["max_price_change_percent"]
    table = table.sort_values(["product_id", "period"]).reset_index(drop=True)
    return table, extras, catalog


def latest_in_test(table: pd.DataFrame, cutoff: pd.Timestamp, catalog: pd.DataFrame) -> pd.DataFrame:
    latest = table.sort_values("period").groupby("product_id").tail(1).set_index("product_id")
    latest = latest[latest["period"] >= cutoff]
    return latest.loc[latest.index.intersection(catalog.index)]


def run_seed(panel: pd.DataFrame, seed: int) -> tuple[dict, dict]:
    table, extras, catalog = build_seed(panel, seed)
    cutoff = extras["cutoff"]
    train = (table["period"] < cutoff).to_numpy()
    test = ~train
    y = table[config.TARGET].to_numpy()
    y_train, y_test = y[train], y[test]
    base = latest_in_test(table, cutoff, catalog)

    out: dict = {"_split": {"cutoff": str(cutoff.date()), "n_train": int(train.sum()), "n_test": int(test.sum()),
                            "n_test_nonzero": int((y_test > 0).sum()), "n_skus": int(table["product_id"].nunique()),
                            "n_products_scored": int(len(base))}}
    fitted = {}
    for key, _, names, kind in MODELS:
        t = time.time()
        if kind == "naive":
            if key == "NAIVE_LAST":
                pred = table.groupby("product_id")[config.TARGET].shift(1).fillna(y_train.mean()).to_numpy()[test]
            else:
                pred = table["historical_avg_demand"].to_numpy()[test]
            row = {k: v for k, v in evaluate.regression_report(y_test, np.clip(pred, 0, None)).items()}
        else:
            model = make_model(kind, names, seed)
            if kind == "lr":
                model.fit(table.loc[train, names], y_train)
                pred = model.predict(table.loc[test, names])
            else:
                X = table[names].to_numpy(dtype=np.float32)
                model.fit(X[train], y_train)
                pred = model.predict(X[test])
            row = dict(evaluate.regression_report(y_test, np.clip(pred, 0, None)))
            row.update(model_grid_edges(predictor(model, kind, names), base, catalog, names))
            if kind == "rf":
                row["feature_importances"] = dict(zip(names, model.feature_importances_.tolist()))
            fitted[key] = model
        row["seconds"] = time.time() - t
        out[key] = row
    context = {"table": table, "extras": extras, "catalog": catalog, "base": base, "models": fitted}
    return out, context


# ============================================================================== seed-42 = production model check
def production_parity(ctx: dict) -> dict:
    meta = json.loads((MODEL_DIR / "model_meta.json").read_text(encoding="utf-8"))
    onnx_path = MODEL_DIR / "demand_forecast_model.onnx"
    payload = onnx_path.read_bytes()
    table, cutoff = ctx["table"], ctx["extras"]["cutoff"]
    X_test = table.loc[table["period"] >= cutoff, F14].to_numpy(dtype=np.float32)
    sess = ort.InferenceSession(str(onnx_path), providers=["CPUExecutionProvider"])
    onnx_pred = sess.run(None, {config.ONNX_INPUT_NAME: X_test})[0].ravel()
    rf_pred = ctx["models"]["RF14"].predict(X_test)
    products_csv = pd.read_csv(config.PROCESSED_DIR / "products.csv").set_index("external_id")
    same_catalog = bool(np.allclose(products_csv.loc[ctx["catalog"].index, "cost"], ctx["catalog"]["cost"]))
    return {
        "production_model_version": meta["model_version"],
        "onnx_sha256_prefix": hashlib.sha256(payload).hexdigest()[:8],
        "onnx_hash_matches_version": meta["model_version"].endswith(hashlib.sha256(payload).hexdigest()[:8]),
        "max_abs_diff_seed42_rf_vs_production_onnx": float(np.abs(onnx_pred - rf_pred).max()),
        "production_meta_mae": meta["metrics"]["random_forest"]["mae"],
        "seed42_catalog_equals_products_csv": same_catalog,
        "elasticity_overall": meta["price_elasticity"]["overall"],
        "elasticity_test_months": meta["price_elasticity"]["test_months"],
    }


# ============================================================================== emergency deficit simulation
def deficit_simulation(ctx: dict) -> dict:
    meta = json.loads((MODEL_DIR / "model_meta.json").read_text(encoding="utf-8"))
    el = meta["price_elasticity"]
    catalog, base, model = ctx["catalog"], ctx["base"], ctx["models"]["RF14"]
    X = base[F14].to_numpy(dtype=np.float32).copy()
    X[:, 0] = catalog.loc[base.index, "current_price"].to_numpy(dtype=np.float32)   # forecast at the current price
    d0 = np.clip(model.predict(X), 0, None)

    rows = []
    for (pid, _), demand0 in zip(base.iterrows(), d0):
        c = catalog.loc[pid].to_dict()
        e = float(el["by_category"].get(c["category"], el["overall"]))
        normal = production_recommendation(c, e, emergency=False)
        crisis = production_recommendation(c, e, emergency=True)
        rows.append({"product_id": pid, "category": c["category"], "elasticity": e, "cost": c["cost"], "p0": c["current_price"],
                     "min_margin": c["min_margin"], "d0": float(demand0),
                     **{f"n_{k}": v for k, v in normal.items()}, **{f"e_{k}": v for k, v in crisis.items()}})
    df = pd.DataFrame(rows)

    def summary(prefix: str) -> dict:
        price = df[f"{prefix}_price"]
        change = (price / df["p0"] - 1) * 100
        units = df["d0"] * df[f"{prefix}_multiplier"]
        profit_new = (price - df["cost"]) * units
        profit_old = (df["p0"] - df["cost"]) * df["d0"]
        unit_ratio = (price - df["cost"]) * df[f"{prefix}_multiplier"] / (df["p0"] - df["cost"])
        margin = (price - df["cost"]) / price
        bounds = df[f"{prefix}_bound"].value_counts()
        share = lambda k: float(100 * bounds.get(k, 0) / len(df))  # noqa: E731
        return {
            "n_products": int(len(df)),
            "mean_change_pct": float(change.mean()), "median_change_pct": float(change.median()),
            "std_change_pct": float(change.std(ddof=1)), "min_change_pct": float(change.min()), "max_change_pct": float(change.max()),
            "raises_pct": float(100 * (change > 1e-9).mean()), "cuts_pct": float(100 * (change < -1e-9).mean()),
            "lower_pct": share("Lower"), "upper_pct": share("Upper"), "volume_cap_pct": share("VolumeCap"),
            "interior_pct": share("Interior"), "edge_pct": share("Lower") + share("Upper"),
            "any_limit_pct": share("Lower") + share("Upper") + share("VolumeCap"),
            "expected_units_change_pct": float(100 * (units.sum() / df["d0"].sum() - 1)),
            "expected_revenue_change_pct": float(100 * ((price * units).sum() / (df["p0"] * df["d0"]).sum() - 1)),
            "expected_gross_profit_change_pct_portfolio": float(100 * (profit_new.sum() / profit_old.sum() - 1)),
            "expected_gross_profit_change_pct_mean_per_sku": float(100 * (unit_ratio - 1).mean()),
            "expected_gross_profit_change_pct_median_per_sku": float(100 * (unit_ratio - 1).median()),
            "min_margin_after_pct": float(100 * margin.min()),
            "margin_floor_violations": int((margin < df["min_margin"] - 1e-6).sum()),
        }

    normal, crisis = summary("n"), summary("e")
    capped = df["n_bound"] == "VolumeCap"
    unblocked = capped & (df["e_price"] > df["n_price"] + 1e-9)
    return {
        "normal": normal, "emergency": crisis,
        "volume_cap_binding_normal": int(capped.sum()),
        "volume_cap_unblocked_in_emergency": int(unblocked.sum()),
        "emergency_raise_beyond_normal_10pct": int(((df["e_price"] / df["p0"] - 1) > 0.10 + 1e-9).sum()),
        "forecast_total_units_at_current_price": float(df["d0"].sum()),
        "elasticity_used": {"overall": el["overall"], "categories": int(df["category"].nunique()),
                            "median": float(df["elasticity"].median()), "min": float(df["elasticity"].min()),
                            "max": float(df["elasticity"].max())},
        "parameters": {"max_change_normal": 0.10, "max_change_emergency": 0.20, "ceiling_multiplier": EMERGENCY_CEILING,
                       "max_volume_loss_normal": MAX_VOLUME_LOSS, "volume_cap_emergency": "off", "min_margin": 0.15,
                       "price_step": 1.00},
    }


# ============================================================================== ONNX benchmark (.NET)
def write_bench_input(ctx: dict, path: Path) -> int:
    """All 1 916 SKUs: production catalog (seed 42 = products.csv), latest-month feature vector, category elasticity."""
    meta = json.loads((MODEL_DIR / "model_meta.json").read_text(encoding="utf-8"))
    el = meta["price_elasticity"]
    table, catalog = ctx["table"], ctx["catalog"]
    latest = table.sort_values("period").groupby("product_id").tail(1).set_index("product_id")
    products = []
    for pid, row in latest.iterrows():
        c = catalog.loc[pid]
        vec = row[F14].to_numpy(dtype=np.float32)
        vec[0] = np.float32(c["current_price"])
        products.append({"id": pid, "category": c["category"], "cost": round(float(c["cost"]), 2),
                         "min_price": round(float(c["min_price"]), 2), "max_price": round(float(c["max_price"]), 2),
                         "current_price": round(float(c["current_price"]), 2), "min_margin": float(c["min_margin_threshold"]),
                         "max_change": float(c["max_price_change_percent"]),
                         "elasticity": float(el["by_category"].get(c["category"], el["overall"])),
                         "features": [float(v) for v in vec]})
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps({"model_path": str(MODEL_DIR / "demand_forecast_model.onnx"),
                                "model_version": meta["model_version"], "products": products}), encoding="utf-8")
    return len(products)


def run(cmd: list[str], timeout: int) -> subprocess.CompletedProcess:
    log("  $ " + " ".join(cmd))
    return subprocess.run(cmd, cwd=REPO, capture_output=True, text=True, encoding="utf-8", errors="replace", timeout=timeout)


def onnx_benchmark(ctx: dict) -> dict:
    inp, outp = BENCH_DIR / "input" / "catalog_1916.json", BENCH_DIR / "output" / "onnx_results.json"
    n = write_bench_input(ctx, inp)
    log(f"  benchmark input: {n} SKUs -> {inp}")
    outp.parent.mkdir(parents=True, exist_ok=True)
    build = run(["dotnet", "build", str(BENCH_DIR / "OnnxBenchmark.csproj"), "-c", "Release", "-nologo", "-v", "q"], 900)
    if build.returncode != 0:
        raise RuntimeError("benchmark build failed:\n" + build.stdout[-4000:] + build.stderr[-4000:])
    dll = BENCH_DIR / "bin" / "Release" / "net8.0" / "OnnxBenchmark.dll"
    proc = subprocess.Popen(["dotnet", str(dll), str(inp), str(outp)], cwd=REPO, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                            text=True, encoding="utf-8", errors="replace")
    for line in proc.stdout:  # stream progress
        log("  " + line.rstrip())
    if proc.wait() != 0:
        raise RuntimeError("benchmark run failed")
    return json.loads(outp.read_text(encoding="utf-8"))


def xunit_perf_test() -> dict:
    """The repository's own non-functional test (RecalculationPerformanceTests, 10k synthetic SKUs, real model, Release)."""
    res = run(["dotnet", "test", "tests/Infrastructure.IntegrationTests", "-c", "Release", "-nologo",
               "--filter", "FullyQualifiedName~RecalculationPerformanceTests", "--logger", "console;verbosity=detailed"], 1800)
    text = res.stdout + res.stderr
    m = re.search(r"(\d+) SKUs on (\d+) logical cores: ([\d.,]+)s \((\d+) generated, (\d+) failed\)", text)
    return {"exit_code": res.returncode, "passed": res.returncode == 0 and m is not None,
            "skus": int(m.group(1)) if m else None, "logical_cores": int(m.group(2)) if m else None,
            "seconds": float(m.group(3).replace(",", ".")) if m else None, "generated": int(m.group(4)) if m else None,
            "failed": int(m.group(5)) if m else None, "tail": text[-1500:] if not m else None}


def hardware() -> dict:
    ps = ("$c=Get-CimInstance Win32_Processor | Select-Object -First 1 Name,NumberOfCores,NumberOfLogicalProcessors,MaxClockSpeed;"
          "$m=Get-CimInstance Win32_ComputerSystem | Select-Object TotalPhysicalMemory,Model,Manufacturer;"
          "$o=Get-CimInstance Win32_OperatingSystem | Select-Object Caption,Version,BuildNumber;"
          "$p=(powercfg /getactivescheme) -join ' ';"
          "@{cpu=$c;mem=$m;os=$o;power=$p} | ConvertTo-Json -Depth 3")
    info: dict = {"python": platform.python_version(), "numpy": np.__version__, "pandas": pd.__version__,
                  "scikit_learn": sklearn.__version__, "scipy": scipy.__version__, "onnxruntime_python": ort.__version__}
    try:
        raw = json.loads(subprocess.run(["powershell", "-NoProfile", "-Command", ps], capture_output=True, text=True,
                                        timeout=60).stdout)
        info.update({"cpu": raw["cpu"]["Name"].strip(), "physical_cores": raw["cpu"]["NumberOfCores"],
                     "logical_cores": raw["cpu"]["NumberOfLogicalProcessors"], "max_clock_mhz": raw["cpu"]["MaxClockSpeed"],
                     "ram_gb": round(raw["mem"]["TotalPhysicalMemory"] / 2 ** 30, 1),
                     "machine": f'{raw["mem"]["Manufacturer"]} {raw["mem"]["Model"]}'.strip(),
                     "os": f'{raw["os"]["Caption"]} ({raw["os"]["Version"]})', "power_plan": raw["power"].strip()})
    except Exception as exc:  # noqa: BLE001
        info["hardware_error"] = str(exc)
    try:
        info["dotnet_sdk"] = subprocess.run(["dotnet", "--version"], capture_output=True, text=True, timeout=60).stdout.strip()
    except Exception:  # noqa: BLE001
        pass
    return info


# ============================================================================== statistics and report
def ms(values) -> tuple[float, float]:
    a = np.asarray(list(values), dtype=float)
    return float(a.mean()), float(a.std(ddof=1)) if len(a) > 1 else 0.0


def fmt(values, digits: int) -> str:
    values = list(values)
    if not values:
        return "—"
    m, s = ms(values)
    return f"{m:.{digits}f} ± {s:.{digits}f}"


def aggregate(runs: list[dict]) -> dict:
    agg: dict = {"models": {}, "paired": [], "importances": []}
    metrics = ["mae", "rmse", "r2", "mape_pct_nonzero", "wape_pct", "edge_pct_nocap", "edge_pct_cap", "any_limit_pct_cap",
               "upper_pct_nocap", "volumecap_pct_cap"]
    for key, name, names, _ in MODELS:
        agg["models"][key] = {"name": name, "n_features": len(names) if names else None}
        for m in metrics:
            vals = [r[key][m] for r in runs if m in r[key]]
            if vals:
                mean, sd = ms(vals)
                agg["models"][key][m] = {"mean": mean, "std": sd, "values": vals}
    n = len(runs)
    tcrit = float(stats.t.ppf(0.975, n - 1)) if n > 1 else float("nan")
    for a, b, label in PAIRS:
        row = {"a": a, "b": b, "label": label}
        for m in ("mae", "rmse", "r2", "mape_pct_nonzero"):
            d = [r[a][m] - r[b][m] for r in runs]
            mean, sd = ms(d)
            half = tcrit * sd / math.sqrt(n) if n > 1 else float("nan")
            p = float(stats.ttest_1samp(d, 0.0).pvalue) if n > 1 and sd > 0 else float("nan")
            row[m] = {"mean": mean, "std": sd, "ci95": [mean - half, mean + half], "p_value_paired_t": p, "values": d}
        row["wins_lower_mae"] = sum(r[a]["mae"] < r[b]["mae"] for r in runs)
        row["wins_higher_r2"] = sum(r[a]["r2"] > r[b]["r2"] for r in runs)
        agg["paired"].append(row)
    for f in F14:
        mean, sd = ms(100 * r["RF14"]["feature_importances"][f] for r in runs)
        agg["importances"].append({"feature": f, "mean_pct": mean, "std_pct": sd})
    agg["importances"].sort(key=lambda x: -x["mean_pct"])
    return agg


def render_markdown(res: dict) -> str:
    runs, agg, split = res["runs"], res["aggregate"], res["runs"][0]["_split"]
    seeds = ", ".join(map(str, res["seeds"]))
    L: list[str] = []
    add = L.append
    add("# Розділ 4 — результати експериментів (Schema v4, модель rf-v4-8c67e80e)\n")
    add(f"Згенеровано: {res['generated_at']} · скрипт `experiments/run_section4_v4_benchmarks.py` · зерна: {seeds} · "
        f"значення: середнє ± вибіркове стандартне відхилення (ddof = 1, n = {len(runs)}).\n")

    add("## 4.0 Дані, розбиття та відтворюваність\n")
    par = res.get("production_parity", {})
    add("| Параметр | Значення |\n|---|---|")
    add(f"| Набір даних | Olist (реальні продажі й ціни) + синтетичний шар (ціни конкурентів, запас, собівартість) |")
    add(f"| Активних SKU (≥ {config.MIN_UNITS_PER_PRODUCT} проданих од.) | {split['n_skus']} |")
    add(f"| Гранулярність | товар × календарний місяць, нульові місяці між першим і останнім продажем заповнені |")
    add(f"| Часове розбиття | перші {config.TRAIN_FRACTION:.0%} календарних місяців — навчання, тест з {split['cutoff']} |")
    add(f"| Навчальна / тестова вибірка | {split['n_train']} / {split['n_test']} товаро-місяців "
        f"(з попитом > 0 у тесті: {split['n_test_nonzero']}) |")
    add(f"| Товарів для оцінки рекомендацій | {split['n_products_scored']} (останній місяць кожного SKU у тестовому періоді) |")
    add(f"| Ознаки (14, порядок контракту) | `{', '.join(F14)}` |")
    add(f"| Гіперпараметри RF | n_estimators=300, max_depth=None, min_samples_leaf=10, max_features=0.6, "
        f"monotonic_cst={[config.MONOTONIC_CONSTRAINTS.get(f, 0) for f in F14]} |")
    if par:
        add(f"| Перевірка зерна 42 = виробнича модель | {par['production_model_version']}: max |RF(42) − ONNX| = "
            f"{par['max_abs_diff_seed42_rf_vs_production_onnx']:.1e}; хеш ONNX збігається: "
            f"{'так' if par['onnx_hash_matches_version'] else 'НІ'}; каталог = products.csv: "
            f"{'так' if par['seed42_catalog_equals_products_csv'] else 'НІ'} |")
    add("")

    add("## 4.1 E1. Точність прогнозу попиту на тестовій вибірці\n")
    add("| Модель | Ознак | MAE ↓ | RMSE ↓ | R² ↑ | MAPE, % ↓ (y > 0) | WAPE, % ↓ |")
    add("|---|:-:|---:|---:|---:|---:|---:|")
    for key, name, names, _ in MODELS:
        col = lambda m: [r[key][m] for r in runs]  # noqa: E731
        add(f"| {name} | {len(names) if names else '—'} | {fmt(col('mae'), 3)} | {fmt(col('rmse'), 3)} | {fmt(col('r2'), 3)} | "
            f"{fmt(col('mape_pct_nonzero'), 1)} | {fmt(col('wape_pct'), 1)} |")
    add("")
    add("### Парні різниці (перша − друга модель, ті самі зерна й ті самі синтетичні ознаки)\n")
    add("| Порівняння | ΔMAE (95% ДІ) | ΔRMSE | ΔR² (95% ДІ) | ΔMAPE, п.п. | p (парний t, MAE) | краща MAE |")
    add("|---|---:|---:|---:|---:|---:|---:|")
    for p in agg["paired"]:
        mae, r2 = p["mae"], p["r2"]
        add(f"| {p['a']} − {p['b']}: {p['label']} | {mae['mean']:+.3f} ± {mae['std']:.3f} [{mae['ci95'][0]:+.3f}; {mae['ci95'][1]:+.3f}] | "
            f"{p['rmse']['mean']:+.3f} ± {p['rmse']['std']:.3f} | {r2['mean']:+.3f} ± {r2['std']:.3f} [{r2['ci95'][0]:+.3f}; {r2['ci95'][1]:+.3f}] | "
            f"{p['mape_pct_nonzero']['mean']:+.1f} ± {p['mape_pct_nonzero']['std']:.1f} | {mae['p_value_paired_t']:.3g} | "
            f"{p['wins_lower_mae']}/{len(runs)} |")
    add("\nВід'ємна ΔMAE / ΔRMSE і додатна ΔR² — на користь першої моделі. 95% ДІ: t-розподіл, n − 1 = "
        f"{len(runs) - 1} ступенів свободи.\n")

    add("### RF D (Schema v4) за зернами\n")
    add("| Зерно | MAE | RMSE | R² | MAPE, % (y > 0) | На межі коридору, % (без / з обмеженням 5%) |")
    add("|---:|---:|---:|---:|---:|---:|")
    for s, r in zip(res["seeds"], runs):
        x = r["RF14"]
        add(f"| {s} | {x['mae']:.3f} | {x['rmse']:.3f} | {x['r2']:.3f} | {x['mape_pct_nonzero']:.1f} | "
            f"{x['edge_pct_nocap']:.1f} / {x['edge_pct_cap']:.1f} |")
    add("")

    add("## 4.2 E2. Ціновий відгук моделі: частка оптимумів на межі коридору\n")
    add("Алгоритм розділу 6 специфікації: модель запитується в кожному вузлі сітки (крок 1,00) у допустимому коридорі "
        "`[max(маржа, −10%, MinPrice); min(+10%, MaxPrice)]`, прибуток = (p − c)·d(p). Змінюється лише ознака `price` "
        "(інших ціново-залежних ознак у контракті v4 немає). Обмеження 5% оцінюється самою моделлю: пошук зупиняється на першому "
        "вузлі вище поточної ціни, де прогноз падає нижче 95% прогнозу за поточною ціною.\n")
    add("| Модель | На межі коридору, % (без обмеження) | з них на верхній, % | На межі коридору, % (з обмеженням 5%) | "
        "Зупинено обмеженням 5%, % | Будь-яке обмеження, % (з 5%) |")
    add("|---|---:|---:|---:|---:|---:|")
    for key, name, names, kind in MODELS:
        if kind == "naive":
            continue
        col = lambda m: [r[key][m] for r in runs]  # noqa: E731
        add(f"| {name} | {fmt(col('edge_pct_nocap'), 1)} | {fmt(col('upper_pct_nocap'), 1)} | {fmt(col('edge_pct_cap'), 1)} | "
            f"{fmt(col('volumecap_pct_cap'), 1)} | {fmt(col('any_limit_pct_cap'), 1)} |")
    add("\nЦе діагностика того, чому виробничий оптимізатор (з v3) не бере ціновий ефект із лісу, а рухається вздовж виміряної "
        "еластичності категорії: див. 4.3.\n")

    add("### Важливість ознак RF D (MDI, `feature_importances_`), %\n")
    add("| # | Ознака | Важливість, % (середнє ± std) |")
    add("|---:|---|---:|")
    for i, imp in enumerate(agg["importances"], 1):
        add(f"| {i} | `{imp['feature']}` | {imp['mean_pct']:.2f} ± {imp['std_pct']:.2f} |")
    add("")

    d = res.get("deficit")
    if d:
        n, e = d["normal"], d["emergency"]
        add("## 4.3 Симуляція режиму воєнного дефіциту (Emergency Deficit Guardrails)\n")
        add(f"Виробничий оптимізатор (`PriceOptimizer` + `PriceGuardrailService`), модель зерна 42 (= rf-v4-8c67e80e), "
            f"{n['n_products']} товарів тестового періоду, еластичність категорії (медіана {d['elasticity_used']['median']:.2f}, "
            f"діапазон {d['elasticity_used']['min']:.2f}…{d['elasticity_used']['max']:.2f}).\n")
        add("| Показник | Штатний режим | Режим дефіциту |")
        add("|---|---:|---:|")
        rows = [
            ("Макс. зміна за крок", "±10%", "±20%"),
            ("Стеля ціни", "MaxPrice", f"MaxPrice × {EMERGENCY_CEILING}"),
            ("Обмеження падіння обсягу", "≤ 5%", "вимкнено"),
            ("Контроль мінімальної маржі (15%)", "так", "так"),
            ("Середня рекомендована зміна ціни, %", f"{n['mean_change_pct']:+.2f}", f"{e['mean_change_pct']:+.2f}"),
            ("Медіана зміни ціни, %", f"{n['median_change_pct']:+.2f}", f"{e['median_change_pct']:+.2f}"),
            ("Діапазон зміни, %", f"{n['min_change_pct']:+.2f} … {n['max_change_pct']:+.2f}",
             f"{e['min_change_pct']:+.2f} … {e['max_change_pct']:+.2f}"),
            ("Частка підвищень / знижень, %", f"{n['raises_pct']:.1f} / {n['cuts_pct']:.1f}", f"{e['raises_pct']:.1f} / {e['cuts_pct']:.1f}"),
            ("На межі коридору (нижня + верхня), %", f"{n['edge_pct']:.1f}", f"{e['edge_pct']:.1f}"),
            ("Зупинено обмеженням обсягу 5%, %", f"{n['volume_cap_pct']:.1f}", f"{e['volume_cap_pct']:.1f}"),
            ("Внутрішній оптимум, %", f"{n['interior_pct']:.1f}", f"{e['interior_pct']:.1f}"),
            ("Очікувана зміна обсягу продажів, %", f"{n['expected_units_change_pct']:+.2f}", f"{e['expected_units_change_pct']:+.2f}"),
            ("Очікувана зміна виручки, %", f"{n['expected_revenue_change_pct']:+.2f}", f"{e['expected_revenue_change_pct']:+.2f}"),
            ("Очікуваний приріст валового прибутку (портфель), %", f"{n['expected_gross_profit_change_pct_portfolio']:+.2f}",
             f"{e['expected_gross_profit_change_pct_portfolio']:+.2f}"),
            ("Приріст валового прибутку на SKU (середнє / медіана), %",
             f"{n['expected_gross_profit_change_pct_mean_per_sku']:+.2f} / {n['expected_gross_profit_change_pct_median_per_sku']:+.2f}",
             f"{e['expected_gross_profit_change_pct_mean_per_sku']:+.2f} / {e['expected_gross_profit_change_pct_median_per_sku']:+.2f}"),
            ("Мінімальна маржа після рекомендації, %", f"{n['min_margin_after_pct']:.1f}", f"{e['min_margin_after_pct']:.1f}"),
            ("Порушень мінімальної маржі", f"{n['margin_floor_violations']}", f"{e['margin_floor_violations']}"),
        ]
        for r in rows:
            add(f"| {r[0]} | {r[1]} | {r[2]} |")
        add(f"\nУ штатному режимі обмеження обсягу 5% визначило ціну для **{d['volume_cap_binding_normal']}** з {n['n_products']} товарів; "
            f"у режимі дефіциту рекомендація для **{d['volume_cap_unblocked_in_emergency']}** з них стала вищою за цю межу. "
            f"Підвищення понад штатні +10%: {d['emergency_raise_beyond_normal_10pct']} товарів.\n")
        add("Очікувані обсяг і прибуток: d(p) = d̂_RF(p₀)·(p/p₀)^e, де d̂_RF — прогноз лісу за поточною ціною. Сама рекомендована "
            "ціна від прогнозу лісу не залежить (лише від собівартості, еластичності та меж), ліс визначає обсяг і абсолютний прибуток.\n")

    o = res.get("onnx")
    if o:
        env, hw = o["environment"], res["environment"]
        add("## 4.4 Швидкодія інференсу ONNX у .NET (`Microsoft.ML.OnnxRuntime`)\n")
        add("### Середовище вимірювання\n")
        add("| Параметр | Значення |\n|---|---|")
        for k, v in (("Процесор", hw.get("cpu")), ("Фізичних / логічних ядер", f"{hw.get('physical_cores')} / {hw.get('logical_cores')}"),
                     ("Макс. частота, МГц", hw.get("max_clock_mhz")), ("ОЗП, ГБ", hw.get("ram_gb")), ("Комп'ютер", hw.get("machine")),
                     ("ОС", hw.get("os")), ("Схема живлення", hw.get("power_plan")), (".NET runtime", env["framework"]),
                     (".NET SDK", hw.get("dotnet_sdk")), ("ONNX Runtime (native / NuGet)", f"{env['onnxruntime']} / {env['onnxruntime_nuget']}"),
                     ("Конфігурація збірки", env["configuration"]), ("Server GC", env["server_gc"]),
                     ("Сесія", env["session"]), ("Модель", env["model_version"])):
            add(f"| {k} | {v} |")
        add("")
        lat, thr = o["latency_default_session"], o["throughput_parallel_default_session"]
        lat1, thr1 = o["latency_intra_op_1"], o["throughput_parallel_intra_op_1"]
        add("### Один виклик `PredictDemand(float[14])` (після прогріву JIT і сесії)\n")
        add("| Сесія | Середнє, мкс | Медіана, мкс | p95, мкс | p99, мкс | Викликів/с (1 потік) | "
            f"Викликів/с ({thr['threads']} потоків) |")
        add("|---|---:|---:|---:|---:|---:|---:|")
        add(f"| За замовчуванням (виробнича) | {lat['us_mean']:.1f} | {lat['us_median']:.1f} | {lat['us_p95']:.1f} | {lat['us_p99']:.1f} | "
            f"{lat['calls_per_second']:,.0f} | {thr['calls_per_second']:,.0f} |")
        add(f"| IntraOpNumThreads = 1 | {lat1['us_mean']:.1f} | {lat1['us_median']:.1f} | {lat1['us_p95']:.1f} | {lat1['us_p99']:.1f} | "
            f"{lat1['calls_per_second']:,.0f} | {thr1['calls_per_second']:,.0f} |")
        add(f"\nЛатентність: {lat['calls']:,} послідовних викликів; пропускна здатність: {thr['calls']:,} викликів, "
            f"`Parallel.For`, {thr['repeats']} повтори.\n")
        add("### Повний перерахунок каталогу (інференс + оптимізація + guardrail; без БД)\n")
        add("| SKU | Алгоритм | Потоків | Викликів моделі | Викликів / SKU | Час, с (середнє ± std, 5 повторів) | мкс / виклик | SKU/с |")
        add("|---:|---|---:|---:|---:|---:|---:|---:|")
        for c in o["catalog"]:
            algo = "виробничий (1 виклик/SKU + еластичність)" if c["mode"] == "production" else "сітка розд. 6 (виклик у кожному вузлі)"
            add(f"| {c['skus']:,} | {algo} | {c['threads']} | {c['model_calls']:,} | {c['calls_per_sku']:.2f} | "
                f"{c['seconds_mean']:.3f} ± {c['seconds_std']:.3f} | {c['us_per_call']:.1f} | {c['skus_per_second']:,.0f} |")
        add("\n10 000 SKU = 1 916 реальних SKU, повторених циклічно з масштабуванням цін на випадковий множник [0,9; 1,1] (seed 42).\n")
        x = res.get("xunit")
        if x:
            if x.get("passed"):
                add(f"Перехресна перевірка — наявний тест `RecalculationPerformanceTests` (Release, синтетичні 10 000 SKU, "
                    f"`RecalculateAllPricesUseCase` з `RecommendationGenerator`): **{x['seconds']:.1f} с** на {x['logical_cores']} "
                    f"логічних ядрах, {x['generated']} рекомендацій, {x['failed']} помилок.\n")
            else:
                add(f"Тест `RecalculationPerformanceTests` не пройшов або не дав результату (код {x['exit_code']}).\n")

    add("## 4.5 Відхилення від постановки завдання (і чому)\n")
    for note in res["notes"]:
        add(f"- {note}")
    add("")
    return "\n".join(L)


NOTES = [
    "Перелік ознак у постановці (`demand_prev_period`, `demand_rolling_std`, `price_to_competitor_ratio`, `price_to_hist_ratio`, "
    "`margin_ratio`, `zero_demand_streak`) не збігається з виробничим контрактом Schema v4. Використано реальний контракт "
    "(`config.FEATURE_NAMES` = `FeatureVector.Names` у C#, перевіряється тестом): `demand_lag1..3`, `demand_mean6`, "
    "`months_since_first_sale`, `active_share3`, `demand_last_7_days` замість названих. Саме на ньому навчена модель rf-v4-8c67e80e.",
    "Ціново-залежних ознак-відношень у контракті немає, тому на вузлах сітки змінюється лише `price` (як `PriceOptimizer.WithPrice` у C#).",
    "Виробничий оптимізатор із Schema v3 викликає ліс ОДИН раз на SKU (за поточною ціною) і рухається вздовж виміряної еластичності "
    "категорії (рішення власника від 2026-11-04). ≈ 24 виклики на SKU відповідають лише початковому алгоритму розділу 6; заміряно обидва варіанти.",
    "Зерно змінює і синтетичний шар (ціни конкурентів, запас, собівартість), і випадковість моделі — як у `evaluation_suite.py`; "
    "реальні дані й розбиття фіксовані, тому std недооцінює реальну мінливість. LinearRegression детермінована: її розкид — лише від синтетичного шару.",
    "GradientBoostingRegressor не підтримує `monotonic_cst`, тому він без обмежень; гіперпараметри задано апріорі (300 дерев, lr 0,05, "
    "глибина 3, min_samples_leaf 20, subsample 0,8), без підбору на тесті.",
    "Гіперпараметри RF (min_samples_leaf) колись обиралися з оглядом на тестовий період, що дає RF невелику перевагу в порівнянні.",
]


def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("--skip-dotnet", action="store_true", help="skip the .NET ONNX benchmark")
    ap.add_argument("--skip-xunit", action="store_true", help="skip the existing xUnit 10k-SKU test")
    ap.add_argument("--seeds", type=lambda s: [int(x) for x in s.split(",")], default=SEEDS,
                    help="comma-separated seeds (must include 42); default 42,100,2024,7,99")
    args = ap.parse_args()
    seeds = args.seeds
    if 42 not in seeds:
        raise SystemExit("seed 42 (the production model) is required")

    started = time.time()
    res: dict = {"generated_at": datetime.now(timezone.utc).isoformat(timespec="seconds"), "seeds": seeds,
                 "feature_names": F14, "rf_params": {k: v for k, v in RF_PARAMS.items() if k != "monotonic_cst"},
                 "monotonic_cst": [config.MONOTONIC_CONSTRAINTS.get(f, 0) for f in F14], "notes": NOTES}
    res["environment"] = hardware()
    log(f"environment: {res['environment'].get('cpu')}, {res['environment'].get('logical_cores')} logical cores")

    panel = data_prep.build_monthly_panel(data_prep.load_olist_sales())
    log(f"panel: {panel['product_id'].nunique()} SKUs, {len(panel)} product-months")

    runs, ctx42 = [], None
    for seed in seeds:
        t = time.time()
        out, ctx = run_seed(panel, seed)
        runs.append(out)
        if seed == 42:
            ctx42 = ctx
        log(f"seed {seed:4d} ({time.time() - t:5.0f}s)  " + "  ".join(
            f"{k}: MAE {out[k]['mae']:.3f} R2 {out[k]['r2']:.3f}" for k, *_ in MODELS[:5]))
        res["runs"] = runs
        OUT_JSON.write_text(json.dumps(res, indent=2, ensure_ascii=False), encoding="utf-8")
    res["aggregate"] = aggregate(runs)

    log("checking seed 42 against the production ONNX model ...")
    res["production_parity"] = production_parity(ctx42)
    log(f"  {res['production_parity']}")

    log("emergency deficit simulation ...")
    res["deficit"] = deficit_simulation(ctx42)
    log(f"  normal: {res['deficit']['normal']['mean_change_pct']:+.2f}%  emergency: {res['deficit']['emergency']['mean_change_pct']:+.2f}%")
    OUT_JSON.write_text(json.dumps(res, indent=2, ensure_ascii=False), encoding="utf-8")

    if not args.skip_dotnet:
        log(".NET ONNX benchmark ...")
        res["onnx"] = onnx_benchmark(ctx42)
        OUT_JSON.write_text(json.dumps(res, indent=2, ensure_ascii=False), encoding="utf-8")
    if not args.skip_xunit:
        log("xUnit RecalculationPerformanceTests ...")
        res["xunit"] = xunit_perf_test()
        log(f"  {res['xunit']}")

    res["total_seconds"] = time.time() - started
    OUT_JSON.write_text(json.dumps(res, indent=2, ensure_ascii=False), encoding="utf-8")
    OUT_MD.write_text(render_markdown(res), encoding="utf-8")
    log(f"done in {res['total_seconds'] / 60:.1f} min -> {OUT_MD}")


if __name__ == "__main__":
    main()
