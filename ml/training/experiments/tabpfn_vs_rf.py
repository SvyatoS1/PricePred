"""
Experiment (NOT part of the production pipeline): TabPFN v2 (Hollmann et al., Nature 2025) vs the Random Forest
on the same 5 features / same temporal split, plus model-agnostic SHAP (KernelExplainer) vs TreeExplainer.

Needs its own environment because of torch:
    py -3.12 -m venv ml/.venv-tabpfn
    ml/.venv-tabpfn/Scripts/pip install -r ml/training/requirements.txt tabpfn
    cd ml/training && ../.venv-tabpfn/Scripts/python -u experiments/tabpfn_vs_rf.py

Runs on CPU in ~25 min. TabPFN v2 weights are downloadable without login; newer versions require accepting a license.
"""
from __future__ import annotations

import json
import sys
import time
import warnings
from pathlib import Path

warnings.filterwarnings("ignore")
sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

import numpy as np
import shap
from scipy.stats import spearmanr
from sklearn.ensemble import RandomForestRegressor
from tabpfn import TabPFNRegressor
from tabpfn.constants import ModelVersion

from pricepred_ml import config, data_prep, evaluate, features
from pricepred_ml.train import RF_PARAMS

N_EXPLAIN, N_BACKGROUND, N_BOOT = 30, 20, 2000
OUT = Path(__file__).with_name("tabpfn_vs_rf_results.json")


def log(msg: str) -> None:
    print(msg, flush=True)


def main() -> None:
    panel = data_prep.build_monthly_panel(data_prep.load_olist_sales())
    table, extras = features.build_feature_table(panel, np.random.default_rng(config.SEED))
    train, test = features.split_temporal(table, extras["cutoff"])
    Xtr, ytr = features.to_matrix(train), train[config.TARGET].to_numpy()
    Xte, yte = features.to_matrix(test), test[config.TARGET].to_numpy()
    log(f"train {Xtr.shape} test {Xte.shape}")

    rf = RandomForestRegressor(**RF_PARAMS).fit(Xtr, ytr)
    p_rf = rf.predict(Xte)

    t = time.time()
    tabpfn = TabPFNRegressor.create_default_for_version(
        ModelVersion.V2, device="cpu", fit_mode="fit_with_cache",
        categorical_features_indices=[config.FEATURE_NAMES.index("category_encoded")],
        ignore_pretraining_limits=True,  # 9.8k rows is at the v2 10k guidance limit
    )
    tabpfn.fit(Xtr, ytr)
    log(f"TabPFN fit (incl. KV cache): {time.time() - t:.0f}s")
    t = time.time()
    p_tab = np.clip(tabpfn.predict(Xte), 0, None)
    log(f"TabPFN predict {len(Xte)} rows: {time.time() - t:.0f}s")

    # naive baseline: mean of the product's previous 3 months, no model
    trailing = (
        table.sort_values(["product_id", "period"]).groupby("product_id")[config.TARGET]
        .transform(lambda s: s.shift(1).rolling(3, min_periods=1).mean()).fillna(ytr.mean())
    )
    p_naive = trailing.reindex(test.index).to_numpy()

    results = {
        "train_mean_baseline": evaluate.regression_report(yte, np.full_like(yte, ytr.mean(), dtype=float)),
        "naive_trailing_3_month_mean": evaluate.regression_report(yte, p_naive),
        "random_forest": evaluate.regression_report(yte, p_rf),
        "tabpfn_v2": evaluate.regression_report(yte, p_tab),
        "blend_rf_tabpfn_50_50": evaluate.regression_report(yte, 0.5 * p_rf + 0.5 * p_tab),
    }
    log(f"{'model':30s} {'MAE':>7s} {'RMSE':>7s} {'R2':>7s}")
    for name, r in results.items():
        log(f"{name:30s} {r['mae']:7.3f} {r['rmse']:7.3f} {r['r2']:7.3f}")

    rng = np.random.default_rng(0)
    d_mae, d_rmse = [], []
    for _ in range(N_BOOT):
        i = rng.integers(0, len(yte), len(yte))
        d_mae.append(np.abs(yte[i] - p_tab[i]).mean() - np.abs(yte[i] - p_rf[i]).mean())
        d_rmse.append(np.sqrt(((yte[i] - p_tab[i]) ** 2).mean()) - np.sqrt(((yte[i] - p_rf[i]) ** 2).mean()))
    ci = lambda a: [float(np.percentile(a, 2.5)), float(np.percentile(a, 97.5))]  # noqa: E731
    results["paired_bootstrap_tabpfn_minus_rf"] = {"d_mae_ci95": ci(d_mae), "d_rmse_ci95": ci(d_rmse)}
    log(f"TabPFN - RF  dMAE 95% CI {ci(d_mae)}   dRMSE 95% CI {ci(d_rmse)}  (negative = TabPFN better)")
    OUT.write_text(json.dumps(results, indent=2), encoding="utf-8")

    # ---- model-agnostic SHAP via KernelExplainer vs TreeExplainer on the RF ----
    rows = np.random.default_rng(1).choice(len(Xte), N_EXPLAIN, replace=False)
    background = shap.sample(Xtr, N_BACKGROUND, random_state=0)
    t = time.time()
    kernel = shap.KernelExplainer(lambda x: np.clip(tabpfn.predict(np.asarray(x, dtype=np.float32)), 0, None), background)
    sv_tab = kernel.shap_values(Xte[rows], nsamples="auto", silent=True)
    t_kernel = time.time() - t
    log(f"KernelExplainer on TabPFN: {N_EXPLAIN} rows x {N_BACKGROUND} background in {t_kernel:.0f}s ({t_kernel / N_EXPLAIN:.1f}s/row)")

    t = time.time()
    sv_rf_tree = shap.TreeExplainer(rf).shap_values(Xte[rows])
    t_tree = time.time() - t
    kernel_rf = shap.KernelExplainer(rf.predict, background)
    sv_rf_kernel = kernel_rf.shap_values(Xte[rows], nsamples="auto", silent=True)

    names = config.FEATURE_NAMES
    imp = lambda sv: np.abs(sv).mean(axis=0)  # noqa: E731
    row_rho = lambda a, b: float(np.nanmean([spearmanr(a[i], b[i])[0] for i in range(len(a))]))  # noqa: E731
    results["shap"] = {
        "rows_explained": N_EXPLAIN, "background": N_BACKGROUND,
        "seconds_kernel_tabpfn": t_kernel, "seconds_tree_rf": t_tree,
        "mean_abs_shap_tabpfn_kernel": dict(zip(names, imp(sv_tab).tolist())),
        "mean_abs_shap_rf_tree": dict(zip(names, imp(sv_rf_tree).tolist())),
        "mean_abs_shap_rf_kernel": dict(zip(names, imp(sv_rf_kernel).tolist())),
        "rf_tree_vs_rf_kernel_mean_row_spearman": row_rho(sv_rf_tree, sv_rf_kernel),
        "tabpfn_kernel_vs_rf_tree_mean_row_spearman": row_rho(sv_tab, sv_rf_tree),
        "tabpfn_kernel_vs_rf_tree_importance_spearman": float(spearmanr(imp(sv_tab), imp(sv_rf_tree))[0]),
    }
    OUT.write_text(json.dumps(results, indent=2), encoding="utf-8")
    log(json.dumps(results["shap"], indent=2))


if __name__ == "__main__":
    main()
