"""
End-to-end offline training: Olist -> panel -> synthetic features -> RF -> metrics -> ONNX + SHAP artifacts.

    python -m pricepred_ml.train          (run from ml/training)
"""
from __future__ import annotations

import hashlib
import json
import platform
from datetime import datetime, timezone

import joblib
import numpy as np
import sklearn
from sklearn.ensemble import RandomForestRegressor

from . import config, data_prep, elasticity, evaluate, explain, export, features, synthetic

def monotonic_cst(constraints: dict[str, int] | None = None) -> list[int] | None:
    """scikit-learn's monotonic_cst list in FEATURE_NAMES order (0 = unconstrained); None when no constraint is set."""
    constraints = config.MONOTONIC_CONSTRAINTS if constraints is None else constraints
    if not constraints:
        return None
    unknown = set(constraints) - set(config.FEATURE_NAMES)
    if unknown:
        raise ValueError(f"MONOTONIC_CONSTRAINTS names unknown features: {sorted(unknown)}")
    if any(v not in (-1, 1) for v in constraints.values()):
        raise ValueError("monotonic constraints must be -1 or +1")
    return [constraints.get(name, 0) for name in config.FEATURE_NAMES]


RF_PARAMS = dict(
    n_estimators=300, min_samples_leaf=10, max_features=0.6, n_jobs=-1, random_state=config.SEED,
    monotonic_cst=monotonic_cst(),
)


def _write_json(name: str, payload: object, **kwargs) -> None:
    (config.MODELS_DIR / name).write_text(json.dumps(payload, ensure_ascii=False, **kwargs), encoding="utf-8")


def main() -> None:
    config.PROCESSED_DIR.mkdir(parents=True, exist_ok=True)
    config.MODELS_DIR.mkdir(parents=True, exist_ok=True)
    rng = np.random.default_rng(config.SEED)

    print("Loading Olist ...")
    sales = data_prep.load_olist_sales()
    panel = data_prep.build_monthly_panel(sales)
    print(f"  {panel['product_id'].nunique()} products, {len(panel)} product-months")

    table, extras = features.build_feature_table(panel, rng)
    train, test = features.split_temporal(table, extras["cutoff"])
    print(f"  temporal split at {extras['cutoff'].date()}: train={len(train)} test={len(test)}")

    X_train, y_train = features.to_matrix(train), train[config.TARGET].to_numpy()
    X_test, y_test = features.to_matrix(test), test[config.TARGET].to_numpy()

    print("Training RandomForestRegressor ...")
    model = RandomForestRegressor(**RF_PARAMS).fit(X_train, y_train)

    metrics = {
        "random_forest": evaluate.regression_report(y_test, model.predict(X_test)),
        "baseline_train_mean": evaluate.regression_report(y_test, np.full_like(y_test, y_train.mean(), dtype=float)),
    }
    for name, report in metrics.items():
        print(f"  {name:20s} " + "  ".join(f"{k}={v:.3f}" if isinstance(v, float) else f"{k}={v}" for k, v in report.items()))

    response = evaluate.price_response_report(model, table, config.FEATURE_NAMES, (table["period"] >= extras["cutoff"]).to_numpy())
    print(f"  price response (+/-10% band): optimum on upper edge for {response['optimum_at_upper_edge_pct']:.0f}% of products, "
          f"interior {response['optimum_interior_pct']:.0f}%; elasticity<0 for {response['negative_elasticity_pct']:.0f}%")

    measured = elasticity.estimate(panel, extras["cutoff"])
    print(f"  measured elasticity: overall {measured['overall']:.2f} (se {measured['overall_se']:.2f}, {measured['rows']} product-months); "
          f"on the test months {measured['test_months']:.2f}; {len(measured['by_category'])} categories")

    joblib.dump(model, config.MODELS_DIR / "random_forest_demand_model.pkl")

    onnx_path = config.MODELS_DIR / "demand_forecast_model.onnx"
    payload = export.export_onnx(model, onnx_path)
    parity = export.assert_parity(model, onnx_path, X_test)
    print(f"ONNX exported ({len(payload) / 1e6:.1f} MB), max |sklearn - onnx| = {parity:.2e}")
    model_version = f"rf-v{config.FEATURE_SCHEMA_VERSION}-{hashlib.sha256(payload).hexdigest()[:8]}"

    # SHAP: base vector per product = its most recent month; explained once, stored as JSON.
    explainer = explain.make_explainer(model)
    latest = table.sort_values("period").groupby("product_id").tail(1).reset_index(drop=True)
    latest_matrix = features.to_matrix(latest)
    shap_rows = explain.compute_shap_batch(explainer, latest_matrix)
    base_value = float(np.ravel(explainer.expected_value)[0])
    _write_json("shap_precomputed.json", {
        "model_version": model_version,
        "feature_names": config.FEATURE_NAMES,
        "base_value": base_value,
        "products": dict(zip(latest["product_id"], shap_rows)),
    })
    _write_json("sample_shap.json", {
        "product_id": latest["product_id"].iloc[0],
        "features": dict(zip(config.FEATURE_NAMES, latest_matrix[0].tolist())),
        "shap_values": shap_rows[0],
        "base_value": base_value,
    }, indent=2)

    # Golden vectors: the .NET tests assert inference parity against these known outputs.
    golden_idx = np.random.default_rng(config.SEED).choice(len(X_test), size=min(25, len(X_test)), replace=False)
    _write_json("golden_vectors.json", [
        {"features": X_test[i].tolist(), "expected": float(model.predict(X_test[i : i + 1])[0])} for i in golden_idx
    ], indent=2)

    _write_json("category_encoding.json", extras["category_encoding"], indent=2)

    _write_json("model_meta.json", {
        "model_version": model_version,
        "feature_schema_version": config.FEATURE_SCHEMA_VERSION,
        "feature_names": config.FEATURE_NAMES,
        "onnx_input_name": config.ONNX_INPUT_NAME,
        "target": "units sold per product per calendar month",
        "trained_at": datetime.now(timezone.utc).isoformat(timespec="seconds"),
        "split": {
            "type": "temporal", "train_fraction": config.TRAIN_FRACTION, "test_starts": str(extras["cutoff"].date()),
            "n_train": len(train), "n_test": len(test),
        },
        "seasonality_by_month": {str(k): v for k, v in extras["seasonality_by_month"].items()},
        "metrics": metrics,
        "price_response": response,
        "price_elasticity": measured,
        "history_months": config.HISTORY_MONTHS,
        "monotonic_constraints": config.MONOTONIC_CONSTRAINTS,
        "hyperparameters": RF_PARAMS,
        "versions": {"python": platform.python_version(), "scikit_learn": sklearn.__version__},
        "feature_importances": dict(zip(config.FEATURE_NAMES, model.feature_importances_.tolist())),
    }, indent=2)

    # Seed data for the application database (consumed by the .NET seeder in a later step).
    synthetic.generate_product_catalog(panel, rng).to_csv(config.PROCESSED_DIR / "products.csv", index=False)
    panel.rename(columns={"period": "sale_month", "demand": "quantity"}).to_csv(
        config.PROCESSED_DIR / "sales_monthly.csv", index=False)
    extras["competitor_prices"].drop(columns=["period"]).to_csv(config.PROCESSED_DIR / "competitor_prices.csv", index=False)
    synthetic.generate_clickstream(panel, rng).to_csv(config.PROCESSED_DIR / "clickstream_monthly.csv", index=False)

    print(f"Done. model_version={model_version}; artifacts in {config.MODELS_DIR}")


if __name__ == "__main__":
    main()
