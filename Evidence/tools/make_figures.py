"""
Publication figures (PNG, 300 dpi) from the evidence tables. Reads only Evidence/**/*.csv produced by build_evidence_tables.py
and the reproduction scripts; computes nothing new except what is drawn.

matplotlib is not installed in ml/.venv; it IS in the project's other venv, so (no new installs):
    ml/.venv-tabpfn/Scripts/python Evidence/tools/make_figures.py
"""
from __future__ import annotations

from pathlib import Path

import matplotlib

matplotlib.use("Agg")
import matplotlib.pyplot as plt  # noqa: E402
import numpy as np  # noqa: E402
import pandas as pd  # noqa: E402

REPO = Path(__file__).resolve().parents[2]
EV = REPO / "Evidence"
E1, E2, E3 = EV / "E1_model_accuracy", EV / "E2_pricing_simulation", EV / "E3_performance"

# validated reference palette (dataviz skill references/palette.md), light mode, fixed categorical order
S1, S2, S3, S4 = "#257de0", "#f47230", "#00b894", "#f2a600"
INK, INK2, GRID, AXIS = "#191919", "#666666", "#e7e7e7", "#c2c2c2"
plt.rcParams.update({
    "figure.dpi": 100, "savefig.dpi": 300, "font.size": 9, "axes.edgecolor": AXIS, "axes.labelcolor": INK2,
    "xtick.color": INK2, "ytick.color": INK2, "axes.titlecolor": INK, "axes.titlesize": 10, "axes.grid": True,
    "grid.color": GRID, "grid.linewidth": 0.6, "axes.axisbelow": True, "axes.spines.top": False, "axes.spines.right": False,
    "legend.frameon": False, "font.family": "DejaVu Sans",
})
NAMES = {"RF14": "RF D (v4, 14)", "RF13": "RF v3 (13)", "RF7": "RF v2 (7)", "GB14": "Градієнтний бустинг",
         "LR14": "Лінійна регресія", "NAIVE_LAST": "Наївна: попер. місяць", "NAIVE_MEAN3": "Наївна: середнє 3 міс."}
made: list[Path] = []
TAGS = {"original": "оригінальний прогін", "reproduced": "відтворення", "reproduced_run1_docker_running": "відтворення, прогін 1",
        "reproduced_run2_docker_stopped": "відтворення, прогін 2", "reproduced_matched_settings": "відтворення, налаштування як в оригіналі",
        "reproduced_autotuned_settings": "відтворення, автоналаштування образу", "run1_docker_running": "прогін 1, Docker працює",
        "run2_docker_stopped": "прогін 2, Docker зупинено"}


def save(fig, path: Path, note: str) -> None:
    import textwrap
    width = int(fig.get_figwidth() * 19)   # ~characters per line at 6.5 pt
    lines = textwrap.wrap(note, width)
    fig.text(0.01, 0.005, "\n".join(lines), fontsize=6.5, color=INK2, ha="left", va="bottom")
    fig.tight_layout(rect=(0, 0.03 * len(lines), 1, 1))
    path.parent.mkdir(parents=True, exist_ok=True)
    fig.savefig(path, facecolor="white")
    plt.close(fig)
    made.append(path)


