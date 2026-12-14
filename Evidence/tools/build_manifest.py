"""
Writes Evidence/evidence_manifest.csv and Evidence/checksums.sha256.

  * every file under Evidence/ (except checksums.sha256 itself and build output bin/obj),
  * plus ORIGINAL artifacts referenced in place (not copied, to avoid duplicating data/binaries): experiments/, benchmarks/results/,
    ml/models/, data/olist_*.csv, ml/data/processed/.
created_at = the file's last-modification time on disk (UTC), i.e. when it was actually written.

    ml/.venv/Scripts/python Evidence/tools/build_manifest.py
"""
from __future__ import annotations

import csv
import fnmatch
import hashlib
import subprocess
from datetime import datetime, timezone
from pathlib import Path

REPO = Path(__file__).resolve().parents[2]
EV = REPO / "Evidence"
HEAD = subprocess.run(["git", "rev-parse", "HEAD"], cwd=REPO, capture_output=True, text=True).stdout.strip()

C_E1E2 = "ml/.venv/Scripts/python -u Evidence/E1_model_accuracy/reproduction/reproduce_e1_e2.py"
C_TAB = "ml/.venv/Scripts/python Evidence/tools/build_evidence_tables.py"
C_FIG = "ml/.venv-tabpfn/Scripts/python Evidence/tools/make_figures.py"
C_DB = "bash Evidence/E3_performance/reproduction/run_db_benchmark_isolated.sh 20"
C_ONNX = ("dotnet build Evidence/E3_performance/reproduction/onnx_benchmark_rawdump/OnnxBenchmark.csproj -c Release && dotnet "
          "Evidence/E3_performance/reproduction/onnx_benchmark_rawdump/bin/Release/net8.0/OnnxBenchmark.dll "
          "experiments/onnx_benchmark/input/catalog_1916.json <out.json> <raw-dir>")
C_DOTNET = "dotnet test PricePred.sln -c Release --logger trx --results-directory Evidence/verification/dotnet_tests/TestResults"
C_COV = 'dotnet test PricePred.sln -c Release --collect:"XPlat Code Coverage" ...; ml/.venv/Scripts/python Evidence/tools/summarize_coverage.py'
C_PY = "cd ml/training && ../.venv/Scripts/python -m pytest tests -v --junitxml=..."
C_ABL = "ml/.venv/Scripts/python -u Evidence/E1_model_accuracy/reproduction/ablation_features.py"
C_SHAP = "ml/.venv/Scripts/python -u Evidence/E1_model_accuracy/reproduction/shap_staleness.py"
C_STAB = ("ml/.venv/Scripts/python -u Evidence/E2_pricing_simulation/reproduction/elasticity_stability.py; "
          "ml/.venv-tabpfn/Scripts/python Evidence/E2_pricing_simulation/reproduction/elasticity_stability.py --figure-only")
C_SCV = "ml/.venv/Scripts/python -u Evidence/E2_pricing_simulation/reproduction/sensitivity_cost_volume.py"
C_PYCOV = ("cd ml/training && ../.venv/Scripts/python -m pytest tests -q -p no:cacheprovider --cov=pricepred_ml --cov-branch "
           "--cov-report=term-missing --cov-report=xml:../../Evidence/verification/code_coverage/python/coverage.xml")
C_ORIG_S4 = "ml/.venv/Scripts/python -u experiments/run_section4_v4_benchmarks.py (overwrites its outputs; use the wrapper)"
C_ORIG_DB = "python benchmarks/timescale_vs_postgres.py 20 (overwrites benchmarks/results; use the isolated wrapper)"

