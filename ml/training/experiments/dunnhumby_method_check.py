"""
Does the production method hold up on data with real price changes? Separate experiment: production stays on Olist.

"Breakfast at the Frat" (dunnhumby Source Files, free for research and non-commercial use): 58 products in 4 grocery categories,
79 stores, 156 weeks, with shelf price, base price and promotion flags. dunnhumby describes it as a "representation" of sales and
"(nearly) real-world" data. The file is not in the repository: download it from https://www.dunnhumby.com/source-files/ and extract
it under ml/data/raw/dunnhumby. Needs `pip install openpyxl`, which production training does not.

The same code runs on both datasets, the same way:
  1. accuracy: Random Forest with the same hyperparameters, past-sales features and 70/30 temporal split. Competitor price and stock
     are left out for dunnhumby rather than invented, so that dataset has fewer inputs, plus one extra run with its promotion flags.
  2. elasticity: pricepred_ml.elasticity on the training months, then the same estimate on the test months as a stability check.
     For dunnhumby also with promotions controlled, and split into regular-price changes and temporary discounts.
  3. back-test on the test months: when a product's price really moved, how well does each option predict the change in its sales?
     Options: no effect, measured elasticity, the forest's own price effect. Market moves are removed first (category-period mean).
  4. where recommendations land under production's rules (+/-10% corridor, 15% margin floor, 5% volume limit). Neither dataset has
     real costs, so this is shown for two synthetic cost ranges: the result is only as good as that assumption.

    cd ml/training && ../.venv/Scripts/python -I -u experiments/dunnhumby_method_check.py [path-to-xlsx] [monthly_seeds] [weekly_seeds]
"""
from __future__ import annotations

import json
import sys
import time
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))

import numpy as np
import pandas as pd
from sklearn.ensemble import RandomForestRegressor

from pricepred_ml import config, data_prep, elasticity, evaluate, features
from pricepred_ml.train import RF_PARAMS

OUT = Path(__file__).with_name("dunnhumby_method_check_results.json")
DEFAULT_XLSX = config.REPO_ROOT / "ml/data/raw/dunnhumby/dunnhumby_Breakfast-at-the-Frat/dunnhumby - Breakfast at the Frat.xlsx"
RF = {k: v for k, v in RF_PARAMS.items() if k not in ("monotonic_cst", "random_state")}

COMMON = ["price", "seasonality", "category_encoded", "historical_avg_price", "historical_avg_demand",
          "demand_lag1", "demand_lag2", "demand_lag3", "demand_mean6", "months_since_first_sale", "active_share3"]
PROMO = ["feature", "display", "tpr_only"]
MIN_MOVE = 0.05         # back-test: a price change of at least this size (log), so noise in the average price does not count


def log(msg: str) -> None:
    print(msg, flush=True)


# ------------------------------------------------------------------------------------------------ data

def load_transactions(path: Path) -> pd.DataFrame:
    """The spreadsheet takes minutes to parse, so the parsed table is kept next to it (under ml/data/raw, not tracked by git)."""
    cache = path.with_suffix(".parsed.csv")
    if cache.exists():
        raw = pd.read_csv(cache, parse_dates=["WEEK_END_DATE"])
    else:
        raw = pd.read_excel(path, sheet_name="dh Transaction Data", header=1)
        raw.to_csv(cache, index=False)
    products = pd.read_excel(path, sheet_name="dh Products Lookup", header=1)[["UPC", "CATEGORY"]]
    raw = raw.merge(products, on="UPC", how="left")
    raw.columns = [c.lower() for c in raw.columns]
    raw = raw[(raw["price"] > 0) & raw["price"].notna() & raw["units"].notna() & raw["base_price"].notna()]
    raw["product_id"] = raw["store_num"].astype(str) + "-" + raw["upc"].astype(str)
    return raw


