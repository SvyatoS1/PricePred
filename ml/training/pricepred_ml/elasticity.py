"""
Measures how demand for ONE product reacts when ITS price moves, per category.

The Random Forest compares products with each other, so inside it "price" mostly means "which kind of product". This is a
log-log regression with product and category-month fixed effects instead: a product's own over-time changes, net of what happened
to its category that month. Estimated on TRAINING months only. Categories are shrunk towards the overall value according to how
precise their own estimate is, and categories with too little data simply use the overall value.

Olist prices were not set as experiments, so this is an observational estimate, not a causal one.
"""
from __future__ import annotations

import numpy as np
import pandas as pd

from . import config


def within(df: pd.DataFrame, value_cols: list[str], groups: list[str], rounds: int = 30) -> pd.DataFrame:
    """Two-way fixed effects by alternating projections."""
    out = df[value_cols].astype(float).copy()
    for _ in range(rounds):
        for g in groups:
            out = out - out.groupby(df[g]).transform("mean")
    return out


def fe_slope(df: pd.DataFrame) -> tuple[float, float, int]:
    """Elasticity from within-product changes, net of the category's month. Returns (slope, clustered se, rows)."""
    d = df.copy()
    d["cat_month"] = d["category"].astype(str) + d["period"].astype(str)
    w = within(d, ["lq", "lp"], ["product_id", "cat_month"])
    x, y = w["lp"].to_numpy(), w["lq"].to_numpy()
    sxx = (x * x).sum()
    if sxx < 1e-9 or len(d) < 30:
        return float("nan"), float("inf"), len(d)
    b = (x * y).sum() / sxx
    resid = y - b * x
    # cluster by product: price and demand shocks persist within a product
    scores = pd.Series(x * resid).groupby(d["product_id"].to_numpy()).sum()
    return float(b), float(np.sqrt((scores ** 2).sum()) / sxx), len(d)


def _clamp(value: float) -> float:
    low, high = config.ELASTICITY_RANGE
    return float(min(max(value, low), high))


def estimate(panel: pd.DataFrame, cutoff: pd.Timestamp) -> dict:
    """
    Returns the artifact shipped in model_meta.json: "overall" and "by_category" are what the optimizer uses (always negative);
    the rest documents where they came from. The months from `cutoff` on are only used for the out-of-sample check.
    """
    sold = panel[panel["demand"] > 0].copy()   # the realised price exists only in months with sales
    sold["lq"] = np.log(sold["demand"])
    sold["lp"] = np.log(sold["price"])
    train, test = sold[sold["period"] < cutoff], sold[sold["period"] >= cutoff]

    overall, overall_se, rows = fe_slope(train)
    if not np.isfinite(overall):
        raise ValueError("Not enough price variation in the training months to measure an elasticity.")
    test_slope, test_se, test_rows = fe_slope(test)

    by_category: dict[str, float] = {}
    details: dict[str, dict] = {}
    for name, group in train.groupby("category"):
        b, se, n = fe_slope(group)
        products = group["product_id"].nunique()
        enough = n >= config.ELASTICITY_MIN_ROWS and products >= config.ELASTICITY_MIN_PRODUCTS and np.isfinite(b) and np.isfinite(se)
        weight = config.ELASTICITY_PRIOR_SD ** 2 / (config.ELASTICITY_PRIOR_SD ** 2 + se ** 2) if enough else 0.0
        by_category[name] = _clamp(weight * b + (1 - weight) * overall) if enough else _clamp(overall)
        details[name] = {"raw": b if np.isfinite(b) else None, "se": se if np.isfinite(se) else None,
                         "rows": n, "products": int(products), "weight": float(weight)}

    return {
        "overall": _clamp(overall),
        "by_category": by_category,
        "overall_raw": overall, "overall_se": overall_se, "rows": rows,
        "test_months": test_slope if np.isfinite(test_slope) else None,
        "test_months_se": test_se if np.isfinite(test_se) else None, "test_rows": test_rows,
        "method": "log-log, product and category-month fixed effects, training months, shrunk per category",
        "details": details,
    }