# (glob on the repo-relative path, experiment, source, status, command, notes) - first match wins
RULES = [
    ("Evidence/README.md", "All", "documentation", "VERIFIED", "", "overview"),
    ("Evidence/00_project_audit.md", "All", "documentation", "VERIFIED", "", "repository audit"),
    ("Evidence/evidence_manifest.csv", "All", "generated", "VERIFIED", "ml/.venv/Scripts/python Evidence/tools/build_manifest.py", ""),
    ("Evidence/01_environment/*", "All", "captured 2026-11-30", "VERIFIED", "", "environment of the 2026-11-30 runs"),
    ("Evidence/tools/*", "All", "script", "VERIFIED", "", "processing scripts written 2026-11-30"),
    ("Evidence/reviewer_gaps/GAP-01/*", "Reviewer", "NEW reproduction", "REPRODUCED", "inline check in session; data from e2_per_sku_results.csv",
     "closed-form price rule vs optimizer"),
    ("Evidence/reviewer_gaps/experiments_plan_results.md", "Reviewer", "documentation", "VERIFIED", "",
     "results of the 2026-11-30 experiment plan (items 1-6)"),
    ("Evidence/reviewer_gaps/*", "Reviewer", "documentation", "PARTIAL", "", "outstanding / not performed"),
    ("Evidence/E1_model_accuracy/ablation/*", "E1", "NEW experiment (no original)", "REPRODUCED", C_ABL,
     "feature ablation + stock_level skew; first performed 2026-11-30"),
    ("Evidence/E1_model_accuracy/shap_staleness/*", "E1", "NEW experiment (no original)", "REPRODUCED", C_SHAP,
     "staleness of pre-computed SHAP; first performed 2026-11-30"),
    ("Evidence/E1_model_accuracy/reproduction/ablation_features.py", "E1", "script", "VERIFIED", C_ABL, "NEW 2026-11-30"),
    ("Evidence/E1_model_accuracy/reproduction/shap_staleness.py", "E1", "script", "VERIFIED", C_SHAP, "NEW 2026-11-30"),
    ("Evidence/E1_model_accuracy/reproduction/*", "E1", "script", "VERIFIED", C_E1E2, "wrapper over the original module"),
    ("Evidence/E1_model_accuracy/raw/*", "E1", "reproduction", "REPRODUCED", C_E1E2, "derived from Olist (CC BY-NC-SA)"),
    ("Evidence/E1_model_accuracy/logs/*", "E1", "reproduction", "REPRODUCED", C_E1E2, ""),
    ("Evidence/E1_model_accuracy/metrics/*", "E1", "original + reproduction (column source)", "VERIFIED", C_TAB, ""),
    ("Evidence/E1_model_accuracy/processed/*", "E1", "reproduction", "REPRODUCED", f"{C_E1E2}; {C_TAB}", ""),
    ("Evidence/E1_model_accuracy/figures/*", "E1", "derived figure", "VERIFIED", C_FIG, ""),
    ("Evidence/E1_model_accuracy/README.md", "E1", "documentation", "VERIFIED", "", ""),
    ("Evidence/E2_pricing_simulation/elasticity_stability/*", "E2", "NEW experiment (no original)", "REPRODUCED", C_STAB,
     "elasticity over time windows / specifications; first performed 2026-11-30"),
    ("Evidence/E2_pricing_simulation/reproduction/elasticity_stability.py", "E2", "script", "VERIFIED", C_STAB, "NEW 2026-11-30"),
    ("Evidence/E2_pricing_simulation/reproduction/sensitivity_cost_volume.py", "E2", "script", "VERIFIED", C_SCV, "NEW 2026-11-30"),
    ("Evidence/E2_pricing_simulation/sensitivity_analysis/e2_sensitivity_cost_volume.csv", "E2", "NEW reproduction (no original)",
     "REPRODUCED", C_SCV, "analytical; cost ratio and volume-cap axes; first performed 2026-11-30"),
    ("Evidence/E2_pricing_simulation/sensitivity_analysis/*", "E2", "NEW reproduction (no original)", "REPRODUCED", C_E1E2,
     "analytical sensitivity; first performed 2026-11-30"),
    ("Evidence/E2_pricing_simulation/figures/e2_sensitivity*", "E2", "NEW reproduction (no original)", "REPRODUCED", C_FIG, "analytical"),
    ("Evidence/E2_pricing_simulation/metrics/e2_portfolio_summary.csv", "E2", "original + reproduction (column source)", "VERIFIED", C_TAB,
     "analytical simulation, not empirical"),
    ("Evidence/E2_pricing_simulation/metrics/e2_thesis_consistency_check.csv", "E2", "check", "VERIFIED", C_TAB, ""),
    ("Evidence/E2_pricing_simulation/figures/*", "E2", "derived figure", "VERIFIED", C_FIG, "analytical simulation, not empirical"),
    ("Evidence/E2_pricing_simulation/README.md", "E2", "documentation", "VERIFIED", "", ""),
    ("Evidence/E2_pricing_simulation/*", "E2", "reproduction", "REPRODUCED", C_E1E2, "analytical simulation, not empirical"),
    ("Evidence/E3_performance/reproduction/large_scale/*", "E3", "script", "VERIFIED",
     "bash Evidence/E3_performance/reproduction/large_scale/run_large_scale.sh", "NEW 2026-11-30"),
    ("Evidence/E3_performance/database_benchmark/logs/large_scale_*", "E3", "NEW experiment (no original)", "REPRODUCED",
     "bash Evidence/E3_performance/reproduction/large_scale/run_large_scale.sh", "GAP-09 logs"),
    ("Evidence/E3_performance/database_benchmark/raw/large_scale/*", "E3", "NEW experiment (no original)", "REPRODUCED",
     "bash Evidence/E3_performance/reproduction/large_scale/run_large_scale.sh", "GAP-09; 10M/15M rows; first performed 2026-11-30"),
    ("Evidence/E3_performance/reproduction/large_scale_NOT_PERFORMED/*", "E3", "prepared, not executed", "MISSING", "", "GAP-09 NOT_PERFORMED"),
    ("Evidence/E3_performance/reproduction/*", "E3", "script", "VERIFIED", "", "reproduction scripts / evidence copy of the ONNX benchmark"),
    ("Evidence/E3_performance/database_benchmark/raw/reproduced/*", "E3", "reproduction", "REPRODUCED", C_DB, "isolated throwaway container"),
    ("Evidence/E3_performance/database_benchmark/explain_plans/original*", "E3", "original (extracted)", "VERIFIED", C_TAB, ""),
    ("Evidence/E3_performance/database_benchmark/explain_plans/reproduced*", "E3", "reproduction (extracted)", "REPRODUCED", C_TAB, ""),
    ("Evidence/E3_performance/database_benchmark/logs/*", "E3", "reproduction", "REPRODUCED", C_DB, ""),
    ("Evidence/E3_performance/database_benchmark/sql/database_schema.sql", "E3", "reproduction (pg_dump)", "REPRODUCED", C_DB,
     "schema of the throwaway benchmark DB at HEAD"),
    ("Evidence/E3_performance/database_benchmark/*", "E3", "original + reproduction (column source)", "VERIFIED", C_TAB, ""),
    ("Evidence/E3_performance/onnx_inference/raw/reproduced*", "E3", "reproduction", "REPRODUCED", C_ONNX, ""),
    ("Evidence/E3_performance/onnx_inference/logs/*", "E3", "reproduction", "REPRODUCED", C_ONNX, ""),
    ("Evidence/E3_performance/onnx_inference/raw/onnx_latency_raw.csv.gz", "E3", "reproduction", "REPRODUCED", f"{C_ONNX}; {C_TAB}",
     "original run stored no raw latencies"),
    ("Evidence/E3_performance/onnx_inference/*", "E3", "original + reproduction (column source)", "VERIFIED", C_TAB, ""),
    ("Evidence/E3_performance/*", "E3", "documentation", "VERIFIED", "", ""),
    ("Evidence/verification/api_performance/*", "Verification", "measured 2026-11-30", "REPRODUCED",
     "ml/.venv/Scripts/python -u Evidence/verification/api_performance/api_latency_benchmark.py --base-url http://127.0.0.1:8080 "
     "--warmup 20 --runs 200 --concurrency {1,10} --label {catalog1916,catalog10000} --out Evidence/verification/api_performance/raw",
     "GAP-08; throwaway compose project, see README"),
    ("Evidence/verification/code_coverage/python/*", "Verification", "measured 2026-11-30", "REPRODUCED", C_PYCOV,
     "Python pipeline coverage (pytest-cov 7.1.0 / coverage 7.18.0)"),
    ("Evidence/verification/code_coverage/*", "Verification", "measured 2026-11-30", "REPRODUCED", C_COV, ""),
    ("Evidence/verification/dotnet_tests/*", "Verification", "measured 2026-11-30", "REPRODUCED", C_DOTNET, "851 tests (thesis: 836)"),
    ("Evidence/verification/python_tests/*", "Verification", "measured 2026-11-30", "REPRODUCED", C_PY, "51 tests"),
    ("Evidence/verification/README.md", "Verification", "documentation", "VERIFIED", "", ""),
    # originals referenced in place
    ("experiments/section4_v4_results.*", "E1/E2/E3", "ORIGINAL 2026-11-17 (uncommitted)", "VERIFIED", C_ORIG_S4,
     "reproduced identically for E1/E2"),
    ("experiments/run_section4_v4_benchmarks.py", "E1/E2/E3", "ORIGINAL script (uncommitted)", "VERIFIED", C_ORIG_S4, ""),
    ("experiments/onnx_benchmark/output/*", "E3", "ORIGINAL 2026-11-17 (uncommitted)", "VERIFIED", C_ORIG_S4, "summary statistics only"),
    ("experiments/onnx_benchmark/*", "E3", "ORIGINAL (uncommitted)", "VERIFIED", C_ORIG_S4, "derived from Olist"),
    ("experiments/.gitignore", "E3", "ORIGINAL (uncommitted)", "VERIFIED", "", ""),
    ("benchmarks/*", "E3", "ORIGINAL (commit e640925)", "VERIFIED", C_ORIG_DB, "no timestamps per measurement"),
    ("ml/models/*", "E1", "ORIGINAL model artifacts (rf-v4-8c67e80e)", "VERIFIED", "cd ml/training && ../.venv/Scripts/python -m pricepred_ml.train",
     "pkl is git-ignored"),
    ("ml/data/processed/*", "E1/E2", "ORIGINAL derived data (seed 42)", "VERIFIED", "cd ml/training && ../.venv/Scripts/python -m pricepred_ml.train",
     "git-ignored, derived from Olist"),
    ("data/*", "E1", "ORIGINAL external dataset (Olist, Kaggle)", "VERIFIED", "download from Kaggle", "git-ignored, CC BY-NC-SA"),
]
ORIGINAL_GLOBS = ["experiments/*.py", "experiments/*.json", "experiments/*.md", "experiments/.gitignore",
                  "experiments/onnx_benchmark/Program.cs", "experiments/onnx_benchmark/OnnxBenchmark.csproj",
                  "experiments/onnx_benchmark/input/*", "experiments/onnx_benchmark/output/*", "benchmarks/*.py",
                  "benchmarks/results/*", "ml/models/*", "ml/data/processed/*", "data/olist_*.csv", "data/product_category_name_translation.csv"]
