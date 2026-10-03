from __future__ import annotations

import re
import sys
from pathlib import Path

import numpy as np
import pandas as pd
import pytest
from sklearn.ensemble import RandomForestRegressor

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from pricepred_ml import config, data_prep, export, features, synthetic  # noqa: E402

FEATURE_VECTOR_CS = config.REPO_ROOT / "src" / "Application" / "Pricing" / "FeatureVector.cs"


def make_sales(n_products: int = 6, months: int = 12, seed: int = 0) -> pd.DataFrame:
    """Tiny Olist-shaped sales frame: one row per sold unit."""
    rng = np.random.default_rng(seed)
    rows = []
    for p in range(n_products):
        for m in range(months):
            for _ in range(int(rng.integers(1, 6))):
                rows.append({
                    "product_id": f"p{p}",
                    "category": "toys" if p % 2 else "health_beauty",
                    "price": float(50 + 10 * p + rng.normal(0, 2)),
                    "purchased_at": pd.Timestamp(2017, 1, 1) + pd.DateOffset(months=m, days=int(rng.integers(0, 27))),
                })
    return pd.DataFrame(rows)


@pytest.fixture()
def panel() -> pd.DataFrame:
    return data_prep.build_monthly_panel(make_sales(), min_units=1)


# ---------------------------------------------------------------- cross-language contract
def test_feature_names_match_csharp_feature_vector():
    """The single most important consistency constraint: Python and C# must agree on feature order."""
    source = FEATURE_VECTOR_CS.read_text(encoding="utf-8")
    block = re.search(r"Names\s*=\s*new\[\]\s*\{(.*?)\}", source, re.S).group(1)
    csharp_names = re.findall(r'"([^"]+)"', block)
    assert csharp_names == config.FEATURE_NAMES


def test_price_is_first_feature_as_assumed_by_optimizer():
    assert config.FEATURE_NAMES[0] == "price"
    assert "PriceIndex = 0" in FEATURE_VECTOR_CS.read_text(encoding="utf-8")


# ---------------------------------------------------------------- panel + split
def test_panel_includes_zero_months_between_first_and_last_sale():
    sales = pd.DataFrame({
        "product_id": ["a", "a", "a"],
        "category": ["toys"] * 3,
        "price": [10.0, 12.0, 14.0],
        "purchased_at": pd.to_datetime(["2017-01-05", "2017-01-20", "2017-04-02"]),
    })
    panel = data_prep.build_monthly_panel(sales, min_units=1)

    assert list(panel["period"].dt.month) == [1, 2, 3, 4]
    assert list(panel["demand"]) == [2.0, 0.0, 0.0, 1.0]
    assert panel["price"].notna().all()  # carried forward through zero months


def test_products_below_min_units_are_dropped():
    sales = make_sales(n_products=3, months=6)
    sales = pd.concat([sales, sales[sales["product_id"] == "p0"]] * 5)  # p0 sells far more than the others
    threshold = int(sales.groupby("product_id").size().median()) + 1

    panel = data_prep.build_monthly_panel(sales, min_units=threshold)

    assert set(panel["product_id"]) == {"p0"}


def test_no_product_meeting_min_units_raises_clear_error():
    with pytest.raises(ValueError, match="at least"):
        data_prep.build_monthly_panel(make_sales(n_products=2, months=1), min_units=10_000)


def test_temporal_split_never_mixes_periods(panel):
    cutoff = data_prep.temporal_split_cutoff(panel["period"])
    table, _ = features.build_feature_table(panel, np.random.default_rng(1))
    train, test = features.split_temporal(table, cutoff)

    assert train["period"].max() < test["period"].min()
    assert len(train) + len(test) == len(table)
    assert 0.5 < len(train) / len(table) < 0.9


def test_seasonality_is_computed_from_training_window_only(panel):
    cutoff = data_prep.temporal_split_cutoff(panel["period"])
    baseline = data_prep.seasonality_by_month(panel, cutoff)

    tampered = panel.copy()
    tampered.loc[tampered["period"] >= cutoff, "demand"] *= 1000  # future data must not matter
    assert data_prep.seasonality_by_month(tampered, cutoff) == baseline


# ---------------------------------------------------------------- synthetic layer
def test_competitor_prices_deviate_5_to_15_percent_from_real_price(panel):
    comp = synthetic.generate_competitor_prices(panel, np.random.default_rng(3))
    merged = comp.merge(panel[["product_id", "period", "price"]], on=["product_id", "period"])
    deviation = (merged["competitor_price"] / merged["price"] - 1).abs()

    # persistent +/-5-15% bias plus ~1% monthly noise
    assert deviation.min() > 0.03
    assert deviation.max() < 0.19
    assert comp["competitor_name"].nunique() > 1


def test_stock_level_does_not_leak_current_month_demand(panel):
    rng_a, rng_b = np.random.default_rng(7), np.random.default_rng(7)
    original = synthetic.simulate_stock_level(panel, rng_a)

    changed = panel.copy()
    changed.loc[changed.index[-1], "demand"] += 500  # only the last row's own target changes
    altered = synthetic.simulate_stock_level(changed, rng_b)

    assert altered.iloc[-1] == original.iloc[-1]


def test_synthesis_is_reproducible(panel):
    a = synthetic.generate_competitor_prices(panel, np.random.default_rng(5))
    b = synthetic.generate_competitor_prices(panel, np.random.default_rng(5))
    pd.testing.assert_frame_equal(a, b)


def test_catalog_respects_guardrail_corridor(panel):
    catalog = synthetic.generate_product_catalog(panel, np.random.default_rng(2))

    assert (catalog["min_price"] <= catalog["current_price"]).all()
    assert (catalog["current_price"] <= catalog["max_price"]).all()
    margin_at_min = (catalog["min_price"] - catalog["cost"]) / catalog["min_price"]
    assert (margin_at_min >= catalog["min_margin_threshold"] - 1e-6).all()


def test_feature_table_has_no_nans_and_exact_column_order(panel):
    table, extras = features.build_feature_table(panel, np.random.default_rng(1))
    matrix = features.to_matrix(table)

    assert matrix.shape[1] == len(config.FEATURE_NAMES)
    assert matrix.dtype == np.float32
    assert not np.isnan(matrix).any()
    assert set(table["category"]) <= set(extras["category_encoding"])


# ---------------------------------------------------------------- ONNX export
def test_onnx_export_uses_float_input_and_matches_sklearn(tmp_path):
    rng = np.random.default_rng(0)
    X = rng.random((400, len(config.FEATURE_NAMES))).astype(np.float32)
    y = X[:, 0] * 3 + X[:, 1]
    model = RandomForestRegressor(n_estimators=15, min_samples_leaf=5, random_state=0).fit(X, y)

    path = tmp_path / "m.onnx"
    export.export_onnx(model, path)

    assert export.assert_parity(model, path, X) < 1e-3  # also asserts input name == "float_input"


def test_parity_check_detects_a_mismatching_model(tmp_path):
    rng = np.random.default_rng(0)
    X = rng.random((200, len(config.FEATURE_NAMES))).astype(np.float32)
    exported = RandomForestRegressor(n_estimators=10, random_state=0).fit(X, X[:, 0])
    other = RandomForestRegressor(n_estimators=10, random_state=1).fit(X, X[:, 1] * 5)

    path = tmp_path / "m.onnx"
    export.export_onnx(exported, path)

    with pytest.raises(AssertionError):
        export.assert_parity(other, path, X)