def build_panel(raw: pd.DataFrame, monthly: bool) -> pd.DataFrame:
    """
    One row per store-product per period from its first to its last sale, like Olist's panel: gaps are zero sales with the last known
    price carried forward. Monthly rows use the unit-weighted price, and a promotion flag is the share of the month's weeks with it.
    """
    d = raw.copy()
    d["period"] = d["week_end_date"].dt.to_period("M").dt.to_timestamp() if monthly else d["week_end_date"]
    d["base_spend"] = d["base_price"] * d["units"]
    agg = d.groupby(["product_id", "period"]).agg(
        demand=("units", "sum"), spend=("spend", "sum"), base_spend=("base_spend", "sum"),
        shelf=("price", "mean"), base=("base_price", "mean"), category=("category", "first"),
        feature=("feature", "mean"), display=("display", "mean"), tpr_only=("tpr_only", "mean")).reset_index()
    sold = agg["demand"] > 0
    agg["price"] = (agg["spend"] / agg["demand"]).where(sold, agg["shelf"])
    agg["base_price"] = (agg["base_spend"] / agg["demand"]).where(sold, agg["base"])

    span = agg.groupby("product_id")["period"].agg(first="min", last="max")
    periods = np.sort(agg["period"].unique())
    grid = pd.MultiIndex.from_product([span.index, periods], names=["product_id", "period"]).to_frame(index=False)
    grid = grid.merge(span, left_on="product_id", right_index=True)
    grid = grid[(grid["period"] >= grid["first"]) & (grid["period"] <= grid["last"])].drop(columns=["first", "last"])
    panel = grid.merge(agg[["product_id", "period", "demand", "price", "base_price", "feature", "display", "tpr_only"]], on=["product_id", "period"], how="left")
    panel = panel.sort_values(["product_id", "period"]).reset_index(drop=True)
    panel["demand"] = panel["demand"].fillna(0.0).astype(float)
    panel[PROMO] = panel[PROMO].fillna(0.0)
    panel[["price", "base_price"]] = panel.groupby("product_id")[["price", "base_price"]].ffill()
    panel["category"] = panel["product_id"].map(agg.groupby("product_id")["category"].first())
    return panel


def add_common_features(panel: pd.DataFrame, cutoff: pd.Timestamp) -> pd.DataFrame:
    season = data_prep.seasonality_by_month(panel, cutoff)
    codes = features.encode_categories(panel["category"])
    t = panel.copy()
    t["seasonality"] = t["period"].dt.month.map(season)
    t["category_encoded"] = t["category"].map(codes)
    t = features.add_lag_features(features.add_history_features(t))
    if t[COMMON].isna().any().any():
        raise ValueError("NaN in the common features")
    return t


# ------------------------------------------------------------------------------------------------ models

def fit_forest(t: pd.DataFrame, cols: list[str], train: np.ndarray, seed: int) -> RandomForestRegressor:
    constraint = [config.MONOTONIC_CONSTRAINTS.get(c, 0) for c in cols]
    return RandomForestRegressor(**RF, random_state=seed, monotonic_cst=constraint).fit(t.loc[train, cols].to_numpy(dtype=np.float32), t.loc[train, "demand"])


def accuracy_block(t: pd.DataFrame, feature_sets: dict[str, list[str]], train: np.ndarray, seeds: list[int]) -> tuple[dict, RandomForestRegressor, list[str]]:
    test = ~train
    y = t["demand"].to_numpy(dtype=float)
    block: dict = {
        "baseline: mean of the training months": evaluate.regression_report(y[test], np.full(test.sum(), y[train].mean())),
        "baseline: same as last period": evaluate.regression_report(y[test], t.loc[test, "demand_lag1"].to_numpy()),
    }
    model, cols = None, []
    for name, cols in feature_sets.items():
        runs = []
        for seed in seeds:
            t0 = time.time()
            model = fit_forest(t, cols, train, seed)
            runs.append(evaluate.regression_report(y[test], model.predict(t.loc[test, cols].to_numpy(dtype=np.float32))))
            log(f"    {name}, seed {seed}: R2 {runs[-1]['r2']:.3f} ({time.time() - t0:.0f}s)")
        block[f"forest: {name}"] = {k: float(np.mean([r[k] for r in runs])) for k in runs[0]}
    return block, model, cols