TYPES = {".csv": "CSV", ".gz": "CSV.GZ", ".json": "JSON", ".png": "PNG", ".txt": "TXT", ".sql": "SQL", ".log": "LOG", ".md": "MD",
         ".py": "PY", ".cs": "CS", ".csproj": "CSPROJ", ".sh": "SH", ".xml": "XML", ".trx": "TRX", ".html": "HTML", ".onnx": "ONNX",
         ".pkl": "PKL", ".sha256": "SHA256"}


def sha(p: Path) -> str:
    h = hashlib.sha256()
    with p.open("rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def main() -> None:
    files = [p for p in EV.rglob("*") if p.is_file() and p.name != "checksums.sha256"
             and not ({"bin", "obj"} & set(p.relative_to(EV).parts)) and "__pycache__" not in p.parts]
    for g in ORIGINAL_GLOBS:
        files += [p for p in REPO.glob(g) if p.is_file()]
    rows = []
    manifest = EV / "evidence_manifest.csv"
    for p in sorted(set(files)):
        rel = p.relative_to(REPO).as_posix()
        rule = next((r for r in RULES if fnmatch.fnmatch(rel, r[0])), ("", "?", "?", "PARTIAL", "", "unclassified"))
        rows.append({"evidence_id": "", "experiment": rule[1], "artifact_path": rel,
                     "artifact_type": TYPES.get("".join(p.suffixes[-1:]) or p.suffix, p.suffix.lstrip(".").upper() or "FILE"),
                     "source": rule[2], "source_commit": "e640925" if rel.startswith("benchmarks/") else HEAD,
                     "created_at": datetime.fromtimestamp(p.stat().st_mtime, timezone.utc).isoformat(timespec="seconds"),
                     "command": rule[4], "sha256": "(self)" if p == manifest else sha(p), "status": rule[3], "notes": rule[5]})
    rows.sort(key=lambda r: (r["experiment"], r["artifact_path"]))
    for i, r in enumerate(rows, 1):
        r["evidence_id"] = f"EV-{i:04d}"
    with manifest.open("w", newline="", encoding="utf-8") as f:
        w = csv.DictWriter(f, fieldnames=list(rows[0]))
        w.writeheader()
        w.writerows(rows)
    ev_files = sorted(p for p in set(files) if EV in p.parents)
    with (EV / "checksums.sha256").open("w", encoding="utf-8", newline="\n") as f:
        for p in ev_files:
            f.write(f"{sha(p)}  {p.relative_to(EV).as_posix()}\n")
    unclassified = [r["artifact_path"] for r in rows if r["notes"] == "unclassified"]
    print(f"manifest rows: {len(rows)}; checksummed Evidence files: {len(ev_files)}; unclassified: {unclassified}")


if __name__ == "__main__":
    main()
