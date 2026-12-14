"""
NEW (2026-11-30): stability of the category price elasticity E over time (reviewer RT-004, plan item 3).

Uses the production estimator unchanged (ml/training/pricepred_ml/elasticity.py: log-log, product + category-month fixed
effects, standard errors clustered by product, months with sales only) and adds:

  (a) pooled_break_test   all months, regressors log p and log p x 1[test month], same fixed effects and clustering:
                          a formal test that E differs between the training and the test months;
  (b) rolling_elasticity  6-month windows with step 3, quarters, and an expanding window from the first month;
  (c) specification       the same training months under other specifications (no category-month FE; product FE only;
                          month FE + product FE; clusters by category);
  (d) freight diagnostic  Olist has no cost or promotion data. The only candidate shifter is the freight paid on the item
                          (olist_order_items.freight_value). Its first-stage strength is reported and a just-identified 2SLS
                          estimate is shown for completeness ONLY: freight is paid by the buyer, so it is part of what the buyer
                          pays and enters demand directly - the exclusion restriction is implausible. Not a valid instrument.

Nothing in production is changed. Outputs: Evidence/E2_pricing_simulation/elasticity_stability/.

    ml/.venv/Scripts/python -u Evidence/E2_pricing_simulation/reproduction/elasticity_stability.py
"""
from __future__ import annotations

import sys
sys.dont_write_bytecode = True
import json
from pathlib import Path

import numpy as np
import pandas as pd
from scipy import stats

REPO = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(REPO / "ml" / "training"))
from pricepred_ml import config, data_prep, elasticity  # noqa: E402

OUT = REPO / "Evidence" / "E2_pricing_simulation" / "elasticity_stability"


def sold_frame(panel: pd.DataFrame) -> pd.DataFrame:
    sold = panel[panel["demand"] > 0].copy()
    sold["lq"] = np.log(sold["demand"])
    sold["lp"] = np.log(sold["price"])
    sold["cat_month"] = sold["category"].astype(str) + sold["period"].astype(str)
    sold["month"] = sold["period"].astype(str)
    return sold


def ols_within(d: pd.DataFrame, y: str, xs: list[str], fe: list[str], cluster: str = "product_id") -> dict:
    """OLS after absorbing `fe` by alternating projections; cluster-robust CR0 covariance (no small-sample factor, as elasticity.fe_slope)."""
    w = elasticity.within(d, [y] + xs, fe) if fe else d[[y] + xs].astype(float) - d[[y] + xs].astype(float).mean()
    X, Y = w[xs].to_numpy(), w[y].to_numpy()
    xtx_inv = np.linalg.inv(X.T @ X)
    b = xtx_inv @ X.T @ Y
    u = Y - X @ b
    g = d[cluster].to_numpy()
    scores = pd.DataFrame(X * u[:, None]).groupby(g).sum().to_numpy()
    G, n, k = scores.shape[0], len(Y), len(xs)
    adj = 1.0   # CR0, as the shipped estimator (elasticity.fe_slope), so SEs are comparable to the thesis
    V = adj * xtx_inv @ (scores.T @ scores) @ xtx_inv
    se = np.sqrt(np.diag(V))
    return {"b": b, "se": se, "V": V, "n": n, "clusters": G}


def row(label: str, months: pd.Series, d: pd.DataFrame, fe=("product_id", "cat_month"), cluster="product_id") -> dict:
    if len(d) < 30 or d["product_id"].nunique() < 10:
        return {"window": label, "n_rows": len(d), "estimate": None}
    try:
        r = ols_within(d, "lq", ["lp"], list(fe), cluster)
    except np.linalg.LinAlgError:
        return {"window": label, "n_rows": len(d), "estimate": None}
    b, se = float(r["b"][0]), float(r["se"][0])
    return {"window": label, "first_month": str(months.min().date())[:7], "last_month": str(months.max().date())[:7],
            "n_rows": r["n"], "n_products": int(d["product_id"].nunique()), "n_clusters": r["clusters"],
            "estimate": b, "se": se, "ci95_low": b - 1.96 * se, "ci95_high": b + 1.96 * se,
            "abs_gt_1": bool(abs(b) > 1), "ci_excludes_minus1": bool(b + 1.96 * se < -1 or b - 1.96 * se > -1)}


