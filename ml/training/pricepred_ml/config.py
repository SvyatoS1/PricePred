"""Shared constants for the offline training pipeline."""
from __future__ import annotations

import os
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[3]

def _resolve_olist_dir() -> Path:
    """PRICEPRED_OLIST_DIR, else <repo>/data, else ml/data/raw (where the README's kaggle command puts it)."""
    if "PRICEPRED_OLIST_DIR" in os.environ:
        return Path(os.environ["PRICEPRED_OLIST_DIR"])
    for candidate in (REPO_ROOT / "data", REPO_ROOT / "ml" / "data" / "raw"):
        if (candidate / "olist_orders_dataset.csv").exists():
            return candidate
    return REPO_ROOT / "data"


OLIST_DIR = _resolve_olist_dir()
PROCESSED_DIR = REPO_ROOT / "ml" / "data" / "processed"
MODELS_DIR = REPO_ROOT / "ml" / "models"

# MUST stay identical (names and order) to src/Application/Pricing/FeatureVector.cs.
# tests/test_feature_contract.py enforces this across the two languages.
FEATURE_NAMES = [
    "price", "competitor_price", "seasonality", "stock_level", "category_encoded",
    "historical_avg_price", "historical_avg_demand",
    "demand_lag1", "demand_lag2", "demand_lag3", "demand_mean6", "months_since_first_sale", "active_share3",
    "demand_last_7_days",
]
# Economic priors enforced during training (scikit-learn monotonic_cst; +1 = predictions may only rise as the feature rises,
# -1 = may only fall). Demand must not rise when OUR price rises, and must not fall when a competitor's price rises.
# Training-time only: the ONNX graph and the C# side are unchanged. See experiments/monotonic_price.py for the evidence.
MONOTONIC_CONSTRAINTS = {"price": -1, "competitor_price": 1}

# Months of PRIOR history behind historical_avg_*: must equal FeatureVector.HistoryMonths in the C# code (tested).
HISTORY_MONTHS = 3
# Months behind demand_mean6 and active_share3: must equal FeatureVector.LongHistoryMonths / ActivityMonths in C# (tested).
LONG_HISTORY_MONTHS = 6
ACTIVITY_MONTHS = 3
# Days behind demand_last_7_days: the units sold in the RECENT_DAYS before the month starts. Must equal FeatureVector.RecentDays (tested).
RECENT_DAYS = 7
TARGET = "demand"

# The ONNX input tensor name expected by OnnxDemandForecastService (skl2onnx default).
ONNX_INPUT_NAME = "float_input"

# Bump when FEATURE_NAMES (or their semantics) change; the C# side keys on ModelVersion.
FEATURE_SCHEMA_VERSION = 4

SEED = 42
TRAIN_FRACTION = 0.70          # temporal split, never random
MIN_UNITS_PER_PRODUCT = 10     # products with fewer lifetime units are too sparse to model
VALID_ORDER_STATUSES = ("delivered", "shipped", "invoiced", "processing", "approved")

# Measured price elasticity per category (elasticity.py). ELASTICITY_PRIOR_SD: expected spread of true category values around the
# overall one. Thinner categories use the overall value: a clustered standard error from a handful of products cannot be trusted.
# ELASTICITY_RANGE keeps every value economically sane, and strictly negative: the optimizer relies on that.
ELASTICITY_PRIOR_SD = 0.5
ELASTICITY_MIN_ROWS = 100
ELASTICITY_MIN_PRODUCTS = 20
ELASTICITY_RANGE = (-3.0, -0.2)

# Synthetic layer (Olist has no competitor prices, stock or clickstream).
COMPETITOR_DEVIATION = (0.05, 0.15)   # +/-5-15% around the real Olist price
N_COMPETITORS = 8
COMPETITORS_PER_PRODUCT = (2, 4)
STOCK_COVER_RANGE = (1.0, 3.0)        # stock = cover * trailing demand + noise
STOCK_TRAILING_MONTHS = 3
UNKNOWN_CATEGORY = "unknown"

