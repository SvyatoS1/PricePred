from __future__ import annotations

import sys
from pathlib import Path

import numpy as np
import pandas as pd

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from pricepred_ml import config, elasticity  # noqa: E402

CUTOFF = pd.Timestamp("2018-01-01")


def panel(true_by_category: dict[str, float], products: int = 40, months: int = 24, seed: int = 1) -> pd.DataFrame:
    """Demand follows a known elasticity around each product's own level, with a shared category-month shock and noise."""
    rng = np.random.default_rng(seed)
    periods = pd.date_range("2017-01-01", periods=months, freq="MS")
    rows = []
    for category, e in true_by_category.items():
        shock = dict(zip(periods, rng.normal(0, 0.3, months)))
        for i in range(products):
            base_price, level = rng.uniform(20, 200), rng.uniform(5, 50)
            for period in periods:
                price = base_price * np.exp(rng.normal(0, 0.15))
                demand = level * (price / base_price) ** e * np.exp(shock[period] + rng.normal(0, 0.05))
                rows.append((f"{category}-{i}", period, category, price, demand))
    return pd.DataFrame(rows, columns=["product_id", "period", "category", "price", "demand"])


def test_recovers_a_known_elasticity_despite_product_level_and_market_shocks():
    result = elasticity.estimate(panel({"a": -1.5}), CUTOFF)

    assert abs(result["overall"] - (-1.5)) < 0.05
    assert abs(result["by_category"]["a"] - (-1.5)) < 0.05
    assert abs(result["test_months"] - (-1.5)) < 0.1


def test_expensive_products_selling_less_is_not_mistaken_for_price_response():
    """Across products price and volume are strongly negatively related here, but no product reacts to its OWN price."""
    data = panel({"a": 0.0})
    data["demand"] = data["demand"] * 1000 / data.groupby("product_id")["price"].transform("mean") ** 2

    assert abs(elasticity.estimate(data, CUTOFF)["overall_raw"]) < 0.05


def test_categories_differ_when_their_data_is_clear():
    result = elasticity.estimate(panel({"sensitive": -2.0, "insensitive": -0.5}), CUTOFF)

    assert result["by_category"]["sensitive"] < -1.8
    assert result["by_category"]["insensitive"] > -0.7


def test_a_thin_category_uses_the_overall_value():
    thin = panel({"thin": -2.9}, products=config.ELASTICITY_MIN_PRODUCTS - 1, seed=2)
    result = elasticity.estimate(pd.concat([panel({"big": -1.0}), thin]), CUTOFF)

    assert result["by_category"]["thin"] == result["overall"]
    assert result["details"]["thin"]["weight"] == 0.0


def test_a_category_too_small_to_estimate_at_all_still_gets_a_real_number():
    tiny = panel({"tiny": -1.0}, products=1, months=12, seed=3)     # under the 30 rows fe_slope needs: its slope is NaN
    result = elasticity.estimate(pd.concat([panel({"big": -1.0}), tiny]), CUTOFF)

    assert np.isfinite(result["by_category"]["tiny"])
    assert result["by_category"]["tiny"] == result["overall"]
    assert result["details"]["tiny"]["raw"] is None


def test_values_are_always_negative_and_within_the_sane_range():
    low, high = config.ELASTICITY_RANGE
    result = elasticity.estimate(panel({"rises": 1.5, "collapses": -6.0}), CUTOFF)

    assert high < 0
    assert all(low <= v <= high for v in result["by_category"].values())
    assert low <= result["overall"] <= high


def test_only_training_months_decide_the_shipped_values():
    data = panel({"a": -1.0})
    changed = data.copy()
    late = changed["period"] >= CUTOFF
    changed.loc[late, "demand"] = changed.loc[late, "demand"] * (changed.loc[late, "price"] / 100) ** -3

    a, b = elasticity.estimate(data, CUTOFF), elasticity.estimate(changed, CUTOFF)
    assert a["overall"] == b["overall"]
    assert a["by_category"] == b["by_category"]
    assert a["test_months"] != b["test_months"]
