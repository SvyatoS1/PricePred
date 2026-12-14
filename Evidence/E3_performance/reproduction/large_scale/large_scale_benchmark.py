"""
NEW (2026-11-30): TimescaleDB vs plain PostgreSQL at 10 and 15 million rows (reviewer GAP-09 / RT-007 / RT-023, plan item 8).

Imports the ORIGINAL benchmark module (benchmarks/timescale_vs_postgres.py) unchanged and reuses its data generator (load(),
setseed(0.42), 1 000 products, 2023-10-01..2026-10-01), plain-table setup, queries Q1/Q1b/Q2/Q3, parameters, EXPLAIN helper,
3 warm-ups and interleaved timed runs. Adds:

  A  uncompressed hypertable (30-day chunks, as the application migration) vs plain table, warm cache
  B  native compression (segmentby ProductId, orderby SaleDate DESC, chunks older than 2026-07-03, i.e. all but the last
     ~90 days) vs plain table; sizes before/after
  C  continuous aggregate (time_bucket 1 month, materialized only) vs plain materialized view (date_trunc month + index):
     Q2c / Q3c; initial build time; incremental refresh after inserting one new day of sales (3 repetitions) vs
     REFRESH MATERIALIZED VIEW of the plain view
  D  (largest size only) chunk_time_interval 90 and 180 days, uncompressed, queries of A
  E  (largest size only) "cold" data: the container memory is limited (docker update --memory), shared_buffers lowered,
     and before EVERY measured run the container is restarted and the WSL VM page cache dropped; 3 cold runs per query and
     table, plus one cold EXPLAIN (ANALYZE, BUFFERS); once uncompressed (after A) and once compressed (after B)

Only for the throwaway container created by run_large_scale.sh (port 55433, guarded). Output:
Evidence/E3_performance/database_benchmark/raw/large_scale/.
"""
from __future__ import annotations

import sys as _sys
_sys.dont_write_bytecode = True
import csv
import importlib.util
import json
import os
import subprocess
import sys
import time
from datetime import datetime, timezone
from pathlib import Path

import psycopg

REPO = Path(__file__).resolve().parents[4]
OUT = REPO / "Evidence" / "E3_performance" / "database_benchmark" / "raw" / os.environ.get("OUT_TAG", "large_scale")
DSN = os.environ.get("BENCH_DSN", "")
CONTAINER = os.environ.get("BENCH_CONTAINER", "")
IMAGE = "timescale/timescaledb:2.30.2-pg16"
if "55433" not in DSN or not CONTAINER.startswith("evidence-bench"):
    raise SystemExit("refusing to run: use run_large_scale.sh (throwaway container on port 55433)")

spec = importlib.util.spec_from_file_location("timescale_vs_postgres", REPO / "benchmarks" / "timescale_vs_postgres.py")
bench = importlib.util.module_from_spec(spec)
spec.loader.exec_module(bench)

SIZES = [int(x) for x in os.environ.get("LARGE_SIZES", "10000000,15000000").split(",")]
RUNS = int(os.environ.get("LARGE_RUNS", "20"))
COLD_RUNS = int(os.environ.get("COLD_RUNS", "3"))
COLD_MEMORY = os.environ.get("COLD_MEMORY", "1g")
COLD_SHARED_BUFFERS = "256MB"
COMPRESS_OLDER_THAN = "2026-07-03"
VIEWS = {"hypertable": "sales_monthly_cagg", "plain": "sales_monthly_plain_mv"}
AGG_QUERIES = {
    "Q2c_window_all_products_from_aggregate": (
        'SELECT "ProductId", SUM(units), SUM(revenue) FROM {t} WHERE month >= %s AND month < %s GROUP BY 1',
        ("2026-07-01", "2026-10-01")),
    "Q3c_monthly_trend_from_aggregate": (
        'SELECT month, units, revenue / NULLIF(units, 0) FROM {t} WHERE "ProductId" = md5(\'bench-product-500\')::uuid ORDER BY month',
        ()),
}