def e1() -> None:
    sm = pd.read_csv(E1 / "metrics" / "e1_metrics_summary.csv")
    ps = pd.read_csv(E1 / "metrics" / "e1_metrics_per_seed.csv")
    src = "original_2026-11-17"
    for metric, label, fname, better in (("mae", "MAE, од. / SKU-місяць (менше — краще)", "e1_mae_comparison.png", "low"),
                                         ("r2", "R² (більше — краще)", "e1_r2_comparison.png", "high")):
        d = sm[(sm.source == src) & (sm.metric == metric)].set_index("model_key")
        order = d["mean"].sort_values(ascending=(better == "high")).index.tolist()
        fig, ax = plt.subplots(figsize=(6.4, 3.4))
        y = np.arange(len(order))
        ax.barh(y, d.loc[order, "mean"], height=0.55, color=S1, xerr=d.loc[order, "std_ddof1"], ecolor=INK2, capsize=2)
        for i, k in enumerate(order):   # individual seeds as dots
            v = ps[(ps.source == src) & (ps.model_key == k)][metric]
            ax.scatter(v, np.full(len(v), i), s=9, color=INK, zorder=3, linewidths=0)
            ax.text(d.loc[k, "mean"], i + 0.36, f"{d.loc[k, 'mean']:.3f}", fontsize=7, color=INK, va="center")
        ax.set_yticks(y, [NAMES[k] for k in order])
        ax.set_xlabel(label)
        lo = min(d["min"]) * 0.9 if metric == "mae" else 0
        ax.set_xlim(lo, max(d["max"]) * 1.06)
        ax.set_title(f"E1: {metric.upper() if metric == 'mae' else 'R²'} на тестовому періоді (2018-01..2018-08), 9 342 SKU-місяці")
        save(fig, E1 / "figures" / fname, "Стовпці: середнє 5 зерен; вуса: вибіркове std; точки: окремі зерна (одне фіксоване часове розбиття). "
             "Джерело: experiments/section4_v4_results.json (ідентично відтворено 2026-11-30).")

    fi = pd.read_csv(E1 / "metrics" / "e1_feature_importance.csv")
    d = fi[fi.source == src].sort_values("mean_mdi")
    fig, ax = plt.subplots(figsize=(6.4, 4.2))
    ax.barh(d["feature"], d["mean_mdi_pct"], xerr=100 * d["std_mdi_ddof1"], height=0.6, color=S1, ecolor=INK2, capsize=2)
    for i, v in enumerate(d["mean_mdi_pct"]):
        ax.text(v + 0.6, i, f"{v:.1f}%", fontsize=7, va="center", color=INK)
    ax.set_xlabel("важливість MDI, % (середнє ± std, 5 зерен)")
    ax.set_title("E1: важливість ознак RF D (MDI, навчальні дані)")
    save(fig, E1 / "figures" / "e1_feature_importance.png",
         "MDI упереджена на користь ознак з багатьма значеннями і не вимірює причинний ціновий ефект. Джерело: section4_v4_results.json.")

    rb = E1 / "processed" / "e1_residuals_by_demand_bucket.csv"
    if rb.exists():
        r = pd.read_csv(rb)
        r = r[(r.model_key == "RF14") & (r.actual_demand_bucket != "ALL")]
        fig, ax = plt.subplots(figsize=(6.4, 3.2))
        ax.bar(r["actual_demand_bucket"], r["mean_residual_pred_minus_actual"], color=S1, width=0.6)
        ax.axhline(0, color=AXIS, lw=1)
        for i, (v, n) in enumerate(zip(r["mean_residual_pred_minus_actual"], r["n"])):
            ax.text(i, v + (0.15 if v >= 0 else -0.15), f"{v:+.2f}\n(n={n})", ha="center", va="bottom" if v >= 0 else "top", fontsize=7)
        ax.set_xlabel("група фактичного місячного попиту, од.")
        ax.set_ylabel("середній залишок (прогноз − факт)")
        ax.set_title("E1: зміщення RF D за рівнем попиту (зерно 42, тест)")
        save(fig, E1 / "figures" / "e1_residuals_by_demand_bucket.png",
             "Завищення нульових/низьких і заниження високих місяців (регресія до середнього). Джерело: e1_test_predictions_seed42.csv.")