def freight_by_product_month(panel: pd.DataFrame) -> pd.DataFrame:
    od = config.OLIST_DIR
    items = pd.read_csv(od / "olist_order_items_dataset.csv", usecols=["order_id", "product_id", "freight_value"])
    orders = pd.read_csv(od / "olist_orders_dataset.csv", usecols=["order_id", "order_status", "order_purchase_timestamp"],
                         parse_dates=["order_purchase_timestamp"])
    orders = orders[orders["order_status"].isin(config.VALID_ORDER_STATUSES)]
    s = items.merge(orders, on="order_id")
    s["period"] = s["order_purchase_timestamp"].dt.to_period("M").dt.to_timestamp()
    f = s.groupby(["product_id", "period"])["freight_value"].mean().rename("freight").reset_index()
    return f


def main() -> None:
    OUT.mkdir(parents=True, exist_ok=True)
    panel = data_prep.build_monthly_panel(data_prep.load_olist_sales())
    cutoff = data_prep.temporal_split_cutoff(panel["period"])
    sold = sold_frame(panel)
    train, test = sold[sold["period"] < cutoff], sold[sold["period"] >= cutoff]

    # consistency with the shipped estimator
    b_tr, se_tr, _ = elasticity.fe_slope(train.drop(columns=["cat_month"]))
    b_te, se_te, _ = elasticity.fe_slope(test.drop(columns=["cat_month"]))
    meta = json.loads((config.MODELS_DIR / "model_meta.json").read_text(encoding="utf-8"))["price_elasticity"]
    assert abs(b_tr - meta["overall_raw"]) < 1e-6 and abs(b_te - meta["test_months"]) < 1e-6, (b_tr, b_te)
    results: dict = {"cutoff_test_starts": str(cutoff.date()),
                     "shipped": {"train": b_tr, "train_se_unadjusted": se_tr, "test": b_te, "test_se_unadjusted": se_te}}

    # (a) pooled break test
    s = sold.copy()
    s["is_test"] = (s["period"] >= cutoff).astype(float)
    s["lp_x_test"] = s["lp"] * s["is_test"]
    r = ols_within(s, "lq", ["lp", "lp_x_test"], ["product_id", "cat_month"])
    b_int, se_int = float(r["b"][1]), float(r["se"][1])
    z = b_int / se_int
    results["pooled_break_test"] = {
        "spec": "lq ~ lp + lp*1[test]; FE product + category-month; clustered by product",
        "n_rows": r["n"], "n_clusters": r["clusters"],
        "elasticity_train_months": float(r["b"][0]), "se_train": float(r["se"][0]),
        "interaction_test_minus_train": b_int, "se_interaction": se_int,
        "ci95": [b_int - 1.96 * se_int, b_int + 1.96 * se_int], "z": z, "p_value_two_sided": float(2 * stats.norm.sf(abs(z))),
        "elasticity_test_months_implied": float(r["b"][0] + b_int),
        "naive_independent_comparison": {"diff": b_te - b_tr, "se": float(np.hypot(meta["overall_se"], meta["test_months_se"]))},
    }
    results["pooled_break_test"]["note"] = (
        "ONE product fixed effect across both periods: the slope is then also identified from shifts of a product's price LEVEL "
        "between the periods, so these coefficients are NOT the two shipped estimates. See fully_interacted_break_test.")
    nv = results["pooled_break_test"]["naive_independent_comparison"]
    nv["z"] = nv["diff"] / nv["se"]
    nv["p_value_two_sided"] = float(2 * stats.norm.sf(abs(nv["z"])))

    # (a') fully interacted: product x period FE (category-month already nests the period). The two slopes are then EXACTLY
    # the shipped train / test estimates; clustering by product gives their covariance (the same products appear in both).
    s["is_train"] = 1.0 - s["is_test"]
    s["lp_train"] = s["lp"] * s["is_train"]
    s["lp_test"] = s["lp"] * s["is_test"]
    s["product_period"] = s["product_id"].astype(str) + "_" + s["is_test"].astype(int).astype(str)
    r = ols_within(s, "lq", ["lp_train", "lp_test"], ["product_period", "cat_month"])
    b1, b2 = float(r["b"][0]), float(r["b"][1])
    V = r["V"]
    se_d = float(np.sqrt(V[0, 0] + V[1, 1] - 2 * V[0, 1]))
    zf = (b2 - b1) / se_d
    results["fully_interacted_break_test"] = {
        "spec": "lq ~ lp*1[train] + lp*1[test]; FE product x period + category-month; clustered by product (CR0)",
        "n_rows": r["n"], "n_clusters": r["clusters"],
        "elasticity_train": b1, "se_train": float(np.sqrt(V[0, 0])), "elasticity_test": b2, "se_test": float(np.sqrt(V[1, 1])),
        "cov_train_test": float(V[0, 1]), "corr_train_test": float(V[0, 1] / np.sqrt(V[0, 0] * V[1, 1])),
        "diff_test_minus_train": b2 - b1, "se_diff": se_d, "ci95": [b2 - b1 - 1.96 * se_d, b2 - b1 + 1.96 * se_d],
        "z": zf, "p_value_two_sided": float(2 * stats.norm.sf(abs(zf))),
        "matches_shipped": bool(abs(b1 - b_tr) < 1e-6 and abs(b2 - b_te) < 1e-6),
    }

    # (b) rolling windows
    months = pd.Series(sorted(sold["period"].unique()))
    rows = []
    for i in range(0, len(months) - 5, 3):
        m = months.iloc[i:i + 6]
        rows.append({"scheme": "rolling_6m_step3", **row(f"{str(m.iloc[0].date())[:7]}..{str(m.iloc[-1].date())[:7]}", m,
                                                          sold[sold["period"].isin(m)])})
    for q, grp in sold.groupby(sold["period"].dt.to_period("Q")):
        m = pd.Series(sorted(grp["period"].unique()))
        rows.append({"scheme": "quarter", **row(str(q), m, grp)})
    for j in range(5, len(months)):
        m = months.iloc[:j + 1]
        rows.append({"scheme": "expanding", **row(f"..{str(m.iloc[-1].date())[:7]}", m, sold[sold["period"].isin(m)])})
    windows = pd.DataFrame(rows)
    windows["in_test_period"] = windows["first_month"].fillna("") >= str(cutoff.date())[:7]
    windows.to_csv(OUT / "elasticity_by_window.csv", index=False, float_format="%.6f")

    # (c) specifications on the training months
    spec_rows = []
    for label, fe, cl in (("production: FE product + category-month, cluster product", ("product_id", "cat_month"), "product_id"),
                          ("FE product + category-month, cluster category", ("product_id", "cat_month"), "category"),
                          ("FE product + month (no category-month)", ("product_id", "month"), "product_id"),
                          ("FE product only", ("product_id",), "product_id"),
                          ("no FE (pooled cross-section)", (), "product_id")):
        for scope, d in (("train", train), ("test", test)):
            spec_rows.append({"specification": label, "scope": scope, **row(scope, d["period"], d, fe, cl)})
    pd.DataFrame(spec_rows).drop(columns=["window"]).to_csv(OUT / "elasticity_specifications.csv", index=False, float_format="%.6f")

    # (d) freight diagnostic (NOT a valid instrument, see docstring)
    fr = freight_by_product_month(panel)
    sf = sold.merge(fr, on=["product_id", "period"], how="inner")
    sf = sf[sf["freight"] > 0].copy()
    sf["lf"] = np.log(sf["freight"])
    iv = {}
    for scope, d in (("train", sf[sf["period"] < cutoff]), ("test", sf[sf["period"] >= cutoff])):
        w = elasticity.within(d, ["lq", "lp", "lf"], ["product_id", "cat_month"])
        fs = ols_within(d, "lp", ["lf"], ["product_id", "cat_month"])
        rf = ols_within(d, "lq", ["lf"], ["product_id", "cat_month"])
        pi, se_pi = float(fs["b"][0]), float(fs["se"][0])
        x, y, zz = w["lp"].to_numpy(), w["lq"].to_numpy(), w["lf"].to_numpy()
        b_iv = float((zz @ y) / (zz @ x))
        u = y - b_iv * x
        sc = pd.Series(zz * u).groupby(d["product_id"].to_numpy()).sum()
        se_iv = float(np.sqrt((sc ** 2).sum()) / abs(zz @ x))
        iv[scope] = {"n_rows": int(len(d)), "first_stage_coef_log_freight": pi, "first_stage_se": se_pi,
                     "first_stage_F_clustered": (pi / se_pi) ** 2, "reduced_form_coef": float(rf["b"][0]),
                     "iv_estimate_NOT_VALID": b_iv, "iv_se": se_iv,
                     "within_corr_log_price_log_freight": float(np.corrcoef(x, zz)[0, 1])}
    results["freight_diagnostic"] = {"warning": "freight is paid by the buyer and enters demand directly; exclusion restriction "
                                                "implausible; shown only to document why no instrument is claimed", **iv}

    w6 = windows[(windows["scheme"] == "rolling_6m_step3") & windows["estimate"].notna()]
    results["rolling_summary"] = {"n_windows": int(len(w6)), "share_abs_gt_1_pct": float(100 * w6["abs_gt_1"].mean()),
                                  "min": float(w6["estimate"].min()), "max": float(w6["estimate"].max()),
                                  "cochran_Q": None}
    # heterogeneity of the non-overlapping quarters (inverse-variance, Cochran's Q)
    qq = windows[(windows["scheme"] == "quarter") & windows["estimate"].notna() & (windows["n_rows"] >= 100)]
    wts = 1 / qq["se"] ** 2
    pooled = float((wts * qq["estimate"]).sum() / wts.sum())
    Q = float((wts * (qq["estimate"] - pooled) ** 2).sum())
    results["quarter_heterogeneity"] = {"n_quarters": int(len(qq)), "pooled": pooled, "cochran_Q": Q, "df": int(len(qq) - 1),
                                        "p_value": float(stats.chi2.sf(Q, len(qq) - 1)),
                                        "I2_pct": float(max(0.0, (Q - (len(qq) - 1)) / Q) * 100) if Q > 0 else 0.0,
                                        "min_rows_per_quarter": 100}
    (OUT / "elasticity_stability_summary.json").write_text(json.dumps(results, indent=2, ensure_ascii=False), encoding="utf-8")
    print(json.dumps(results, indent=2, ensure_ascii=False))
    pd.set_option("display.width", 250)
    print(windows[["scheme", "window", "n_rows", "n_products", "estimate", "se", "ci95_low", "ci95_high"]].round(3).to_string(index=False))
    print(pd.read_csv(OUT / "elasticity_specifications.csv")[["specification", "scope", "n_rows", "estimate", "se"]].round(3).to_string(index=False))

    figure(windows, b_tr, cutoff)


