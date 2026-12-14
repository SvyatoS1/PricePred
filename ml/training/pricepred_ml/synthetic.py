"""
Synthetic layer on top of real Olist prices: competitor prices, a simulated stock level and clickstream.
None of these exist in any public dataset (see project spec section 8). Everything is seeded and reproducible.
"""
from __future__ import annotations

import numpy as np
import pandas as pd
from faker import Faker

from . import config
from .product_names import catalog_names


def competitor_names(seed: int = config.SEED, n: int = config.N_COMPETITORS) -> list[str]:
    fake = Faker("pt_BR")
    Faker.seed(seed)
    names: list[str] = []
    while len(names) < n:
        name = fake.company()
        if name not in names:
            names.append(name)
    return names


def generate_competitor_prices(panel: pd.DataFrame, rng: np.random.Generator) -> pd.DataFrame:
    """
    2-4 competitors per product, each with a persistent bias of +/-5-15% against the real Olist price
    plus small month-to-month noise. Returns one row per (product, month, competitor).
    """
    names = competitor_names()
    products = panel["product_id"].unique()
    lo, hi = config.COMPETITOR_DEVIATION

    rows = []
    for pid in products:
        k = int(rng.integers(config.COMPETITORS_PER_PRODUCT[0], config.COMPETITORS_PER_PRODUCT[1] + 1))
        chosen = rng.choice(len(names), size=k, replace=False)
        bias = rng.uniform(lo, hi, size=k) * rng.choice([-1.0, 1.0], size=k)
        rows.append(pd.DataFrame({"product_id": pid, "competitor_idx": chosen, "bias": bias}))
    offers = pd.concat(rows, ignore_index=True)

    out = panel[["product_id", "period", "price"]].merge(offers, on="product_id")
    noise = rng.normal(0.0, 0.01, size=len(out))
    out["competitor_price"] = (out["price"] * (1.0 + out["bias"] + noise)).round(2)
    out["competitor_name"] = out["competitor_idx"].map(dict(enumerate(names)))
    # observed on a random day within the month
    out["observed_at"] = out["period"] + pd.to_timedelta(rng.integers(0, 28, size=len(out)), unit="D")
    return out[["product_id", "observed_at", "period", "competitor_name", "competitor_price"]]


def mean_competitor_price(competitor_prices: pd.DataFrame) -> pd.Series:
    """Model feature: mean competitor price per (product, month)."""
    return competitor_prices.groupby(["product_id", "period"])["competitor_price"].mean().rename("competitor_price")


def simulate_stock_level(panel: pd.DataFrame, rng: np.random.Generator) -> pd.Series:
    """
    Simulated on-hand stock: a retailer stocks a multiple of its recent run-rate, plus noise.
    It uses only demand from PRIOR months, so the current month's target never leaks into the feature.
    """
    trailing = panel.groupby("product_id")["demand"].transform(
        lambda s: s.shift(1).rolling(config.STOCK_TRAILING_MONTHS, min_periods=1).mean()
    ).fillna(1.0)
    cover = rng.uniform(*config.STOCK_COVER_RANGE, size=len(panel))
    noise = rng.poisson(2, size=len(panel))
    return pd.Series(np.ceil(trailing.to_numpy() * cover) + noise, index=panel.index, name="stock_level")


def generate_clickstream(panel: pd.DataFrame, rng: np.random.Generator) -> pd.DataFrame:
    """Monthly funnel (views -> add-to-cart -> purchases) consistent with realised demand. Not a model feature."""
    conversion = rng.beta(2, 60, size=len(panel))  # ~3% view->purchase
    purchases = panel["demand"].to_numpy()
    views = np.maximum(np.round(purchases / np.maximum(conversion, 1e-3)), purchases).astype(int)
    add_to_cart = np.minimum(views, np.round(purchases * rng.uniform(2.0, 4.0, size=len(panel)))).astype(int)
    return pd.DataFrame(
        {"product_id": panel["product_id"], "period": panel["period"],
         "views": views, "add_to_cart": add_to_cart, "purchases": purchases.astype(int)}
    )


def generate_product_catalog(panel: pd.DataFrame, rng: np.random.Generator) -> pd.DataFrame:
    """Seed data for the Products table: real price/category, synthetic cost and guardrail thresholds."""
    latest = panel.sort_values("period").groupby("product_id").tail(1).set_index("product_id")
    current = latest["price"].round(2)
    cost = (current * rng.uniform(0.50, 0.75, size=len(current))).round(2)
    min_margin = 0.15
    # price corridor: +/-20-25% around current, but never below the minimum-margin floor
    floor = np.ceil(cost / (1 - min_margin) * 100) / 100  # round UP to the cent so the margin floor is never undershot
    min_price = np.maximum((current * 0.80).round(2), floor)
    max_price = np.maximum((current * 1.25).round(2), min_price)
    return pd.DataFrame(
        {
            "external_id": current.index,
            # Olist has no product names: readable invented ones, derived from the id (no RNG draws, so costs are unchanged)
            "name": current.index.map(catalog_names(zip(current.index, latest["category"], current))),
            "category": latest["category"],
            "cost": cost,
            "min_price": min_price,
            "max_price": max_price,
            "current_price": current.clip(lower=min_price, upper=max_price),
            "min_margin_threshold": min_margin,
            "max_price_change_percent": 0.10,
        }
    ).reset_index(drop=True)