def e2() -> None:
    per = pd.read_csv(E2 / "per_sku_results" / "e2_per_sku_results.csv")
    fig, ax = plt.subplots(figsize=(6.4, 3.2))
    bins = np.arange(0, 21.5, 0.5)
    ax.hist(per["normal_price_change_pct"], bins=bins, color=S1, label="штатний режим", rwidth=0.85)
    ax.hist(per["emergency_price_change_pct"], bins=bins, color=S2, label="режим дефіциту", rwidth=0.85)
    ax.set_xlabel("зміна рекомендованої ціни відносно поточної, %")
    ax.set_ylabel("SKU")
    ax.legend(loc="upper center")
    ax.set_title(f"E2 (аналітична симуляція): розподіл зміни ціни, {len(per)} SKU")
    save(fig, E2 / "figures" / "e2_price_change_distribution.png",
         "Не емпіричний результат: модельне очікування із синтетичною собівартістю і сталою еластичністю категорії. Джерело: e2_per_sku_results.csv.")

    s = pd.read_csv(E2 / "metrics" / "e2_portfolio_summary.csv")
    s = s[s.source == "original_2026-11-17"].set_index("mode")
    metrics = [("expected_units_change_pct", "обсяг"), ("expected_revenue_change_pct", "виручка"),
               ("expected_gross_profit_change_pct_portfolio", "валовий прибуток")]
    fig, ax = plt.subplots(figsize=(6.4, 3.2))
    x = np.arange(len(metrics))
    for j, (mode, col, lab) in enumerate((("normal", S1, "штатний режим"), ("emergency", S2, "режим дефіциту"))):
        vals = [s.loc[mode, m] for m, _ in metrics]
        ax.bar(x + (j - 0.5) * 0.36, vals, width=0.34, color=col, label=lab)
        for xi, v in zip(x, vals):
            ax.text(xi + (j - 0.5) * 0.36, v + (0.6 if v >= 0 else -0.6), f"{v:+.2f}%", ha="center",
                    va="bottom" if v >= 0 else "top", fontsize=7)
    ax.axhline(0, color=AXIS, lw=1)
    ax.set_xticks(x, [m[1] for m in metrics])
    ax.set_ylabel("очікувана зміна відносно статус-кво, %")
    ax.set_ylim(-22, 34)
    ax.legend(loc="upper left")
    ax.set_title("E2 (аналітична симуляція): очікуваний ефект для портфеля проти незмінних цін")
    save(fig, E2 / "figures" / "e2_expected_profit_comparison.png",
         "Очікувані значення за d(p)=d_RF(p0)(p/p0)^e; не виміряні результати. Джерело: experiments/section4_v4_results.json (deficit).")

    fig, ax = plt.subplots(figsize=(6.4, 2.6))
    cats = [("Upper", "верхня межа коридору", S2), ("VolumeCap", "обмеження обсягу 5%", S1), ("Lower", "нижня межа", S3),
            ("Interior", "внутрішній оптимум", S4)]
    for i, mode in enumerate(("normal", "emergency")):
        left = 0.0
        vc = per[f"{mode}_binding_bound"].value_counts(normalize=True) * 100
        for k, lab, col in cats:
            v = float(vc.get(k, 0))
            if v > 0:
                ax.barh(i, v, left=left, color=col, height=0.5, edgecolor="white", linewidth=2,
                        label=lab if lab not in ax.get_legend_handles_labels()[1] else None)
                ax.text(left + v / 2, i, f"{lab}\n{v:.0f}%", ha="center", va="center", fontsize=7, color="white")
                left += v
    ax.set_yticks([0, 1], ["штатний", "дефіцит"])
    ax.set_xlim(0, 100)
    ax.set_xlabel("частка SKU, %")
    ax.legend(loc="upper center", bbox_to_anchor=(0.5, -0.45), ncol=4, fontsize=7)
    ax.set_title("E2: яке правило визначило рекомендовану ціну")
    save(fig, E2 / "figures" / "e2_guardrail_binding.png", "Джерело: e2_per_sku_results.csv (binding_bound).")

    sa = E2 / "sensitivity_analysis" / "e2_sensitivity_decision.csv"
    if sa.exists():
        a = pd.read_csv(sa)
        a = a[(a.variant == "category_scaled") & a.point.str.startswith("grid_")]
        panels = [("mean_change_pct", "середня зміна ціни, %"), ("expected_gross_profit_change_pct_portfolio", "очікувана зміна валового прибутку, %"),
                  ("expected_units_change_pct", "очікувана зміна обсягу, %"), ("volume_cap_pct", "SKU під обмеженням обсягу 5%, %"),
                  ("edge_pct", "SKU на межі коридору, %")]
        fig, axes = plt.subplots(2, 3, figsize=(9.6, 5.6))
        for ax, (col, lab) in zip(axes.flat, panels):
            for mode, c, ml in (("normal", S1, "штатний"), ("emergency", S2, "дефіцит")):
                d = a[a["mode"] == mode].sort_values("elasticity_overall")
                ax.plot(d["elasticity_overall"], d[col], color=c, lw=2, label=ml)
            ax.axvspan(-1.3285, -0.5843, color=GRID, alpha=0.7, lw=0)
            ax.axvline(-0.956, color=INK2, lw=1, ls="--")
            ax.axvline(-1.4025, color=INK2, lw=1, ls=":")
            ax.set_title(lab, fontsize=8.5)
            ax.set_xlabel("загальна еластичність в оптимізаторі")
        axes.flat[0].legend(loc="upper left", fontsize=7)
        ax = axes.flat[5]
        ax.axis("off")
        ax.text(0, 0.8, "сіра смуга: 95% ДІ навчальної оцінки\n[-1,33; -0,58]\nштрихова: навчальна оцінка -0,956\n"
                        "пунктирна: оцінка на тесті -1,40\n\nеластичності категорій масштабовано\nпропорційно (category_scaled)",
                fontsize=8, color=INK2, va="top")
        fig.suptitle("Чутливість E2 (НОВЕ відтворення, 2026-11-30): рекомендація залежно від прийнятої еластичності", fontsize=10, color=INK)
        save(fig, E2 / "figures" / "e2_sensitivity_decision.png", "Джерело: e2_sensitivity_decision.csv. Аналітичний розрахунок, не емпірична перевірка.")

    sb = E2 / "sensitivity_analysis" / "e2_sensitivity_robustness.csv"
    if sb.exists():
        b = pd.read_csv(sb)
        b = b[b.point.str.startswith("grid_")]
        fig, axes = plt.subplots(1, 2, figsize=(9.6, 3.4))
        for ax, (col, lab) in zip(axes, (("expected_gross_profit_change_pct_portfolio", "зміна валового прибутку, %"),
                                         ("expected_units_change_pct", "зміна обсягу, %"))):
            for mode, c in (("normal", S1), ("emergency", S2)):
                d = b[b["mode"] == mode].sort_values("true_elasticity_overall")
                ax.plot(d["true_elasticity_overall"], d[col], color=c, lw=2, label=f"{ {'normal': 'штатний', 'emergency': 'дефіцит'}[mode]}: ціни ухвалено з e = -0,956")
                if col.startswith("expected_gross"):
                    ax.plot(d["true_elasticity_overall"], d["production_rule_with_true_e_gross_profit_change_pct"], color=c, lw=1, ls="--",
                            label=f"{ {'normal': 'штатний', 'emergency': 'дефіцит'}[mode]}: те саме правило з істинною e")
            ax.axvspan(-1.3285, -0.5843, color=GRID, alpha=0.7, lw=0)
            ax.axvline(-1.4025, color=INK2, lw=1, ls=":")
            ax.axhline(0, color=AXIS, lw=1)
            ax.set_xlabel("істинна загальна еластичність (оцінка результату)")
            ax.set_title(lab, fontsize=9)
        axes[0].legend(fontsize=6.5, loc="upper left")
        fig.suptitle("Стійкість E2 (НОВЕ): виробничі ціни за іншої істинної еластичності", fontsize=10, color=INK)
        save(fig, E2 / "figures" / "e2_sensitivity_robustness.png", "Джерело: e2_sensitivity_robustness.csv. Аналітичний розрахунок, не емпірична перевірка.")


