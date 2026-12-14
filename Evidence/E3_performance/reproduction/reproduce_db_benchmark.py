"""
NEW REPRODUCTION (2026-11-30) of the TimescaleDB vs plain PostgreSQL benchmark (benchmarks/timescale_vs_postgres.py).

Imports the ORIGINAL module unchanged and only redirects its output directory (module constant OUT) away from
benchmarks/results/ (the original results must not be overwritten). Queries, sizes, warm-ups, interleaving, data generator
and timing are the original ones. BENCH_DSN must point to an ISOLATED, throwaway database: the original procedure TRUNCATEs
"SalesRecords", DELETEs "Products" and re-creates "SalesRecords_plain" in that database.

Run through run_db_benchmark_isolated.sh (creates and removes its own container), not directly against any real database.
"""
from __future__ import annotations

import importlib.util
import sys as _sys
_sys.dont_write_bytecode = True   # importing the original modules must not leave __pycache__ next to them
import os
import sys
from datetime import datetime, timezone
from pathlib import Path

REPO = Path(__file__).resolve().parents[3]
OUT = REPO / "Evidence" / "E3_performance" / "database_benchmark" / "raw" / os.environ.get("EVIDENCE_DB_OUT", "reproduced")

if "BENCH_DSN" not in os.environ or "55433" not in os.environ["BENCH_DSN"]:
    raise SystemExit("refusing to run: BENCH_DSN must point to the throwaway container on port 55433 (see run_db_benchmark_isolated.sh)")

spec = importlib.util.spec_from_file_location("timescale_vs_postgres", REPO / "benchmarks" / "timescale_vs_postgres.py")
bench = importlib.util.module_from_spec(spec)
spec.loader.exec_module(bench)
bench.OUT = OUT   # the ONLY change: where results are written
OUT.mkdir(parents=True, exist_ok=True)

runs = sys.argv[1] if len(sys.argv) > 1 else "20"
sys.argv = [sys.argv[0], runs]
print(f"started_at_utc {datetime.now(timezone.utc).isoformat(timespec='seconds')}", flush=True)
bench.main()
print(f"finished_at_utc {datetime.now(timezone.utc).isoformat(timespec='seconds')}", flush=True)
