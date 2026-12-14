"""Builds the model feature matrix. Column order is the contract shared with the C# inference code."""
from __future__ import annotations

import numpy as np
import pandas as pd

from . import config, data_prep, synthetic


def encode_categories(categories: pd.Series) -> dict[str, int]:
    """Stable alphabetical category -> integer code. Shipped to .NET as category_encoding.json."""
    names = sorted(set(categories) | {config.UNKNOWN_CATEGORY})
    return {name: i for i, name in enumerate(names)}


def build_feature_table(panel: pd.DataFrame, rng: np.random.Generator):
    """
    Returns (table, extras): `table` holds FEATURE_NAMES + demand + period + product_id;
    `extras` carries the synthetic frames and encodings that other artifacts need.
    """
    cutoff = data_prep.temporal_split_cutoff(panel["period"])
    season = data_prep.seasonality_by_month(panel, cutoff)
    category_map = encode_categories(panel["category"])

    competitor_prices = synthetic.generate_competitor_prices(panel, rng)
    mean_competitor = synthetic.mean_competitor_price(competitor_prices)

    table = panel.merge(mean_competitor, left_on=["product_id", "period"], right_index=True, how="left")
    table = table.sort_values(["product_id", "period"]).reset_index(drop=True)
    table["seasonality"] = table["period"].dt.month.map(season)
    table["stock_level"] = synthetic.simulate_stock_level(table, rng)
    table["category_encoded"] = table["category"].map(category_map)
    table = table.rename(columns={"demand": config.TARGET})
    table = add_history_features(table)
    table = add_lag_features(table)

    if table[config.FEATURE_NAMES].isna().any().any():
        raise ValueError("Feature table contains NaN values")

    extras = {
        "cutoff": cutoff,
        "seasonality_by_month": season,
        "category_encoding": category_map,
        "competitor_prices": competitor_prices,
    }
    return table, extras


def add_history_features(table: pd.DataFrame, window: int = config.HISTORY_MONTHS) -> pd.DataFrame:
    """
    Adds historical_avg_demand and historical_avg_price from the product's PRIOR months only (the current month is
    never included), so both can be computed from SalesRecords at inference time. `table` must be sorted by
    (product_id, period) and carry `demand` and `price`. window=0 means "all prior months" (used by experiments).

      historical_avg_demand: mean monthly demand over the previous `window` months (none yet -> 1.0, the same
                             no-history default the stock simulation uses)
      historical_avg_price:  unit-weighted mean price over those months (no units sold in them -> the row's own price)
    """
    product = table["product_id"]

    def over_prior_months(series: pd.Series, how: str) -> pd.Series:
        prior = series.groupby(product).shift(1)  # strictly before the current month
        grouped = prior.groupby(product)
        rolled = grouped.expanding(min_periods=1) if window == 0 else grouped.rolling(window, min_periods=1)
        return getattr(rolled, how)().reset_index(level=0, drop=True)

    demand = table[config.TARGET]
    units = over_prior_months(demand, "sum")
    revenue = over_prior_months(table["price"] * demand, "sum")

    out = table.copy()
    out["historical_avg_demand"] = over_prior_months(demand, "mean").fillna(1.0)
    out["historical_avg_price"] = (revenue / units.where(units > 0)).fillna(table["price"])
    return out


def add_lag_features(
    table: pd.DataFrame, long_window: int = config.LONG_HISTORY_MONTHS, activity_window: int = config.ACTIVITY_MONTHS
) -> pd.DataFrame:
    """
    Adds the product's recent sales pattern, from PRIOR months only. `table` must be sorted by (product_id, period), with one row
    per calendar month from the product's first sale on: months before the first sale do not exist, they are not zero sales.
    ProductSignalsProvider computes the same values from SalesRecords: change both together.

      demand_lag1..3:          units sold 1, 2, 3 months ago (0 before the first sale)
      demand_mean6:            mean monthly units over the previous `long_window` months that exist (none yet -> 0)
      months_since_first_sale: 0 in the month of the first sale
      active_share3:           share of the previous `activity_window` existing months with any sale (none yet -> 0)
    """
    grouped = table.groupby("product_id")[config.TARGET]
    prior = grouped.shift(1)
    product = table["product_id"]

    def rolling_mean(series: pd.Series, window: int) -> pd.Series:
        return series.groupby(product).rolling(window, min_periods=1).mean().reset_index(level=0, drop=True)

    out = table.copy()
    for lag in (1, 2, 3):
        out[f"demand_lag{lag}"] = grouped.shift(lag).fillna(0.0)
    out["demand_mean6"] = rolling_mean(prior, long_window).fillna(0.0)
    out["months_since_first_sale"] = table.groupby("product_id").cumcount().astype(float)
    out["active_share3"] = rolling_mean((prior > 0).astype(float).where(prior.notna()), activity_window).fillna(0.0)
    return out


def split_temporal(table: pd.DataFrame, cutoff: pd.Timestamp):
    train = table[table["period"] < cutoff]
    test = table[table["period"] >= cutoff]
    return train, test


def to_matrix(frame: pd.DataFrame) -> np.ndarray:
    """float32 in FEATURE_NAMES order: identical to what the ONNX model receives."""
    return frame[config.FEATURE_NAMES].to_numpy(dtype=np.float32)
