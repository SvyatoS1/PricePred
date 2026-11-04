"""
Can the demand model be made better, honestly? Offline experiment; production is untouched.

Part 1, accuracy. Random Forest (the settled model) with richer leak-free features from the real Olist tables: demand lags,
product age, market and category momentum, trailing reviews, freight, sellers, static product attributes. Target transforms are
compared too. Candidates are RANKED ON A VALIDATION SLICE (last 25% of the training months); the real test months are reported
alongside and never used to choose. Same panel, same 70/30 temporal split as evaluation_suite.py.

Part 2, price response. The RF compares products with each other, so "price" mostly means "which kind of product". This measures
what actually happens when ONE product's price moves: log-log regression with product and category-month fixed effects (and
first differences as a check), on TRAINING months, per category with shrinkage towards the overall value.

Part 3, recommendations. Replicates the optimizer's corridor with demand = RF baseline at the current price x (p/p0)^elasticity
and reports where the best price lands, for the current synthetic costs (50-75% of price) and for other margin assumptions.

    cd ml/training && ../.venv/Scripts/python -u experiments/model_improvement.py [n_seeds]
"""
from __future__ import annotations

import json
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

import numpy as np
import pandas as pd
from sklearn.ensemble import HistGradientBoostingRegressor, RandomForestRegressor

from pricepred_ml import config, data_prep, evaluate, features, synthetic

OUT = Path(__file__).with_name("model_improvement_results.json")
BASE = config.FEATURE_NAMES
LAGS = ["lag1", "lag2", "lag3", "mean6", "age_months", "active_share3"]
MARKET = ["market_lag1", "market_growth", "category_lag1", "category_growth", "share_of_category"]
REAL = ["review_mean", "review_count", "freight_ratio", "sellers3", "weight_g", "volume_cm3", "photos", "description_len"]
SETS = {"production (7)": BASE, "+lags": BASE + LAGS, "+lags+market": BASE + LAGS + MARKET, "+lags+market+real": BASE + LAGS + MARKET + REAL}
RF = dict(n_estimators=300, min_samples_leaf=10, max_features=0.6, n_jobs=-1)


def log(msg: str) -> None:
    print(msg, flush=True)


def load_sales_with_extras() -> pd.DataFrame:
    d = config.OLIST_DIR
    items = pd.read_csv(d / "olist_order_items_dataset.csv", usecols=["order_id", "product_id", "seller_id", "price", "freight_value"])
    orders = pd.read_csv(d / "olist_orders_dataset.csv", usecols=["order_id", "order_status", "order_purchase_timestamp"], parse_dates=["order_purchase_timestamp"])
    orders = orders[orders["order_status"].isin(config.VALID_ORDER_STATUSES)]
    sales = items.merge(orders, on="order_id")
    sales["period"] = sales["order_purchase_timestamp"].dt.to_period("M").dt.to_timestamp()
    return sales