def e3_db() -> None:
    db = E3 / "database_benchmark"
    s = pd.read_csv(db / "processed" / "benchmark_summary.csv")
    for src in s["source"].unique():
        d = s[s.source == src]
        tag = "original" if src.startswith("original") else ("reproduced_matched_settings" if "matched" in src else "reproduced_autotuned_settings")
        queries = list(dict.fromkeys(d["query"]))
        fig, axes = plt.subplots(1, len(queries), figsize=(10, 3.9))
        for ax, q in zip(axes, queries):
            for impl, c in (("TimescaleDB hypertable", S1), ("PostgreSQL plain table", S2)):
                x = d[(d["query"] == q) & (d.implementation == impl)].sort_values("dataset_rows")
                ax.errorbar(x["dataset_rows"], x["mean_ms"], yerr=x["std_ms"], color=c, lw=2, marker="o", ms=4, capsize=2,
                            label={"TimescaleDB hypertable": "гіпертаблиця TimescaleDB", "PostgreSQL plain table": "звичайна таблиця PostgreSQL"}[impl])
            ax.set_xscale("log")
            ax.set_ylim(bottom=0)
            ax.set_title(q, fontsize=8)
            ax.set_xlabel("рядків у таблиці")
        axes[0].set_ylabel("мс (середнє ± std, 20 вимірів)")
        axes[0].legend(fontsize=7, loc="upper left")
        fig.suptitle(f"E3: затримка запиту на клієнті залежно від розміру таблиці\n{TAGS.get(tag, tag)}; 1000 SKU, 37 чанків по 30 днів",
                     fontsize=10, color=INK)
        save(fig, db / "figures" / f"db_scaling_{tag}.png", f"Джерело: benchmark_summary.csv ({src}). Теплий кеш, без стиснення, "
             "без неперервних агрегатів.")

    r = pd.read_csv(db / "processed" / "benchmark_ratio_timescale_vs_postgres.csv")
    for src in r["source"].unique():
        d = r[r.source == src]
        tag = "original" if src.startswith("original") else ("reproduced_matched_settings" if "matched" in src else "reproduced_autotuned_settings")
        queries = list(dict.fromkeys(d["query"]))
        sizes = sorted(d["dataset_rows"].unique())
        fig, ax = plt.subplots(figsize=(7.2, 3.4))
        w = 0.8 / len(sizes)
        for j, (n, c) in enumerate(zip(sizes, (S1, S2, S3))):
            vals = [float(d[(d["query"] == q) & (d.dataset_rows == n)]["ratio_mean_timescale_over_postgres"].iloc[0]) for q in queries]
            ax.bar(np.arange(len(queries)) + (j - 1) * w, vals, width=w * 0.92, color=c, label=f"{n:,} рядків".replace(",", " "))
            for xi, v in zip(np.arange(len(queries)) + (j - 1) * w, vals):
                ax.text(xi, v + 0.04, f"{v:.2f}", ha="center", fontsize=6.5)
        ax.axhline(1, color=INK2, lw=1, ls="--")
        ax.text(len(queries) - 0.5, 1.03, "паритет", fontsize=7, color=INK2, ha="right")
        ax.set_xticks(range(len(queries)), queries, fontsize=7)
        ax.set_ylabel("TimescaleDB / PostgreSQL (середні)")
        ax.legend(fontsize=7)
        ax.set_title(f"E3: відношення затримок, > 1 — звичайний PostgreSQL швидший ({TAGS.get(tag, tag)})")
        save(fig, db / "figures" / f"db_ratio_{tag}.png", f"Джерело: benchmark_ratio_timescale_vs_postgres.csv ({src}).")


