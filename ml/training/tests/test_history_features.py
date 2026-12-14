from __future__ import annotations

import re
import sys
from pathlib import Path

import numpy as np
import pandas as pd

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from pricepred_ml import config, data_prep, evaluate, features  # noqa: E402

FEATURE_VECTOR_CS = config.REPO_ROOT / "src" / "Application" / "Pricing" / "FeatureVector.cs"


def frame(demand, price, product="p1") -> pd.DataFrame:
    n = len(demand)
    return pd.DataFrame({
        "product_id": product,
        "period": pd.date_range("2018-01-01", periods=n, freq="MS"),
        config.TARGET: np.asarray(demand, dtype=float),
        "price": np.asarray(price, dtype=float),
    })


def test_history_months_match_the_csharp_constant():
    source = FEATURE_VECTOR_CS.read_text(encoding="utf-8")
    assert f"HistoryMonths = {config.HISTORY_MONTHS}" in source
    assert f"LongHistoryMonths = {config.LONG_HISTORY_MONTHS}" in source
    assert f"RecentDays = {config.RECENT_DAYS}" in source
    assert f"ActivityMonths = {config.ACTIVITY_MONTHS}" in source


def test_known_values_demand_mean_and_unit_weighted_price_over_previous_three_months():
    out = features.add_history_features(frame(demand=[2, 4, 6, 8], price=[10, 10, 20, 20]))

    last = out.iloc[3]
    assert last["historical_avg_demand"] == (2 + 4 + 6) / 3
    assert last["historical_avg_price"] == (10 * 2 + 10 * 4 + 20 * 6) / (2 + 4 + 6)  # = 15, weighted by units sold


def test_window_only_looks_at_the_last_n_months():
    out = features.add_history_features(frame(demand=[100, 2, 4, 6, 8], price=[1, 10, 10, 20, 20]), window=3)

    # row 4 sees months 1..3 only; the 100-unit month 0 has dropped out of the window
    assert out.iloc[4]["historical_avg_demand"] == (2 + 4 + 6) / 3


def test_the_current_month_never_leaks_into_its_own_history():
    base = frame(demand=[2, 4, 6, 8], price=[10, 10, 20, 20])
    changed = base.copy()
    changed.loc[3, config.TARGET] = 9999.0  # only the LAST month's own demand changes
    changed.loc[3, "price"] = 1.0

    a = features.add_history_features(base).iloc[3]
    b = features.add_history_features(changed).iloc[3]

    assert a["historical_avg_demand"] == b["historical_avg_demand"]
    assert a["historical_avg_price"] == b["historical_avg_price"]


def test_future_months_do_not_affect_earlier_rows():
    base = frame(demand=[2, 4, 6, 8], price=[10, 10, 20, 20])
    changed = base.copy()
    changed.loc[3, config.TARGET] = 9999.0

    cols = ["historical_avg_demand", "historical_avg_price"]
    pd.testing.assert_frame_equal(
        features.add_history_features(base).iloc[:3][cols], features.add_history_features(changed).iloc[:3][cols])


def test_first_month_has_no_history_and_uses_the_training_defaults():
    out = features.add_history_features(frame(demand=[5, 5], price=[12.5, 12.5]))

    assert out.iloc[0]["historical_avg_demand"] == 1.0   # same default as the stock simulation
    assert out.iloc[0]["historical_avg_price"] == 12.5   # its own price


def test_window_without_any_sales_falls_back_to_the_rows_own_price():
    out = features.add_history_features(frame(demand=[0, 0, 0, 3], price=[10, 11, 12, 15]))

    assert out.iloc[3]["historical_avg_demand"] == 0.0   # real zeros are real history
    assert out.iloc[3]["historical_avg_price"] == 15.0   # no units -> no weighted price -> own price


def test_products_do_not_contaminate_each_other():
    table = pd.concat([frame([2, 2, 2], [10, 10, 10], "a"), frame([50, 50, 50], [99, 99, 99], "b")], ignore_index=True)

    out = features.add_history_features(table)

    assert out[out["product_id"] == "a"].iloc[2]["historical_avg_demand"] == 2.0
    assert out[out["product_id"] == "b"].iloc[2]["historical_avg_price"] == 99.0