def add_real_features(table: pd.DataFrame, sales: pd.DataFrame) -> pd.DataFrame:
    """Everything here uses months strictly BEFORE the row's month, or attributes that do not change."""
    d = config.OLIST_DIR
    t = table.sort_values(["product_id", "period"]).reset_index(drop=True)
    by = t.groupby("product_id")["demand"]
    t["lag1"] = by.shift(1).fillna(0)
    t["lag2"] = by.shift(2).fillna(0)
    t["lag3"] = by.shift(3).fillna(0)
    t["mean6"] = by.transform(lambda s: s.shift(1).rolling(6, min_periods=1).mean()).fillna(0)
    t["age_months"] = t.groupby("product_id").cumcount()
    t["active_share3"] = by.transform(lambda s: (s.shift(1) > 0).astype(float).rolling(3, min_periods=1).mean()).fillna(0)

    # market and category momentum, from ALL sales (not only the modelled products)
    category = pd.read_csv(d / "olist_products_dataset.csv", usecols=["product_id", "product_category_name"])
    translate = pd.read_csv(d / "product_category_name_translation.csv")
    category = category.merge(translate, on="product_category_name", how="left")
    s = sales.merge(category[["product_id", "product_category_name_english"]], on="product_id", how="left")
    s["category"] = s["product_category_name_english"].fillna(config.UNKNOWN_CATEGORY)
    market = s.groupby("period").size()
    months = pd.date_range(market.index.min(), market.index.max(), freq="MS")
    market = market.reindex(months, fill_value=0)
    t["market_lag1"] = t["period"].map(market.shift(1)).fillna(0)
    t["market_growth"] = t["period"].map((market.shift(1) / market.shift(4).replace(0, np.nan))).fillna(1.0)
    cat = s.groupby(["category", "period"]).size().unstack(0).reindex(months).fillna(0)
    lag1 = cat.shift(1).stack().rename("category_lag1")
    growth = (cat.shift(1) / cat.shift(4).replace(0, np.nan)).stack(future_stack=True).rename("category_growth")
    t = t.merge(lag1.rename_axis(["period", "category"]).reset_index(), on=["period", "category"], how="left")
    t = t.merge(growth.rename_axis(["period", "category"]).reset_index(), on=["period", "category"], how="left")
    t["category_lag1"] = t["category_lag1"].fillna(0)
    t["category_growth"] = t["category_growth"].fillna(1.0)
    t["share_of_category"] = t["lag1"] / t["category_lag1"].replace(0, np.nan)
    t["share_of_category"] = t["share_of_category"].fillna(0)

    # reviews exist only once they were written: dated by creation, counted from the following month on
    reviews = pd.read_csv(d / "olist_order_reviews_dataset.csv", usecols=["order_id", "review_score", "review_creation_date"], parse_dates=["review_creation_date"])
    r = reviews.merge(sales[["order_id", "product_id"]].drop_duplicates(), on="order_id")
    r["period"] = r["review_creation_date"].dt.to_period("M").dt.to_timestamp()
    monthly = r.groupby(["product_id", "period"])["review_score"].agg(["sum", "count"]).reset_index()
    t = t.merge(monthly, on=["product_id", "period"], how="left").fillna({"sum": 0, "count": 0}).sort_values(["product_id", "period"])
    cum_sum = t.groupby("product_id")["sum"].transform(lambda x: x.shift(1).cumsum())
    cum_count = t.groupby("product_id")["count"].transform(lambda x: x.shift(1).cumsum())
    t["review_count"] = cum_count.fillna(0)
    t["review_mean"] = (cum_sum / cum_count.replace(0, np.nan)).fillna(4.0)
    t = t.drop(columns=["sum", "count"])

    # freight relative to price, and how many sellers offered the product, over the prior 3 months
    m = sales.groupby(["product_id", "period"]).agg(freight=("freight_value", "mean"), sellers=("seller_id", "nunique")).reset_index()
    t = t.merge(m, on=["product_id", "period"], how="left").sort_values(["product_id", "period"])
    t["freight_prior"] = t.groupby("product_id")["freight"].transform(lambda x: x.shift(1).rolling(3, min_periods=1).mean())
    t["freight_ratio"] = (t["freight_prior"] / t["historical_avg_price"]).fillna(0.2)
    t["sellers3"] = t.groupby("product_id")["sellers"].transform(lambda x: x.shift(1).rolling(3, min_periods=1).max()).fillna(1)
    t = t.drop(columns=["freight", "sellers", "freight_prior"])

    attrs = pd.read_csv(d / "olist_products_dataset.csv")
    attrs["volume_cm3"] = attrs["product_length_cm"] * attrs["product_height_cm"] * attrs["product_width_cm"]
    attrs = attrs.rename(columns={"product_weight_g": "weight_g", "product_photos_qty": "photos", "product_description_lenght": "description_len"})
    t = t.merge(attrs[["product_id", "weight_g", "volume_cm3", "photos", "description_len"]], on="product_id", how="left")
    for col in ["weight_g", "volume_cm3", "photos", "description_len"]:
        t[col] = t[col].fillna(t[col].median())
    return t.sort_values(["product_id", "period"]).reset_index(drop=True)


def constraints(columns: list[str]) -> list[int]:
    return [config.MONOTONIC_CONSTRAINTS.get(c, 0) for c in columns]


def fit_predict(t, cols, fit, target_mode, seed):
    """target_mode: 'raw' demand, 'log' log1p(demand), 'level' demand / (mean3 + 1), multiplied back after predicting."""
    X = t[cols].to_numpy(dtype=np.float32)
    y = t["demand"].to_numpy(dtype=float)
    level = t["historical_avg_demand"].to_numpy(dtype=float) + 1
    target = {"raw": y, "log": np.log1p(y), "level": y / level}[target_mode]
    model = RandomForestRegressor(**RF, random_state=seed, monotonic_cst=constraints(cols)).fit(X[fit], target[fit])
    p = model.predict(X)
    return {"raw": p, "log": np.expm1(p), "level": p * level}[target_mode], model