def fe_multi(df: pd.DataFrame, xcols: list[str]) -> dict[str, dict[str, float]]:
    """Log demand on several regressors, with product and category-period fixed effects and errors clustered by product."""
    d = df.copy()
    d["cat_period"] = d["category"].astype(str) + d["period"].astype(str)
    w = elasticity.within(d, ["lq"] + xcols, ["product_id", "cat_period"])
    X, y = w[xcols].to_numpy(), w["lq"].to_numpy()
    xtx_inv = np.linalg.inv(X.T @ X)
    beta = xtx_inv @ X.T @ y
    scores = pd.DataFrame(X * (y - X @ beta)[:, None]).groupby(d["product_id"].to_numpy()).sum().to_numpy()
    cov = xtx_inv @ (scores.T @ scores) @ xtx_inv
    return {c: {"coef": float(b), "se": float(s)} for c, b, s in zip(xcols, beta, np.sqrt(np.diag(cov)))}


def elasticity_block(t: pd.DataFrame, cutoff: pd.Timestamp, promotions: bool) -> tuple[dict, dict]:
    measured = elasticity.estimate(t[["product_id", "period", "category", "price", "demand"]], cutoff)
    sold = t[t["demand"] > 0].copy()
    sold["lq"], sold["lp"] = np.log(sold["demand"]), np.log(sold["price"])
    change = sold.groupby("product_id")["lp"].diff().dropna().abs()
    block = {
        "share_of_price_moves_over_5pct": float((change > MIN_MOVE).mean()),
        "share_of_price_moves_over_1pct": float((change > 0.01).mean()),
        "train": measured["overall_raw"], "train_se": measured["overall_se"], "train_rows": measured["rows"],
        "test": measured["test_months"], "test_se": measured["test_months_se"], "test_rows": measured["test_rows"],
        "by_category": measured["by_category"], "details": measured["details"],
    }
    if promotions:
        before = sold[sold["period"] < cutoff].copy()
        block["train_with_promotions_controlled"] = fe_multi(before, ["lp"] + PROMO)
        before["regular_price"] = np.log(before["base_price"])
        before["discount_depth"] = before["lp"] - before["regular_price"]
        block["train_regular_price_vs_discount"] = fe_multi(before, ["regular_price", "discount_depth"] + PROMO)
    return block, measured


def backtest(t: pd.DataFrame, model: RandomForestRegressor, cols: list[str], measured: dict, cutoff: pd.Timestamp) -> dict:
    """Test months only. Actual = the change in log units against the previous period, net of its category's average change that period."""
    d = t.sort_values(["product_id", "period"]).copy()
    d["row"] = np.arange(len(d))
    prev = d.groupby("product_id")
    d["prev_demand"], d["prev_price"] = prev["demand"].shift(1), prev["price"].shift(1)
    d = d[(d["demand"] > 0) & (d["prev_demand"] > 0)].copy()
    d["dq"] = np.log(d["demand"] / d["prev_demand"])
    d["dp"] = np.log(d["price"] / d["prev_price"])
    d["actual"] = d["dq"] - d.groupby(["category", "period"])["dq"].transform("mean")
    moved = d[(d["period"] >= cutoff) & (d["dp"].abs() >= MIN_MOVE)]

    X = moved[cols].to_numpy(dtype=np.float32)
    at_old = X.copy()
    at_old[:, cols.index("price")] = moved["prev_price"].to_numpy(dtype=np.float32)
    floor = 0.01    # a forest prediction can be 0; log needs a floor, about one unit per hundred periods
    forest_effect = np.log(np.maximum(model.predict(X), floor)) - np.log(np.maximum(model.predict(at_old), floor))
    e = moved["category"].map(measured["by_category"]).fillna(measured["overall"]).to_numpy()
    options = {"no effect": np.zeros(len(moved)), "measured elasticity": e * moved["dp"].to_numpy(), "forest's price effect": forest_effect}

    actual = moved["actual"].to_numpy()
    out: dict = {"price_moves": int(len(moved)), "median_abs_move": float(moved["dp"].abs().median())}
    for name, predicted in options.items():
        row = {"mae": float(np.abs(actual - predicted).mean())}
        if predicted.std() > 1e-9:
            # 1.0 = the predicted effect has the right size; below 1 it overstates, above 1 it understates
            row["calibration_slope"] = float(np.polyfit(predicted, actual, 1)[0])
            row["correlation"] = float(np.corrcoef(predicted, actual)[0, 1])
            row["implied_elasticity_median"] = float(np.median(predicted / moved["dp"].to_numpy()))
        out[name] = row
    return out


