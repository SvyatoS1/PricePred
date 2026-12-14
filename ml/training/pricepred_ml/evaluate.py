from __future__ import annotations

import numpy as np
import pandas as pd
from sklearn.metrics import mean_absolute_error, mean_squared_error, r2_score


def price_response_report(
    model, table: pd.DataFrame, feature_names: list[str], mask, band: float = 0.10, steps: int = 21, cost_ratio: float = 0.6
) -> dict[str, float]:
    """
    Sanity check that the model reacts to price at all. For each product (its latest row) the price is swept over
    +/-`band` around the current price and the profit-maximizing point is located. If it sits on the upper edge for
    nearly every product, the demand curve is flat or upward-sloping and the optimizer will keep recommending "raise
    the price" up to whatever limit applies. Cost is proxied as `cost_ratio` * price.
    """
    latest = table[mask].sort_values("period").groupby("product_id").tail(1)
    multipliers = np.linspace(1 - band, 1 + band, steps)
    base = latest[feature_names].to_numpy(dtype=np.float32)
    price0 = latest["price"].to_numpy(dtype=np.float32)
    n = len(latest)

    grid = np.repeat(base[:, None, :], steps, axis=1)
    grid[:, :, feature_names.index("price")] = price0[:, None] * multipliers[None, :]
    demand = model.predict(grid.reshape(-1, len(feature_names))).reshape(n, steps)
    profit = (price0[:, None] * multipliers[None, :] - cost_ratio * price0[:, None]) * demand
    best = profit.argmax(axis=1)

    mid = steps // 2
    elasticity = (demand[:, -1] - demand[:, 0]) / np.maximum(demand[:, mid], 1e-6) / (2 * band)
    return {
        "products": int(n),
        "optimum_at_upper_edge_pct": float((best == steps - 1).mean() * 100),
        "optimum_at_lower_edge_pct": float((best == 0).mean() * 100),
        "optimum_interior_pct": float(((best > 0) & (best < steps - 1)).mean() * 100),
        "negative_elasticity_pct": float((elasticity < 0).mean() * 100),
        "median_elasticity": float(np.median(elasticity)),
    }


def regression_report(y_true: np.ndarray, y_pred: np.ndarray) -> dict[str, float]:
    """
    MAE, RMSE, MAPE, R2 (as required by the spec) plus WAPE.
    MAPE is undefined for zero-demand months, so it is computed over months with demand > 0 only;
    WAPE (sum|err| / sum(actual)) is reported alongside because it is robust to zeros.
    """
    y_true = np.asarray(y_true, dtype=float)
    y_pred = np.asarray(y_pred, dtype=float)
    nonzero = y_true > 0
    return {
        "mae": float(mean_absolute_error(y_true, y_pred)),
        "rmse": float(np.sqrt(mean_squared_error(y_true, y_pred))),
        "mape_pct_nonzero": float(np.mean(np.abs((y_true[nonzero] - y_pred[nonzero]) / y_true[nonzero])) * 100),
        "wape_pct": float(np.abs(y_true - y_pred).sum() / y_true.sum() * 100),
        "r2": float(r2_score(y_true, y_pred)),
        "n": int(len(y_true)),
        "n_nonzero": int(nonzero.sum()),
    }