def e3_onnx() -> None:
    ox = E3 / "onnx_inference"
    b = pd.read_csv(ox / "processed" / "batch_recalculation_summary.csv")
    for src in b["source"].unique():
        d = b[b.source == src]
        tag = "original" if src.startswith("original") else src.replace("reproduced_2026-11-30_", "reproduced_")
        fig, ax = plt.subplots(figsize=(7.2, 3.4))
        groups = [(1916, "production"), (1916, "grid"), (10000, "production"), (10000, "grid")]
        x = np.arange(len(groups))
        for j, (th, c, lab) in enumerate(((1, S1, "1 потік"), (8, S2, "8 потоків"))):
            vals = [float(d[(d.skus == n) & (d.algorithm == m) & (d.threads == th)]["mean"].iloc[0]) for n, m in groups]
            errs = [float(d[(d.skus == n) & (d.algorithm == m) & (d.threads == th)]["std"].iloc[0]) for n, m in groups]
            ax.bar(x + (j - 0.5) * 0.36, vals, yerr=errs, width=0.34, color=c, ecolor=INK2, capsize=2, label=lab)
            for xi, v in zip(x + (j - 0.5) * 0.36, vals):
                ax.text(xi, v * 1.15, f"{v:.3f}", ha="center", fontsize=6.5)
        ax.set_yscale("log")
        ax.set_xticks(x, [f"{n} SKU\n{'гібридний (виробничий)' if m == 'production' else 'повна сітка (спец. §6)'}" for n, m in groups], fontsize=7)
        ax.set_ylabel("час повного перерахунку, с (лог. шкала)")
        ax.legend(fontsize=7)
        ax.set_title(f"E3: перерахунок каталогу, інференс + оптимізація, без БД ({TAGS.get(tag, tag)})")
        save(fig, ox / "figures" / f"onnx_batch_recalculation_{tag}.png", f"Середнє ± std 5 повторів. Джерело: batch_recalculation_summary.csv ({src}).")

    t = pd.read_csv(ox / "raw" / "onnx_throughput_raw.csv")
    l = pd.read_csv(ox / "processed" / "onnx_latency_summary.csv")
    fig, axes = plt.subplots(1, 2, figsize=(9, 3.2))
    srcs = list(l["source"].unique())
    for j, (src, c) in enumerate(zip(srcs, (S1, S2, S3))):
        lab = "оригінал 2026-11-17" if src.startswith("original") else ("відтворення, прогін 1 (Docker працює)" if "run1" in src else "відтворення, прогін 2 (Docker зупинено)")
        sess = ["default_session", "intra_op_1"]
        single = [float(l[(l.source == src) & (l.session == s_)]["calls_per_second"].iloc[0]) for s_ in sess]
        par = [float(t[(t.source == src) & (t.session == s_)]["summary_calls_per_second"].iloc[0]) for s_ in sess]
        for ax, vals in ((axes[0], single), (axes[1], par)):
            w = 0.8 / len(srcs)
            xs = np.arange(2) + (j - (len(srcs) - 1) / 2) * w
            ax.bar(xs, vals, width=w * 0.92, color=c, label=lab)
            for xi, v in zip(xs, vals):
                ax.text(xi, v * 1.01, f"{v:,.0f}", ha="center", fontsize=6.5)
    for ax, title in ((axes[0], "послідовно, 1 потік"), (axes[1], "паралельно, Parallel.For, 8 потоків")):
        ax.set_xticks([0, 1], ["сесія за замовчуванням\n(виробнича)", "IntraOpNumThreads = 1"], fontsize=7)
        ax.set_title(title, fontsize=9)
        ax.set_ylabel("викликів PredictDemand за секунду")
    for ax in axes:
        ax.set_ylim(0, ax.get_ylim()[1] * 1.45)
    axes[0].legend(fontsize=7, loc="upper right")
    fig.suptitle("E3: ONNX Runtime 1.30.0 у .NET 8 — 1 потік і паралельна пропускна здатність (виміряно окремо)",
                 fontsize=10, color=INK)
    save(fig, ox / "figures" / "onnx_throughput_comparison.png", "Джерело: onnx_latency_summary.csv, onnx_throughput_raw.csv.")

    raw = ox / "raw" / "onnx_latency_raw.csv.gz"
    if raw.exists():
        r = pd.read_csv(raw)
        run = "run2_docker_stopped" if (r["run"] == "run2_docker_stopped").any() else "run1_docker_running"
        r = r[r["run"] == run]
        fig, ax = plt.subplots(figsize=(6.4, 3.2))
        bins = np.linspace(0, 200, 201)
        for s_, c, lab in (("default_session", S1, "сесія за замовчуванням (виробнича)"), ("intra_op_1", S2, "IntraOpNumThreads = 1")):
            v = r[r.session == s_]["latency_us"]
            ax.hist(v.clip(upper=200), bins=bins, color=c, alpha=0.75, label=f"{lab}: медіана {v.median():.1f} мкс, p99 {v.quantile(.99):.1f} мкс")
        ax.set_xlabel("затримка одного PredictDemand(float[14]), мкс (значення > 200 показано як 200)")
        ax.set_ylabel("викликів")
        ax.legend(fontsize=7)
        ax.set_title(f"E3: затримка одного виклику, 100 000 послідовних викликів (відтворення, {TAGS.get(run, run)})")
        save(fig, ox / "figures" / "onnx_latency_distribution_reproduced.png", "Джерело: onnx_latency_raw.csv.gz (відтворення 2026-11-30; "
             "оригінальний прогін зберіг лише зведену статистику).")


def main() -> None:
    for fn in (e1, e2, e3_db, e3_onnx):
        fn()
        print(f"{fn.__name__}: ok")
    for p in made:
        print(" ", p.relative_to(REPO))


if __name__ == "__main__":
    main()
