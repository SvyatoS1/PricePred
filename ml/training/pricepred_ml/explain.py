"""SHAP is computed ONCE here (offline). The .NET side only reads the stored JSON; it never recomputes."""
from __future__ import annotations

import numpy as np
import shap
from sklearn.ensemble import RandomForestRegressor

from . import config


def make_explainer(model: RandomForestRegressor) -> shap.TreeExplainer:
    return shap.TreeExplainer(model)


def compute_shap_for_product(explainer: shap.TreeExplainer, feature_vector: np.ndarray) -> dict[str, float]:
    """Per-feature SHAP values for one feature vector (dict name -> value, spec section 8)."""
    values = explainer.shap_values(np.asarray(feature_vector, dtype=np.float32).reshape(1, -1))
    return dict(zip(config.FEATURE_NAMES, (float(v) for v in values[0])))


def compute_shap_batch(explainer: shap.TreeExplainer, matrix: np.ndarray) -> list[dict[str, float]]:
    values = explainer.shap_values(matrix.astype(np.float32))
    return [dict(zip(config.FEATURE_NAMES, (float(v) for v in row))) for row in values]