def test_expanding_window_uses_all_prior_months():
    out = features.add_history_features(frame(demand=[2, 4, 6, 8, 10], price=[1] * 5), window=0)

    assert out.iloc[4]["historical_avg_demand"] == (2 + 4 + 6 + 8) / 4


# ----------------------------------------------------------------------------- price-response diagnostic
class _FakeModel:
    """demand = f(price feature) so the expected optimum is known without training anything."""

    def __init__(self, demand_of_price, price_col=0):
        self.f, self.col = demand_of_price, price_col

    def predict(self, x):
        return self.f(x[:, self.col])


def _products(n=20):
    return pd.DataFrame({
        "product_id": [f"p{i}" for i in range(n)], "period": pd.Timestamp("2018-06-01"),
        "price": np.full(n, 100.0), "x": np.zeros(n),
    })


def test_price_response_flat_demand_puts_every_optimum_on_the_upper_edge():
    report = evaluate.price_response_report(_FakeModel(lambda p: np.full_like(p, 5.0)), _products(), ["price", "x"], np.ones(20, bool))

    assert report["optimum_at_upper_edge_pct"] == 100.0  # the pathology the report exists to expose


def test_price_response_realistic_elastic_demand_has_an_interior_optimum_and_negative_elasticity():
    # d = 1e6 / p^3 -> profit (p - 60) * d peaks at p = 90, inside the +/-10% band around 100? no: below it -> lower edge
    elastic = _FakeModel(lambda p: 1e6 / p**3)
    report = evaluate.price_response_report(elastic, _products(), ["price", "x"], np.ones(20, bool))

    assert report["negative_elasticity_pct"] == 100.0
    assert report["optimum_at_upper_edge_pct"] == 0.0


def test_price_response_counts_every_product_once():
    report = evaluate.price_response_report(_FakeModel(lambda p: 1e6 / p**3), _products(7), ["price", "x"], np.ones(7, bool))

    assert report["products"] == 7
    assert abs(report["optimum_at_upper_edge_pct"] + report["optimum_at_lower_edge_pct"] + report["optimum_interior_pct"] - 100) < 1e-9


def test_feature_table_carries_the_history_columns_without_nans():
    from test_pipeline import make_sales  # noqa: PLC0415  (reuse the tiny Olist-shaped frame)
    from pricepred_ml import data_prep  # noqa: PLC0415

    panel = data_prep.build_monthly_panel(make_sales(), min_units=1)
    table, _ = features.build_feature_table(panel, np.random.default_rng(1))

    assert {"historical_avg_price", "historical_avg_demand"} <= set(table.columns)
    assert not table[config.FEATURE_NAMES].isna().any().any()
    assert (table["historical_avg_demand"] >= 0).all()


# ---- past-sales features: the same known values are asserted against ProductSignalsProvider in the .NET tests ----

def lagged(demand, product="p1") -> pd.DataFrame:
    return features.add_lag_features(frame(demand=demand, price=[10.0] * len(demand), product=product))


def test_lags_are_the_units_of_earlier_months_and_zero_before_the_first_sale():
    out = lagged([5, 0, 7, 9])

    assert out[["demand_lag1", "demand_lag2", "demand_lag3"]].iloc[3].tolist() == [7, 0, 5]
    assert out[["demand_lag1", "demand_lag2", "demand_lag3"]].iloc[1].tolist() == [5, 0, 0]
    assert out[["demand_lag1", "demand_lag2", "demand_lag3"]].iloc[0].tolist() == [0, 0, 0]


def test_mean6_covers_only_the_months_that_exist_and_at_most_six():
    out = lagged([6, 0, 3, 1, 1, 1, 1, 100, 50])

    assert out["demand_mean6"].iloc[0] == 0.0
    assert out["demand_mean6"].iloc[2] == 3.0                     # (6 + 0) / 2, not / 6
    assert out["demand_mean6"].iloc[6] == (6 + 0 + 3 + 1 + 1 + 1) / 6
    assert out["demand_mean6"].iloc[7] == (0 + 3 + 1 + 1 + 1 + 1) / 6   # the first month has left the window