raw_rows: list[dict] = []
cold_rows: list[dict] = []
meta: dict = {"started_at_utc": datetime.now(timezone.utc).isoformat(timespec="seconds"), "runs": RUNS, "warmups": bench.WARMUPS,
              "cold_runs": COLD_RUNS, "cold_memory_limit": COLD_MEMORY, "cold_shared_buffers": COLD_SHARED_BUFFERS,
              "sizes": {}, "image": IMAGE}


def log(msg: str) -> None:
    print(f"[{datetime.now(timezone.utc).strftime('%H:%M:%S')}] {msg}", flush=True)


def connect() -> psycopg.Connection:
    for _ in range(60):
        try:
            return psycopg.connect(DSN, autocommit=True, prepare_threshold=None)
        except psycopg.OperationalError:
            time.sleep(2)
    raise RuntimeError("database did not come back")


def sh(*cmd: str) -> str:
    return subprocess.run(cmd, check=True, capture_output=True, text=True).stdout.strip()


def restart_cold() -> None:
    """Stop the server (shared_buffers gone), drop the WSL VM page cache, start it again."""
    sh("docker", "stop", CONTAINER)
    sh("docker", "run", "--rm", "--privileged", "--entrypoint", "sh", IMAGE, "-c", "sync; echo 3 > /proc/sys/vm/drop_caches")
    sh("docker", "start", CONTAINER)
    until = time.time() + 120
    while time.time() < until:
        if subprocess.run(["docker", "exec", CONTAINER, "pg_isready", "-U", "postgres", "-d", "pricepred_bench"],
                          capture_output=True).returncode == 0:
            break
        time.sleep(1)
    time.sleep(2)


def sizes(conn) -> dict:
    q = lambda s: conn.execute(s).fetchone()[0]  # noqa: E731
    out = {"bytes_hypertable_total": q("SELECT hypertable_size('\"SalesRecords\"')"),
           "bytes_plain_total": q("SELECT pg_total_relation_size('\"SalesRecords_plain\"')"),
           "chunks": q("SELECT count(*) FROM timescaledb_information.chunks WHERE hypertable_name = 'SalesRecords'"),
           "compressed_chunks": q("SELECT count(*) FROM timescaledb_information.chunks WHERE hypertable_name = 'SalesRecords' "
                                  "AND is_compressed")}
    return out