def price_response(panel: pd.DataFrame, cutoff) -> dict:
    sold = panel[panel["demand"] > 0].copy()   # the realised price exists only in months with sales
    sold["lq"] = np.log(sold["demand"])
    sold["lp"] = np.log(sold["price"])
    train, test = sold[sold["period"] < cutoff], sold[sold["period"] >= cutoff]

    change = sold.sort_values(["product_id", "period"]).groupby("product_id")["lp"].diff().dropna().abs()
    variation = {"months_with_change_over_1pct": float((change > 0.01).mean()), "months_with_change_over_5pct": float((change > 0.05).mean()), "median_abs_change": float(change.median())}

    overall, se, n = fe_slope(train)
    test_slope, test_se, test_n = fe_slope(test)

    # first differences between consecutive sale months, as an independent check
    tr = train.sort_values(["product_id", "period"])
    gap = tr.groupby("product_id")["period"].diff().dt.days
    dq, dp = tr.groupby("product_id")["lq"].diff(), tr.groupby("product_id")["lp"].diff()
    keep = gap.le(31) & dp.abs().gt(0.001)
    fd = float(np.polyfit(dp[keep], dq[keep], 1)[0])

    per_category = {}
    between = 0.5 ** 2     # prior spread of true category elasticities around the overall value
    for name, group in train.groupby("category"):
        b, s, rows = fe_slope(group)
        weight = between / (between + s ** 2) if np.isfinite(s) and np.isfinite(b) else 0.0
        per_category[name] = {"raw": b, "se": s, "rows": rows, "shrunk": float(weight * b + (1 - weight) * overall) if weight else overall}
    return {"variation": variation, "overall": overall, "se": se, "rows": n, "test_months": test_slope, "test_se": test_se, "test_rows": test_n,
            "first_difference": fd, "per_category": per_category}


def where_optimum_lands(latest: pd.DataFrame, baseline: np.ndarray, elasticity: np.ndarray, cost_ratio: np.ndarray, band: float = 0.10) -> dict:
    """Same corridor as the optimizer: +/-band around the current price, never below the 15% margin floor; 1.00 price step."""
    edge_up, edge_down, interior = 0, 0, 0
    changes = []
    for price, d0, e, c_ratio in zip(latest["price"].to_numpy(), baseline, elasticity, cost_ratio):
        cost = price * c_ratio
        low, high = max(price * (1 - band), cost / 0.85), price * (1 + band)
        if low > high:
            continue
        grid = np.unique(np.concatenate([np.arange(low, high, 1.0), [low, price, high]]))
        grid = grid[(grid >= low) & (grid <= high)]
        profit = (grid - cost) * max(d0, 1e-6) * (grid / price) ** e
        best = grid[profit.argmax()]
        changes.append(best / price - 1)
        if best >= high - 1e-9:
            edge_up += 1
        elif best <= low + 1e-9:
            edge_down += 1
        else:
            interior += 1
    n = max(edge_up + edge_down + interior, 1)
    changes = np.array(changes)
    return {"upper_edge_pct": 100 * edge_up / n, "lower_edge_pct": 100 * edge_down / n, "interior_pct": 100 * interior / n,
            "raise_pct": float((changes > 0.001).mean() * 100), "lower_pct": float((changes < -0.001).mean() * 100), "median_change_pct": float(np.median(changes) * 100)}