def where_prices_land(latest: pd.DataFrame, measured: dict, cost_range: tuple[float, float], seed: int = 1,
                      band: float = 0.10, floor: float = 0.15, limit: float = 0.05) -> dict:
    """The optimizer's rule, on a fine grid: best profit along the elasticity, capped by the corridor and the volume limit."""
    rng = np.random.default_rng(seed)
    e = latest["category"].map(measured["by_category"]).fillna(measured["overall"]).to_numpy()
    cost = rng.uniform(*cost_range, len(latest))      # as a share of the current price, which is taken as 1 below
    decided = {"volume limit": 0, "corridor top": 0, "profit peak": 0, "corridor bottom": 0}
    changes = []
    for c, elast in zip(cost, e):
        low, high = max(1 - band, c / (1 - floor)), 1 + band
        if low > high:
            continue
        cap = max(low, min(high, (1 - limit) ** (1 / elast)))
        grid = np.append(np.arange(low, cap, 0.002), cap)
        best = grid[((grid - c) * grid ** elast).argmax()]
        changes.append(best - 1)
        if abs(best - low) < 1e-9:
            decided["corridor bottom"] += 1
        elif abs(best - high) < 1e-9:
            decided["corridor top"] += 1
        elif abs(best - cap) < 1e-9:
            decided["volume limit"] += 1
        else:
            decided["profit peak"] += 1
    n = max(len(changes), 1)
    changes = np.array(changes)
    return {**{k: 100 * v / n for k, v in decided.items()}, "raises_pct": float((changes > 1e-6).mean() * 100),
            "cuts_pct": float((changes < -1e-6).mean() * 100), "median_change_pct": float(np.median(changes) * 100),
            "products": n, "skipped_infeasible": int(len(latest) - len(changes))}


def run_dataset(name: str, t: pd.DataFrame, feature_sets: dict[str, list[str]], cutoff: pd.Timestamp, seeds: list[int], promotions: bool) -> dict:
    log(f"\n=== {name}: {t['product_id'].nunique()} products, {len(t)} rows, test from {str(cutoff)[:10]}")
    train = (t["period"] < cutoff).to_numpy()
    accuracy, model, cols = accuracy_block(t, feature_sets, train, seeds)
    block, measured = elasticity_block(t, cutoff, promotions)
    latest = t.sort_values("period").groupby("product_id").tail(1)
    return {
        "products": int(t["product_id"].nunique()), "rows": int(len(t)), "train_rows": int(train.sum()), "test_rows": int((~train).sum()),
        "mean_demand": float(t["demand"].mean()), "zero_share": float((t["demand"] == 0).mean()), "accuracy": accuracy, "elasticity": block,
        "backtest": backtest(t, model, cols, measured, cutoff),
        "recommendations": {f"cost {int(a * 100)}-{int(b * 100)}% of price": where_prices_land(latest, measured, (a, b)) for a, b in ((0.50, 0.75), (0.75, 0.85))},
    }