def figure(windows: pd.DataFrame, b_tr: float, cutoff: pd.Timestamp) -> None:
    """Needs matplotlib (not in ml/.venv): run `--figure-only` with ml/.venv-tabpfn/Scripts/python."""
    try:
        import matplotlib
    except ImportError:
        print("matplotlib not installed: rerun with --figure-only under ml/.venv-tabpfn")
        return
    matplotlib.use("Agg")
    import matplotlib.pyplot as plt
    fig, ax = plt.subplots(figsize=(9, 4.2))
    for scheme, marker, color in (("rolling_6m_step3", "o", "#2b6cb0"), ("expanding", "s", "#9aa5b1")):
        d = windows[(windows["scheme"] == scheme) & windows["estimate"].notna()]
        x = pd.to_datetime(d["last_month"]) + pd.Timedelta(days=6 if scheme == "rolling_6m_step3" else 0)
        ax.errorbar(x, d["estimate"], yerr=1.96 * d["se"], fmt=marker, color=color, capsize=3, ms=4, zorder=3 if scheme == "rolling_6m_step3" else 2,
                    label={"rolling_6m_step3": "6-міс. вікно (крок 3), кінець вікна", "expanding": "розширюване вікно"}[scheme])
    ax.axhline(-1, color="#c53030", lw=1, ls="--", label="E = −1")
    ax.axhline(b_tr, color="#2f855a", lw=1, ls=":", label=f"навчальна оцінка {b_tr:.3f}")
    ax.axvline(cutoff, color="black", lw=0.8)
    ax.text(cutoff, ax.get_ylim()[1], " тест", va="top", fontsize=8)
    ax.set_ylabel("E (95 % ДІ)")
    ax.set_title("Оцінка цінової еластичності за часовими вікнами (FE товар + категорія×місяць)")
    ax.legend(fontsize=8, loc="lower left")
    fig.tight_layout()
    fig.savefig(OUT / "elasticity_by_window.png", dpi=150)


def figure_only() -> None:
    summary = json.loads((OUT / "elasticity_stability_summary.json").read_text(encoding="utf-8"))
    figure(pd.read_csv(OUT / "elasticity_by_window.csv"), summary["shipped"]["train"], pd.Timestamp(summary["cutoff_test_starts"]))


if __name__ == "__main__":
    figure_only() if "--figure-only" in sys.argv else main()
