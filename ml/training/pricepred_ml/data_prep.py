"""Olist -> monthly product demand panel (real prices/sales; synthetic layer is added in synthetic.py)."""
from __future__ import annotations

from pathlib import Path

import numpy as np
import pandas as pd

from . import config


def load_olist_sales(olist_dir: Path = config.OLIST_DIR) -> pd.DataFrame:
    """One row per sold unit: product_id, category (English), price, purchased_at."""
    items = pd.read_csv(olist_dir / "olist_order_items_dataset.csv", usecols=["order_id", "product_id", "price"])
    orders = pd.read_csv(
        olist_dir / "olist_orders_dataset.csv",
        usecols=["order_id", "order_status", "order_purchase_timestamp"],
        parse_dates=["order_purchase_timestamp"],
    )
    products = pd.read_csv(olist_dir / "olist_products_dataset.csv", usecols=["product_id", "product_category_name"])
    translation = pd.read_csv(olist_dir / "product_category_name_translation.csv")

    orders = orders[orders["order_status"].isin(config.VALID_ORDER_STATUSES)]
    sales = items.merge(orders, on="order_id", how="inner")
    sales = sales.merge(products, on="product_id", how="left").merge(translation, on="product_category_name", how="left")
    sales["category"] = sales["product_category_name_english"].fillna(config.UNKNOWN_CATEGORY)
    return sales.rename(columns={"order_purchase_timestamp": "purchased_at"})[
        ["product_id", "category", "price", "purchased_at"]
    ]


def build_monthly_panel(sales: pd.DataFrame, min_units: int = config.MIN_UNITS_PER_PRODUCT) -> pd.DataFrame:
    """
    Monthly demand per product, including zero-sale months between a product's first and last sale.
    Price is the month's mean realised price, carried forward through zero-sale months.
    demand_last_7_days: units sold in the config.RECENT_DAYS days before the month starts (0 in a product's first month).
    """
    units = sales.groupby("product_id").size()
    sales = sales[sales["product_id"].isin(units[units >= min_units].index)].copy()
    if sales.empty:
        raise ValueError(f"No product has at least {min_units} sold units; lower MIN_UNITS_PER_PRODUCT.")
    sales["period"] = sales["purchased_at"].dt.to_period("M").dt.to_timestamp()

    monthly = (
        sales.groupby(["product_id", "period"])
        .agg(demand=("price", "size"), price=("price", "mean"))
        .reset_index()
    )
    span = monthly.groupby("product_id")["period"].agg(first="min", last="max")
    all_periods = pd.date_range(monthly["period"].min(), monthly["period"].max(), freq="MS")

    grid = pd.MultiIndex.from_product([span.index, all_periods], names=["product_id", "period"]).to_frame(index=False)
    grid = grid.merge(span, left_on="product_id", right_index=True)
    grid = grid[(grid["period"] >= grid["first"]) & (grid["period"] <= grid["last"])].drop(columns=["first", "last"])

    panel = grid.merge(monthly, on=["product_id", "period"], how="left")
    panel["demand"] = panel["demand"].fillna(0).astype(float)
    panel = panel.sort_values(["product_id", "period"]).reset_index(drop=True)
    panel["price"] = panel.groupby("product_id")["price"].transform(lambda s: s.ffill().bfill())

    category = sales.groupby("product_id")["category"].agg(lambda s: s.mode().iat[0])
    panel["category"] = panel["product_id"].map(category)
    panel["demand_last_7_days"] = recent_units(sales, panel)
    return panel


def recent_units(sales: pd.DataFrame, panel: pd.DataFrame, days: int = config.RECENT_DAYS) -> pd.Series:
    """
    For each panel row, the units the product sold in [period - days, period): the days just before the month starts.
    Only sales before the month count, so the feature never sees the month it describes. Aligned to `panel`'s index.
    """
    frame = pd.DataFrame({
        "product_id": sales["product_id"].to_numpy(),
        "period": (sales["period"] + pd.offsets.MonthBegin(1)).to_numpy(),   # the month these days lead into
        "purchased_at": sales["purchased_at"].to_numpy(),
    })
    recent = frame[frame["purchased_at"] >= frame["period"] - pd.Timedelta(days=days)]
    counts = recent.groupby(["product_id", "period"]).size().rename("units").reset_index()
    keyed = panel[["product_id", "period"]].merge(counts, on=["product_id", "period"], how="left")
    return pd.Series(keyed["units"].fillna(0).astype(float).to_numpy(), index=panel.index)


def temporal_split_cutoff(periods: pd.Series, train_fraction: float = config.TRAIN_FRACTION) -> pd.Timestamp:
    """First period that belongs to the test set (70/30 split on the calendar, never random)."""
    ordered = np.sort(periods.unique())
    return pd.Timestamp(ordered[int(len(ordered) * train_fraction)])


def seasonality_by_month(panel: pd.DataFrame, cutoff: pd.Timestamp) -> dict[int, float]:
    """
    Calendar-month demand index (1.0 = average), computed from the TRAINING window only so that
    nothing from the test period leaks into the feature. Months absent from training default to 1.0.
    """
    train = panel[panel["period"] < cutoff]
    by_month = train.groupby(train["period"].dt.month)["demand"].mean()
    index = by_month / by_month.mean()
    return {m: float(index.get(m, 1.0)) for m in range(1, 13)}