def main() -> None:
    seeds = list(range(1, (int(sys.argv[1]) if len(sys.argv) > 1 else 3) + 1))
    sales = load_sales_with_extras()
    panel = data_prep.build_monthly_panel(data_prep.load_olist_sales())
    results: dict = {"seeds": seeds, "accuracy": {}}
    runs: dict[str, list[dict]] = {}
    last_table = None
    for seed in seeds:
        t0 = time.time()
        table, extras = features.build_feature_table(panel, np.random.default_rng(seed))
        cutoff = extras["cutoff"]
        t = add_real_features(table, sales)
        assert not t[BASE + LAGS + MARKET + REAL].isna().any().any()
        periods = t["period"]
        train = (periods < cutoff).to_numpy()
        months = np.sort(periods[train].unique())
        val_start = months[int(len(months) * 0.75)]
        fit_early = (periods < val_start).to_numpy()
        val = train & ~fit_early
        test = ~train
        y = t["demand"].to_numpy(dtype=float)

        candidates = [(f"RF {name}", cols, "raw") for name, cols in SETS.items()]
        full = SETS["+lags+market+real"]
        candidates += [("RF all, log target", full, "log"), ("RF all, level-scaled target", full, "level")]
        for name, cols, mode in candidates:
            early, _ = fit_predict(t, cols, fit_early, mode, seed)
            final, model = fit_predict(t, cols, train, mode, seed)
            row = {"val": evaluate.regression_report(y[val], early[val]), "test": evaluate.regression_report(y[test], final[test])}
            frame = t.loc[test, ["category", "period"]].assign(y=y[test], p=final[test]).groupby(["category", "period"])[["y", "p"]].sum()
            row["test_category_month_r2"] = float(1 - ((frame.y - frame.p) ** 2).sum() / ((frame.y - frame.y.mean()) ** 2).sum())
            runs.setdefault(name, []).append(row)
            if seed == seeds[0] and name == "RF +lags+market+real":
                results["importances"] = dict(sorted(zip(cols, map(float, model.feature_importances_)), key=lambda kv: -kv[1])[:12])

        # for reference only: a stronger model class on the same features (the spec settles on RF)
        hgb = HistGradientBoostingRegressor(loss="poisson", max_iter=300, learning_rate=0.05, min_samples_leaf=20, random_state=seed)
        hgb.fit(t.loc[train, full], y[train])
        runs.setdefault("(reference) gradient boosting, all features", []).append({"val": {}, "test": evaluate.regression_report(y[test], hgb.predict(t.loc[test, full]))})

        last_table = (t, cutoff, train)
        log(f"seed {seed} done in {time.time() - t0:.0f}s")

    def mean(rows, part, key):
        values = [r[part][key] for r in rows if key in r.get(part, {})]
        return float(np.mean(values)) if values else float("nan")

    log(f"\n{'candidate':46s} {'val MAE':>8s} {'val RMSE':>9s} | {'test MAE':>8s} {'RMSE':>6s} {'R2':>6s} {'WAPE%':>6s} {'MAPE%':>6s} {'cat-month R2':>12s}")
    for name, rows in runs.items():
        summary = {f"{p}_{k}": mean(rows, p, k) for p in ("val", "test") for k in ("mae", "rmse", "r2", "wape_pct", "mape_pct_nonzero")}
        summary["test_category_month_r2"] = float(np.mean([r.get("test_category_month_r2", np.nan) for r in rows]))
        results["accuracy"][name] = summary
        log(f"{name:46s} {summary['val_mae']:8.3f} {summary['val_rmse']:9.3f} | {summary['test_mae']:8.3f} {summary['test_rmse']:6.3f} {summary['test_r2']:6.3f} {summary['test_wape_pct']:6.1f} {summary['test_mape_pct_nonzero']:6.1f} {summary['test_category_month_r2']:12.3f}")
    log("\nmost important features: " + ", ".join(f"{k} {v:.3f}" for k, v in results["importances"].items()))

    # ---------------------------------------------------------------- real price response
    t, cutoff, train = last_table
    pr = price_response(panel, cutoff)
    results["price_response"] = pr
    log(f"\nprice changes month to month: over 1% in {pr['variation']['months_with_change_over_1pct'] * 100:.0f}% of cases, over 5% in {pr['variation']['months_with_change_over_5pct'] * 100:.0f}%, median {pr['variation']['median_abs_change'] * 100:.2f}%")
    log(f"within-product elasticity, training months: {pr['overall']:.2f} (se {pr['se']:.2f}, {pr['rows']} product-months); first differences {pr['first_difference']:.2f}")
    log(f"same estimate on the TEST months only:      {pr['test_months']:.2f} (se {pr['test_se']:.2f}, {pr['test_rows']} product-months)")
    shrunk = sorted(((v["shrunk"], k, v["raw"], v["se"], v["rows"]) for k, v in pr["per_category"].items()))
    log("categories, most to least price-sensitive (shrunk, raw, se, rows):")
    for s, k, raw, se, rows in shrunk[:6] + shrunk[-4:]:
        log(f"  {k:32s} {s:6.2f} {raw:6.2f} {se:6.2f} {rows:6d}")

    # ---------------------------------------------------------------- where recommendations land
    latest = t.sort_values("period").groupby("product_id").tail(1)
    model = RandomForestRegressor(**RF, random_state=seeds[0], monotonic_cst=constraints(BASE)).fit(t.loc[train, BASE].to_numpy(dtype=np.float32), t.loc[train, "demand"])
    baseline = model.predict(latest[BASE].to_numpy(dtype=np.float32))
    elasticity = latest["category"].map(lambda c: pr["per_category"].get(c, {"shrunk": pr["overall"]})["shrunk"]).to_numpy(dtype=float)
    rng = np.random.default_rng(seeds[0])
    scenarios = {
        "measured elasticity, current costs (50-75% of price)": rng.uniform(0.50, 0.75, len(latest)),
        "measured elasticity, cost 75-85% of price": rng.uniform(0.75, 0.85, len(latest)),
    }
    results["recommendations"] = {}
    log("\nwhere the best price lands (corridor +/-10%):")
    for name, cost in scenarios.items():
        r = where_optimum_lands(latest, baseline, elasticity, cost)
        results["recommendations"][name] = r
        log(f"  {name:56s} up {r['upper_edge_pct']:5.1f}%  inside {r['interior_pct']:5.1f}%  down {r['lower_edge_pct']:5.1f}%  median change {r['median_change_pct']:+.1f}%")

    OUT.write_text(json.dumps(results, indent=2, default=str), encoding="utf-8")
    log(f"\nwrote {OUT.name}")


if __name__ == "__main__":
    main()
