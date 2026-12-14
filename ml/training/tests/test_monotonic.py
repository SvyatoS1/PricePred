from __future__ import annotations

import sys
from pathlib import Path

import numpy as np
import pytest
from sklearn.ensemble import RandomForestRegressor

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from pricepred_ml import config, export  # noqa: E402
from pricepred_ml.train import RF_PARAMS, monotonic_cst  # noqa: E402

PRICE = config.FEATURE_NAMES.index("price")
COMPETITOR = config.FEATURE_NAMES.index("competitor_price")


def synthetic_data(seed: int = 0, n: int = 3000):
    """Demand that RISES with price in the training data (the spurious cross-sectional pattern seen in Olist)."""
    rng = np.random.default_rng(seed)
    X = rng.random((n, len(config.FEATURE_NAMES))).astype(np.float32)
    y = 2 * X[:, PRICE] + X[:, config.FEATURE_NAMES.index("stock_level")] + rng.normal(0, 0.05, n)
    return X, y


def small_forest(cst):
    params = {**RF_PARAMS, "n_estimators": 40, "n_jobs": 1, "monotonic_cst": cst}
    return RandomForestRegressor(**params)


def sweep(model_predict, base: np.ndarray, column: int, grid: np.ndarray) -> np.ndarray:
    """Predictions for one feature vector while only `column` varies over `grid`."""
    batch = np.repeat(base[None, :], len(grid), axis=0)
    batch[:, column] = grid
    return model_predict(batch)


def test_adopted_constraints_are_price_decreasing_and_competitor_increasing():
    cst = monotonic_cst()

    assert cst is not None and len(cst) == len(config.FEATURE_NAMES)
    assert cst[PRICE] == -1
    assert cst[COMPETITOR] == 1
    assert all(v == 0 for i, v in enumerate(cst) if i not in (PRICE, COMPETITOR))   # everything else is unconstrained


@pytest.mark.parametrize("bad", [{"nope": -1}, {"price": 2}, {"price": 0}])
def test_invalid_constraint_specs_are_rejected(bad):
    with pytest.raises(ValueError):
        monotonic_cst(bad)


def test_no_constraints_means_no_monotonic_cst():
    assert monotonic_cst({}) is None


def test_constraint_forces_demand_to_never_rise_with_price_even_when_training_data_says_it_does():
    X, y = synthetic_data()
    free = small_forest(None).fit(X, y)
    constrained = small_forest(monotonic_cst()).fit(X, y)
    grid = np.linspace(0.0, 1.0, 40, dtype=np.float32)
    rng = np.random.default_rng(1)

    free_rises, violations = 0, 0
    for base in X[rng.choice(len(X), 60, replace=False)]:
        free_curve = sweep(free.predict, base.copy(), PRICE, grid)
        constrained_curve = sweep(constrained.predict, base.copy(), PRICE, grid)
        free_rises += bool(free_curve[-1] > free_curve[0] + 0.1)
        violations += int(np.any(np.diff(constrained_curve) > 1e-6))

    assert free_rises > 30, "sanity: the unconstrained model should have learned the (wrong) upward slope"
    assert violations == 0, "the constrained model produced a curve where demand rises with price"


def test_competitor_price_never_lowers_demand():
    X, y = synthetic_data()
    y = y - 2 * X[:, COMPETITOR]   # training data where higher competitor prices LOWER our demand (also wrong economically)
    model = small_forest(monotonic_cst()).fit(X, y)
    grid = np.linspace(0.0, 1.0, 40, dtype=np.float32)
    rng = np.random.default_rng(2)

    for base in X[rng.choice(len(X), 40, replace=False)]:
        assert np.all(np.diff(sweep(model.predict, base.copy(), COMPETITOR, grid)) >= -1e-6)


def test_the_constraint_survives_onnx_export(tmp_path):
    """What the C# side runs is the ONNX graph: the monotonic behaviour must be in it, not just in the sklearn object."""
    X, y = synthetic_data()
    model = small_forest(monotonic_cst()).fit(X, y)
    path = tmp_path / "m.onnx"
    export.export_onnx(model, path)
    grid = np.linspace(0.0, 1.0, 40, dtype=np.float32)
    rng = np.random.default_rng(3)

    for base in X[rng.choice(len(X), 40, replace=False)]:
        curve = sweep(lambda batch: export.onnx_predict(path, batch), base.copy(), PRICE, grid)
        assert np.all(np.diff(curve) <= 1e-5), "ONNX demand curve rises with price"
    assert export.assert_parity(model, path, X[:200]) < 1e-3


def test_the_constrained_model_is_still_a_random_forest_with_the_same_input_contract():
    model = small_forest(monotonic_cst())

    assert isinstance(model, RandomForestRegressor)
    assert model.get_params()["monotonic_cst"] == monotonic_cst()