def pair(conn, series: str, n_rows: int, qname: str, sql: dict, params: tuple, plans: dict) -> None:
    result_rows = {k: len(conn.execute(s, params).fetchall()) for k, s in sql.items()}
    assert len(set(result_rows.values())) == 1, f"{series}/{qname}: implementations disagree {result_rows}"
    plans[f"{series}/{qname}"] = {k: bench.explain(conn, s, params) for k, s in sql.items()}
    for k, s in sql.items():
        for _ in range(bench.WARMUPS):
            conn.execute(s, params).fetchall()
    kinds = list(sql)
    times = {k: [] for k in kinds}
    for i in range(RUNS):
        for k in (kinds if i % 2 == 0 else kinds[::-1]):
            t0 = time.perf_counter()
            rows = conn.execute(sql[k], params).fetchall()
            ms = (time.perf_counter() - t0) * 1000
            times[k].append(ms)
            raw_rows.append({"series": series, "rows_in_table": n_rows, "query": qname, "implementation": k, "run": i + 1,
                             "client_ms": round(ms, 3), "result_rows": len(rows)})
    med = {k: sorted(v)[len(v) // 2] for k, v in times.items()}
    log(f"  {series:14s} {qname:40s} rows {result_rows[kinds[0]]:>6d} | " +
        " | ".join(f"{k} median {med[k]:8.2f} ms" for k in kinds))


def run_base_queries(conn, series: str, n_rows: int, plans: dict) -> None:
    for qname, (template, spec_) in bench.QUERIES.items():
        params = bench.params_for(conn, spec_)
        pair(conn, series, n_rows, qname, {k: template.format(t=t) for k, t in bench.TABLES.items()}, params, plans)


def cold_series(series: str, n_rows: int, plans: dict) -> dict:
    """Memory-limited container; restart + VM page-cache drop before every measured run."""
    with connect() as conn:
        original_sb = conn.execute("SHOW shared_buffers").fetchone()[0]
        conn.execute(f"ALTER SYSTEM SET shared_buffers = '{COLD_SHARED_BUFFERS}'")
        ids = bench.params_for(conn, ("__ALL_PRODUCT_IDS__",))[0]
    sh("docker", "update", "--memory", COLD_MEMORY, "--memory-swap", COLD_MEMORY, CONTAINER)
    info = {"original_shared_buffers": original_sb}
    try:
        for qname, (template, spec_) in bench.QUERIES.items():
            params = tuple(ids if p == "__ALL_PRODUCT_IDS__" else p for p in spec_)
            for kind, table in bench.TABLES.items():
                sql = template.format(t=table)
                for rep in range(COLD_RUNS + 1):
                    restart_cold()
                    with connect() as conn:
                        if rep == COLD_RUNS:   # one extra cold run for the plan / buffer counts
                            plans[f"{series}/{qname}"] = {**plans.get(f"{series}/{qname}", {}), kind: bench.explain(conn, sql, params)}
                            continue
                        t0 = time.perf_counter()
                        rows = conn.execute(sql, params).fetchall()
                        ms = (time.perf_counter() - t0) * 1000
                        t1 = time.perf_counter()
                        conn.execute(sql, params).fetchall()
                        second = (time.perf_counter() - t1) * 1000
                    cold_rows.append({"series": series, "rows_in_table": n_rows, "query": qname, "implementation": kind,
                                      "cold_run": rep + 1, "cold_client_ms": round(ms, 3), "second_run_ms": round(second, 3),
                                      "result_rows": len(rows)})
                    log(f"  {series:14s} {qname:34s} {kind:10s} cold {ms:9.2f} ms, then {second:8.2f} ms")
    finally:
        with connect() as conn:
            conn.execute(f"ALTER SYSTEM SET shared_buffers = '{original_sb}'")
        sh("docker", "update", "--memory", "7g", "--memory-swap", "14g", CONTAINER)
        sh("docker", "restart", CONTAINER)
        time.sleep(3)
    with connect() as conn:
        info["restored_shared_buffers"] = conn.execute("SHOW shared_buffers").fetchone()[0]
    return info


def reset_hypertable(conn, days: int) -> None:
    """Empty the hypertable (TRUNCATE drops compressed chunks too), switch compression off, set the chunk interval."""
    conn.execute('TRUNCATE "SalesRecords"')
    if conn.execute("SELECT compression_enabled FROM timescaledb_information.hypertables WHERE hypertable_name = 'SalesRecords'").fetchone()[0]:
        conn.execute('ALTER TABLE "SalesRecords" SET (timescaledb.compress = false)')
    conn.execute(f"SELECT set_chunk_time_interval('\"SalesRecords\"', INTERVAL '{days} days')")


def compress(conn) -> dict:
    before = sizes(conn)
    conn.execute('ALTER TABLE "SalesRecords" SET (timescaledb.compress, timescaledb.compress_segmentby = \'"ProductId"\', '
                 'timescaledb.compress_orderby = \'"SaleDate" DESC\')')
    t0 = time.perf_counter()
    n = conn.execute(f"SELECT count(compress_chunk(c, if_not_compressed => true)) FROM show_chunks('\"SalesRecords\"', "
                     f"older_than => timestamptz '{COMPRESS_OLDER_THAN}') c").fetchone()[0]
    secs = time.perf_counter() - t0
    conn.execute('VACUUM ANALYZE "SalesRecords"')
    stats = conn.execute("SELECT before_compression_total_bytes, after_compression_total_bytes, total_chunks, "
                         "number_compressed_chunks FROM hypertable_compression_stats('\"SalesRecords\"')").fetchone()
    return {"before": before, "after": sizes(conn), "chunks_compressed_now": n, "compress_seconds": round(secs, 2),
            "compression_stats": {"before_compression_total_bytes": stats[0], "after_compression_total_bytes": stats[1],
                                  "total_chunks": stats[2], "number_compressed_chunks": stats[3],
                                  "ratio": (stats[0] / stats[1]) if stats[1] else None}}


def aggregates(conn, n_rows: int, plans: dict) -> dict:
    out: dict = {}
    conn.execute("DROP MATERIALIZED VIEW IF EXISTS sales_monthly_cagg CASCADE")
    conn.execute("DROP MATERIALIZED VIEW IF EXISTS sales_monthly_plain_mv")
    conn.execute('CREATE MATERIALIZED VIEW sales_monthly_cagg WITH (timescaledb.continuous, timescaledb.materialized_only = true) AS '
                 'SELECT "ProductId", time_bucket(INTERVAL \'1 month\', "SaleDate") AS month, SUM("Quantity") AS units, '
                 'SUM("Quantity" * "Price") AS revenue, COUNT(*) AS n FROM "SalesRecords" '
                 'GROUP BY "ProductId", time_bucket(INTERVAL \'1 month\', "SaleDate") WITH NO DATA')
    t0 = time.perf_counter()
    conn.execute("CALL refresh_continuous_aggregate('sales_monthly_cagg', NULL, NULL)")
    out["initial_build_seconds_cagg"] = round(time.perf_counter() - t0, 3)
    t0 = time.perf_counter()
    conn.execute('CREATE MATERIALIZED VIEW sales_monthly_plain_mv AS SELECT "ProductId", date_trunc(\'month\', "SaleDate") AS month, '
                 'SUM("Quantity") AS units, SUM("Quantity" * "Price") AS revenue, COUNT(*) AS n FROM "SalesRecords_plain" GROUP BY 1, 2')
    conn.execute('CREATE INDEX ON sales_monthly_plain_mv ("ProductId", month)')
    out["initial_build_seconds_plain_mv"] = round(time.perf_counter() - t0, 3)
    conn.execute("ANALYZE sales_monthly_plain_mv")
    conn.execute("ANALYZE sales_monthly_cagg")
    out["rows_cagg"] = conn.execute("SELECT count(*) FROM sales_monthly_cagg").fetchone()[0]
    out["rows_plain_mv"] = conn.execute("SELECT count(*) FROM sales_monthly_plain_mv").fetchone()[0]
    for qname, (template, params) in AGG_QUERIES.items():
        pair(conn, "C_aggregate", n_rows, qname, {k: template.format(t=v) for k, v in VIEWS.items()}, params, plans)

    # incremental: one new day of sales per repetition, identical rows in both tables
    per_day = max(1, round(n_rows / 1096))
    refresh = []
    for rep in range(3):
        day = f"2026-10-{rep + 1:02d}"
        conn.execute(f"SELECT setseed(0.{43 + rep})")
        conn.execute('INSERT INTO "SalesRecords" ("ProductId","SaleDate","Quantity","Price") '
                     f"SELECT md5('bench-product-'||(1+floor(random()*{bench.PRODUCTS})::int))::uuid, "
                     f"timestamptz '{day}' + random() * interval '1 day', 1+floor(random()*20)::int, round((5+random()*495)::numeric, 2) "
                     f"FROM generate_series(1,{per_day})")
        conn.execute(f'INSERT INTO "SalesRecords_plain" SELECT * FROM "SalesRecords" WHERE "SaleDate" >= timestamptz \'{day}\' '
                     f"AND \"SaleDate\" < timestamptz '{day}' + interval '1 day'")
        t0 = time.perf_counter()
        conn.execute("CALL refresh_continuous_aggregate('sales_monthly_cagg', '2026-10-01', '2026-11-01')")
        t_cagg = time.perf_counter() - t0
        t0 = time.perf_counter()
        conn.execute("REFRESH MATERIALIZED VIEW sales_monthly_plain_mv")
        t_mv = time.perf_counter() - t0
        check = conn.execute("SELECT (SELECT sum(units) FROM sales_monthly_cagg), (SELECT sum(units) FROM sales_monthly_plain_mv)").fetchone()
        assert check[0] == check[1], f"aggregates disagree after refresh: {check}"
        refresh.append({"repetition": rep + 1, "new_rows": per_day, "refresh_seconds_cagg_incremental": round(t_cagg, 4),
                        "refresh_seconds_plain_mv_full": round(t_mv, 4)})
        log(f"  C_refresh      +{per_day} rows on {day}: cagg {t_cagg:.3f} s, plain MV {t_mv:.3f} s")
    out["incremental_refresh"] = refresh
    conn.execute("DROP MATERIALIZED VIEW sales_monthly_cagg CASCADE")
    conn.execute("DROP MATERIALIZED VIEW sales_monthly_plain_mv")
    return out


def settings(conn) -> dict:
    return dict(conn.execute("SELECT name, setting || coalesce(unit,'') FROM pg_settings WHERE name IN "
                             "('shared_buffers','effective_cache_size','work_mem','maintenance_work_mem','max_parallel_workers',"
                             "'max_parallel_workers_per_gather','max_worker_processes','random_page_cost','effective_io_concurrency',"
                             "'jit','synchronous_commit','fsync','autovacuum','default_statistics_target',"
                             "'timescaledb.max_background_workers')").fetchall())


def flush() -> None:
    OUT.mkdir(parents=True, exist_ok=True)
    for name, rows in (("raw_measurements_large.csv", raw_rows), ("cold_measurements_large.csv", cold_rows)):
        if rows:
            with (OUT / name).open("w", newline="", encoding="utf-8") as f:
                w = csv.DictWriter(f, fieldnames=list(rows[0]))
                w.writeheader()
                w.writerows(rows)
    (OUT / "environment_and_plans_large.json").write_text(json.dumps(meta, indent=2, default=str), encoding="utf-8")


def main() -> None:
    with connect() as conn:
        meta["environment"] = {"postgres": conn.execute("SELECT version()").fetchone()[0],
                               "timescaledb": conn.execute("SELECT extversion FROM pg_extension WHERE extname='timescaledb'").fetchone()[0],
                               "settings": settings(conn), "client": f"psycopg {psycopg.__version__}"}
        bench.setup_plain_table(conn)
    largest = max(SIZES)
    for n_rows in sorted(SIZES):
        m: dict = {"plans": {}}
        meta["sizes"][str(n_rows)] = m
        with connect() as conn:
            reset_hypertable(conn, 30)
            log(f"=== {n_rows:,} rows: loading ...")
            m["load"] = bench.load(conn, n_rows)
            m["chunk_time_interval"] = "30 days"
            log(f"    loaded: {m['load']}")
            run_base_queries(conn, "A_uncompressed", n_rows, m["plans"])
        flush()
        if n_rows == largest:
            log("  E cold (uncompressed) ...")
            m["E_cold_uncompressed"] = cold_series("E_cold_uncomp", n_rows, m["plans"])
            flush()
        with connect() as conn:
            log("  B compress ...")
            m["B_compression"] = compress(conn)
            log(f"    {m['B_compression']}")
            run_base_queries(conn, "B_compressed", n_rows, m["plans"])
        flush()
        if n_rows == largest:
            log("  E cold (compressed) ...")
            m["E_cold_compressed"] = cold_series("E_cold_comp", n_rows, m["plans"])
            flush()
        with connect() as conn:
            log("  C aggregates ...")
            m["C_aggregates"] = aggregates(conn, n_rows, m["plans"])
        flush()
    for days in (() if os.environ.get("SKIP_D") == "1" else (90, 180)):
        key = f"{largest}_chunk{days}d"
        m = {"plans": {}, "chunk_time_interval": f"{days} days"}
        meta["sizes"][key] = m
        with connect() as conn:
            reset_hypertable(conn, days)
            log(f"=== D {largest:,} rows, chunk interval {days} days: loading ...")
            m["load"] = bench.load(conn, largest)
            log(f"    loaded: {m['load']}")
            run_base_queries(conn, f"D_chunk{days}d", largest, m["plans"])
        flush()
    meta["finished_at_utc"] = datetime.now(timezone.utc).isoformat(timespec="seconds")
    flush()
    log("done")


if __name__ == "__main__":
    main()
