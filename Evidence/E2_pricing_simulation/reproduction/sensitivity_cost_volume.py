"""
NEW (2026-11-30): E2 sensitivity to the synthetic cost ratio c/p0 and to the volume-cap threshold gamma_vol.

Complements the elasticity sensitivity in reproduce_e1_e2.py (function `sensitivity`). Uses the saved E2 input
(raw/e2_input_dataset.csv: 1 916 SKUs, seed-42 forecast d0 at the current price, category elasticities) and the
ORIGINAL optimizer mirror (experiments/run_section4_v4_benchmarks.production_recommendation), unmodified.

Grid: c/p0 in {0.50, 0.55, ..., 0.75} (the same ratio for every SKU) or "synthetic" (the per-SKU U(0.50, 0.75) costs used in
E2), gamma_vol in {2, 5, 10} %, overall elasticity E in {-0.956 (train), -1.402 (test)} applied category-scaled, as the
`category_scaled` variant of the elasticity sensitivity. Both normal and emergency-deficit modes (the cap is off in emergency).

With a cost override the corridor is rebuilt as in synthetic.generate_product_catalog: min_price = max(0.80*p0, margin floor rounded
up to the cent), max_price = max(1.25*p0, min_price). The current price p0 is kept.

    ml/.venv/Scripts/python -u Evidence/E2_pricing_simulation/reproduction/sensitivity_cost_volume.py
"""
from __future__ import annotations

import sys
sys.dont_write_bytecode = True
from pathlib import Path

import numpy as np
import pandas as pd

HERE = Path(__file__).resolve()
REPO = HERE.parents[3]
sys.path.insert(0, str(REPO / "Evidence" / "E1_model_accuracy" / "reproduction"))
import reproduce_e1_e2 as rep  # noqa: E402  (imports the original experiment module as rep.s4)

s4 = rep.s4
E2 = REPO / "Evidence" / "E2_pricing_simulation"
OUT = E2 / "sensitivity_analysis"


def with_cost_ratio(df: pd.DataFrame, ratio: float | None) -> pd.DataFrame:
    if ratio is None:
        return df.copy()
    out = df.copy()
    out["cost"] = (out["p0"] * ratio).round(2)
    floor = np.ceil(out["cost"] / (1 - out["min_margin"]) * 100) / 100
    out["min_price"] = np.maximum((out["p0"] * 0.80).round(2), floor)
    out["max_price"] = np.maximum((out["p0"] * 1.25).round(2), out["min_price"])
    return out


def main() -> None:
    df0 = pd.read_csv(E2 / "raw" / "e2_input_dataset.csv")
    el = rep.json.loads((s4.MODEL_DIR / "model_meta.json").read_text(encoding="utf-8"))["price_elasticity"]
    overall, test = el["overall"], el["test_months"]
    e_cat = df0["elasticity_category"].to_numpy()

    # self-check: the unmodified setting reproduces the saved E2 portfolio summary
    saved = pd.read_csv(E2 / "metrics" / "e2_portfolio_summary.csv").query("source.str.startswith('reproduced')", engine="python").set_index("mode")
    chk = rep.summarize(df0, rep.recommend(df0, e_cat, emergency=False))
    assert abs(chk["expected_gross_profit_change_pct_portfolio"] - saved.loc["normal", "expected_gross_profit_change_pct_portfolio"]) < 1e-3

    original_cap = s4.MAX_VOLUME_LOSS
    rows = []
    ratios = [None] + [round(x, 2) for x in np.arange(0.50, 0.751, 0.05)]
    for e_label, e in (("train_estimate", overall), ("test_months_estimate", test)):
        e_vec = e_cat * (e / overall)
        for ratio in ratios:
            df = with_cost_ratio(df0, ratio)
            for cap in (0.02, 0.05, 0.10):
                s4.MAX_VOLUME_LOSS = cap
                for mode, emergency in (("normal", False), ("emergency", True)):
                    if emergency and cap != 0.05:
                        continue   # the cap is off in emergency mode: one row per (E, ratio) is enough
                    rec = rep.recommend(df, e_vec, emergency)
                    s = rep.summarize(df, rec)
                    rows.append({"elasticity_point": e_label, "elasticity_overall": e,
                                 "cost_ratio": "synthetic U(0.50,0.75)" if ratio is None else ratio,
                                 "mean_cost_ratio": float((df["cost"] / df["p0"]).mean()),
                                 "gamma_vol_pct": cap * 100 if not emergency else None, "mode": mode,
                                 "mean_recommended_price": float(rec["price"].mean()), **s})
    s4.MAX_VOLUME_LOSS = original_cap
    res = pd.DataFrame(rows)
    OUT.mkdir(parents=True, exist_ok=True)
    res.to_csv(OUT / "e2_sensitivity_cost_volume.csv", index=False, float_format="%.6f")
    cols = ["elasticity_point", "cost_ratio", "gamma_vol_pct", "mode", "mean_change_pct", "expected_units_change_pct",
            "expected_revenue_change_pct", "expected_gross_profit_change_pct_portfolio", "upper_pct", "volume_cap_pct",
            "interior_pct", "lower_pct"]
    pd.set_option("display.width", 250)
    print(res[[c for c in dict.fromkeys(cols)]].round(2).to_string(index=False))


if __name__ == "__main__":
    main()