def summarize(results: dict) -> None:
    for name, r in results.items():
        log(f"\n=== {name}: {r['products']} products, {r['rows']} rows, mean demand {r['mean_demand']:.1f}, zero rows {r['zero_share'] * 100:.0f}%")
        for model, m in r["accuracy"].items():
            log(f"  {model:48s} MAE {m['mae']:8.3f}  RMSE {m['rmse']:8.3f}  R2 {m['r2']:6.3f}  WAPE {m['wape_pct']:5.1f}%  MAPE {m['mape_pct_nonzero']:5.1f}%")
        e = r["elasticity"]
        log(f"  price moves: over 1% in {e['share_of_price_moves_over_1pct'] * 100:.0f}% of periods, over 5% in {e['share_of_price_moves_over_5pct'] * 100:.0f}%")
        log(f"  elasticity: train {e['train']:.2f} (se {e['train_se']:.2f}), test {e['test']:.2f} (se {e['test_se']:.2f}); by category " + ", ".join(f"{k} {v:.2f}" for k, v in sorted(e["by_category"].items(), key=lambda kv: kv[1])[:6]))
        if "train_with_promotions_controlled" in e:
            c = e["train_with_promotions_controlled"]["lp"]
            s = e["train_regular_price_vs_discount"]
            log(f"    promotions controlled: {c['coef']:.2f} (se {c['se']:.2f}); regular price {s['regular_price']['coef']:.2f} (se {s['regular_price']['se']:.2f}), discount depth {s['discount_depth']['coef']:.2f} (se {s['discount_depth']['se']:.2f})")
        b = r["backtest"]
        log(f"  back-test, {b['price_moves']} real price moves (median {b['median_abs_move'] * 100:.0f}%):")
        for option in ("no effect", "measured elasticity", "forest's price effect"):
            o = b[option]
            log(f"    {option:24s} MAE {o['mae']:.3f}" + (f"  calibration {o['calibration_slope']:.2f}  correlation {o['correlation']:.3f}  implied elasticity {o['implied_elasticity_median']:.2f}" if "correlation" in o else ""))
        for scenario, w in r["recommendations"].items():
            log(f"  {scenario:24s} volume limit {w['volume limit']:5.1f}%  corridor top {w['corridor top']:5.1f}%  profit peak {w['profit peak']:5.1f}%  corridor bottom {w['corridor bottom']:5.1f}%  raises {w['raises_pct']:5.1f}%  cuts {w['cuts_pct']:5.1f}%  median {w['median_change_pct']:+.1f}%")


def main() -> None:
    path = Path(sys.argv[1]) if len(sys.argv) > 1 else DEFAULT_XLSX
    monthly_seeds = list(range(1, (int(sys.argv[2]) if len(sys.argv) > 2 else 3) + 1))
    weekly_seeds = list(range(1, (int(sys.argv[3]) if len(sys.argv) > 3 else 1) + 1))
    results: dict = {}

    def save() -> None:
        OUT.write_text(json.dumps(results, indent=2), encoding="utf-8")

    panel = data_prep.build_monthly_panel(data_prep.load_olist_sales())
    table, extras = features.build_feature_table(panel, np.random.default_rng(config.SEED))
    results["Olist, product per month"] = run_dataset("Olist", table, {"production features": config.FEATURE_NAMES}, extras["cutoff"], monthly_seeds, promotions=False)
    save()

    raw = load_transactions(path)
    log(f"dunnhumby: {len(raw)} rows, {raw['product_id'].nunique()} store-products, {raw['upc'].nunique()} products, {raw['store_num'].nunique()} stores")
    for label, monthly, seeds in (("dunnhumby, store-product per month", True, monthly_seeds), ("dunnhumby, store-product per week", False, weekly_seeds)):
        panel_d = build_panel(raw, monthly)
        cutoff = data_prep.temporal_split_cutoff(panel_d["period"])
        t = add_common_features(panel_d, cutoff)
        sets = {"same inputs": COMMON, "same inputs + promotion flags": COMMON + PROMO}
        results[label] = run_dataset(label, t, sets, cutoff, seeds, promotions=True)
        save()

    summarize(results)
    log(f"\nwrote {OUT.name}")


if __name__ == "__main__":
    main()