def test_active_share_ignores_months_before_the_first_sale():
    out = lagged([5, 0, 7, 0, 0, 0])

    assert out["active_share3"].iloc[0] == 0.0
    assert out["active_share3"].iloc[1] == 1.0        # one prior month, with sales
    assert out["active_share3"].iloc[2] == 0.5
    assert out["active_share3"].iloc[3] == 2 / 3
    assert out["active_share3"].iloc[5] == 1 / 3      # the sale of 7 is still inside the window


def test_months_since_first_sale_counts_from_zero_per_product():
    both = pd.concat([frame([5, 0, 7], [10] * 3, "p1"), frame([1, 1], [10] * 2, "p2")]).reset_index(drop=True)

    assert features.add_lag_features(both)["months_since_first_sale"].tolist() == [0, 1, 2, 0, 1]


def test_past_sales_never_leak_between_products_or_from_the_current_month():
    a = lagged([5, 6, 7], product="a")
    both = features.add_lag_features(pd.concat([frame([5, 6, 7], [10] * 3, "a"), frame([100, 200], [10] * 2, "b")]).reset_index(drop=True))
    changed = features.add_lag_features(frame([5, 6, 9999], [10] * 3, "a"))

    cols = ["demand_lag1", "demand_lag2", "demand_lag3", "demand_mean6", "active_share3"]
    assert (both[both["product_id"] == "a"][cols].to_numpy() == a[cols].to_numpy()).all()
    assert both[both["product_id"] == "b"]["demand_lag1"].tolist() == [0, 100]
    assert (changed[cols].iloc[2].to_numpy() == a[cols].iloc[2].to_numpy()).all()


# ---------------------------------------------------------------- demand_last_7_days
def sold(product, *timestamps) -> pd.DataFrame:
    return pd.DataFrame({
        "product_id": product, "category": "toys", "price": 10.0, "purchased_at": pd.to_datetime(list(timestamps), format="mixed"),
    })


def recent_by_month(sales: pd.DataFrame) -> dict:
    panel = data_prep.build_monthly_panel(sales, min_units=1)
    return {(r.product_id, r.period.strftime("%Y-%m")): r.demand_last_7_days for r in panel.itertuples()}


def test_last_7_days_counts_only_the_seven_days_before_the_month_starts():
    # 2018-01-24 23:59 is outside [Jan 25, Feb 1); Jan 25 00:00 and Jan 31 23:59 are inside; Feb 1 belongs to February itself.
    sales = sold("a", "2018-01-03", "2018-01-24 23:59", "2018-01-25 00:00", "2018-01-31 23:59", "2018-02-01 00:00", "2018-03-10")
    got = recent_by_month(sales)
    assert got[("a", "2018-01")] == 0.0   # first month: nothing before it
    assert got[("a", "2018-02")] == 2.0
    assert got[("a", "2018-03")] == 0.0   # February sales were early in the month


def test_last_7_days_never_sees_the_month_it_describes_or_other_products():
    sales = pd.concat([sold("a", "2018-01-02", "2018-02-28", "2018-03-01", "2018-03-31"), sold("b", "2018-01-30", "2018-02-15")])
    got = recent_by_month(sales)
    assert got[("a", "2018-03")] == 1.0   # Feb 28 only; March's own sales do not count
    assert got[("b", "2018-02")] == 1.0
    assert got[("a", "2018-02")] == 0.0   # b's Jan 30 sale is not a's


def test_last_7_days_is_in_the_feature_table_without_nans():
    sales = sold("a", *[f"2018-{m:02d}-{d:02d}" for m in range(1, 7) for d in (3, 27)])
    table, _ = features.build_feature_table(data_prep.build_monthly_panel(sales, min_units=1), np.random.default_rng(0))
    assert table["demand_last_7_days"].tolist() == [0.0, 1.0, 1.0, 1.0, 1.0, 1.0]
