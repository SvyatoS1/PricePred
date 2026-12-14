"""RandomForest -> ONNX export and parity verification (consumed by OnnxDemandForecastService in C#)."""
from __future__ import annotations

from pathlib import Path

import numpy as np
import onnxruntime as ort
from skl2onnx import convert_sklearn
from skl2onnx.common.data_types import FloatTensorType
from sklearn.ensemble import RandomForestRegressor

from . import config


def export_onnx(model: RandomForestRegressor, path: Path) -> bytes:
    # "float_input" is skl2onnx's default name and is hard-coded in the C# inference service.
    initial_type = [(config.ONNX_INPUT_NAME, FloatTensorType([None, len(config.FEATURE_NAMES)]))]
    onnx_model = convert_sklearn(model, initial_types=initial_type)
    payload = onnx_model.SerializeToString()
    path.write_bytes(payload)
    return payload


def onnx_predict(path: Path, matrix: np.ndarray) -> np.ndarray:
    session = ort.InferenceSession(str(path), providers=["CPUExecutionProvider"])
    if session.get_inputs()[0].name != config.ONNX_INPUT_NAME:
        raise AssertionError(f"Unexpected ONNX input name {session.get_inputs()[0].name!r}")
    return session.run(None, {config.ONNX_INPUT_NAME: matrix.astype(np.float32)})[0].ravel()


def assert_parity(model: RandomForestRegressor, onnx_path: Path, matrix: np.ndarray, atol: float = 1e-3) -> float:
    """Fails loudly if the exported graph disagrees with the sklearn model. Returns the max abs difference."""
    expected = model.predict(matrix.astype(np.float32))
    actual = onnx_predict(onnx_path, matrix)
    diff = float(np.max(np.abs(expected - actual)))
    if diff > atol:
        raise AssertionError(f"ONNX/sklearn mismatch: max abs diff {diff:.6f} > {atol}")
    return diff
