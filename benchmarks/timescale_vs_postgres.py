"""
TimescaleDB hypertable vs plain PostgreSQL benchmark (CLAUDE.md step 9) for the price-history query pattern.

Uses the REAL schema: the benchmark database is created by the application's own EF migrations, so the hypertable, its
chunk interval and its indexes are exactly production's. The plain table is created with CREATE TABLE ... (LIKE ... INCLUDING
ALL): same columns, constraints, identity and indexes; a foreign key to Products is added to match. Both tables are loaded
with identical rows. Nothing about the PostgreSQL/Timescale server configuration is tuned (see results/environment.json).

Setup (from repo root, database container running):
    docker exec pricepred-db-1 psql -U postgres -c "CREATE DATABASE pricepred_bench"
    PRICEPRED_MIGRATIONS_CONNECTION="Host=localhost;Port=5433;Database=pricepred_bench;Username=postgres;Password=postgres" \
        dotnet ef database update -p src/Infrastructure -s src/Infrastructure
    pip install "psycopg[binary]"
    python benchmarks/timescale_vs_postgres.py [runs=20]

Method: for each data size, both tables are reloaded and analysed; for each query, 3 untimed warm-up executions, then `runs`
timed executions. Hypertable and plain table runs are INTERLEAVED (order alternating) so drift affects both equally.
Timing is client wall-clock around execute()+fetchall() (what the application experiences), warm cache. Server-side prepared
statements are disabled so every run takes the same path. The same fixed parameters are used for every run and both tables.
"""
from __future__ import annotations

import csv
import json
import os
import platform
import re
import sys
import time
from pathlib import Path

import psycopg

DSN = os.environ.get("BENCH_DSN", "host=localhost port=5433 dbname=pricepred_bench user=postgres password=postgres")
SIZES = [10_000, 100_000, 1_000_000]
PRODUCTS = 1_000
SPAN_START, SPAN_END = "2023-10-01", "2026-10-01"          # 3 years of history
WARMUPS = 3
OUT = Path(__file__).parent / "results"
TABLES = {"hypertable": '"SalesRecords"', "plain": '"SalesRecords_plain"'}

# one fixed product (the 500th) and fixed windows, identical for every run and both tables
PRODUCT_500 = "(SELECT md5('bench-product-500')::uuid)"
QUERIES = {
    "Q1_history_90d": (
        'SELECT "SaleDate", "Quantity", "Price" FROM {t} '
        'WHERE "ProductId" = md5(\'bench-product-500\')::uuid AND "SaleDate" >= %s AND "SaleDate" < %s ORDER BY "SaleDate"',
        ("2026-07-03", "2026-10-01")),
    "Q1b_history_365d": (
        'SELECT "SaleDate", "Quantity", "Price" FROM {t} '
        'WHERE "ProductId" = md5(\'bench-product-500\')::uuid AND "SaleDate" >= %s AND "SaleDate" < %s ORDER BY "SaleDate"',
        ("2025-10-01", "2026-10-01")),
    "Q2_nightly_window_all_products": (
        'SELECT "ProductId", SUM("Quantity")::bigint, SUM("Quantity" * "Price"), MIN("SaleDate") FROM {t} '
        'WHERE "ProductId" = ANY(%s) AND "SaleDate" >= %s AND "SaleDate" < %s GROUP BY "ProductId"',
        ("__ALL_PRODUCT_IDS__", "2026-07-01", "2026-10-01")),
    "Q3_monthly_trend_full_history": (
        'SELECT date_trunc(\'month\', "SaleDate") AS m, SUM("Quantity"), AVG("Price") FROM {t} '
        'WHERE "ProductId" = md5(\'bench-product-500\')::uuid GROUP BY 1 ORDER BY 1',
        ()),
}


def log(msg: str) -> None:
    print(msg, flush=True)


def setup_plain_table(conn) -> None:
    conn.execute('DROP TABLE IF EXISTS "SalesRecords_plain"')
    conn.execute('CREATE TABLE "SalesRecords_plain" (LIKE "SalesRecords" INCLUDING DEFAULTS INCLUDING CONSTRAINTS '
                 'INCLUDING INDEXES INCLUDING IDENTITY)')
    conn.execute('ALTER TABLE "SalesRecords_plain" ADD CONSTRAINT "FK_plain_Products" FOREIGN KEY ("ProductId") '
                 'REFERENCES "Products" ("Id") ON DELETE CASCADE')


def load(conn, n_rows: int) -> dict:
    """Identical rows in both tables, deterministic (setseed)."""
    conn.execute('TRUNCATE "SalesRecords", "SalesRecords_plain" RESTART IDENTITY')
    conn.execute('DELETE FROM "Products"')
    conn.execute(
        'INSERT INTO "Products" ("Id","Name","Category","Cost","MinPrice","MaxPrice","CurrentPrice","MinMarginThreshold",'
        '"MaxPriceChangePercent","IsActive") SELECT md5(\'bench-product-\'||g)::uuid, \'bench \'||g, \'cat\'||(g % 20), 50, 60, 200, '
        f'100, 0.15, 0.10, true FROM generate_series(1,{PRODUCTS}) g')
    t0 = time.perf_counter()
    conn.execute("SELECT setseed(0.42)")
    conn.execute(
        'INSERT INTO "SalesRecords" ("ProductId","SaleDate","Quantity","Price") '
        f"SELECT md5('bench-product-'||(1+floor(random()*{PRODUCTS})::int))::uuid, "
        f"timestamptz '{SPAN_START}' + random() * (timestamptz '{SPAN_END}' - timestamptz '{SPAN_START}'), "
        f"1+floor(random()*20)::int, round((5+random()*495)::numeric, 2) FROM generate_series(1,{n_rows})")
    hyper_load_s = time.perf_counter() - t0
    t0 = time.perf_counter()
    conn.execute('INSERT INTO "SalesRecords_plain" SELECT * FROM "SalesRecords"')
    plain_load_s = time.perf_counter() - t0
    conn.execute('VACUUM ANALYZE "SalesRecords"')
    conn.execute('VACUUM ANALYZE "SalesRecords_plain"')
    conn.execute('VACUUM ANALYZE "Products"')
    info = {"rows_hypertable": conn.execute('SELECT count(*) FROM "SalesRecords"').fetchone()[0],
            "rows_plain": conn.execute('SELECT count(*) FROM "SalesRecords_plain"').fetchone()[0],
            "chunks": conn.execute("SELECT count(*) FROM timescaledb_information.chunks WHERE hypertable_name = 'SalesRecords'").fetchone()[0],
            "bytes_hypertable_total": conn.execute("SELECT hypertable_size('\"SalesRecords\"')").fetchone()[0],
            "bytes_plain_total": conn.execute("SELECT pg_total_relation_size('\"SalesRecords_plain\"')").fetchone()[0],
            "load_seconds_hypertable_insert": round(hyper_load_s, 2), "load_seconds_plain_copy": round(plain_load_s, 2)}
    return info


def params_for(conn, spec) -> tuple:
    out = []
    for p in spec:
        if p == "__ALL_PRODUCT_IDS__":
            out.append([r[0] for r in conn.execute('SELECT "Id" FROM "Products"').fetchall()])
        else:
            out.append(p)
    return tuple(out)


def explain(conn, sql: str, params: tuple) -> dict:
    plan = "\n".join(r[0] for r in conn.execute("EXPLAIN (ANALYZE, BUFFERS, TIMING OFF) " + sql, params).fetchall())
    exec_ms = next((float(line.split(":")[1].split("ms")[0]) for line in plan.splitlines() if line.startswith("Execution Time")), None)
    plan_ms = next((float(line.split(":")[1].split("ms")[0]) for line in plan.splitlines() if line.startswith("Planning Time")), None)
    return {"plan": plan, "server_execution_ms": exec_ms, "server_planning_ms": plan_ms, "chunks_in_plan": len(set(re.findall(r"_hyper_\d+_\d+_chunk", plan)))}


def main() -> None:
    runs = int(sys.argv[1]) if len(sys.argv) > 1 else 20
    OUT.mkdir(exist_ok=True)
    raw_rows, meta = [], {"runs_per_series": runs, "warmups": WARMUPS, "sizes": {}}

    with psycopg.connect(DSN, autocommit=True, prepare_threshold=None) as conn:   # prepare_threshold=None: never prepare
        meta["environment"] = {
            "postgres": conn.execute("SELECT version()").fetchone()[0],
            "timescaledb": conn.execute("SELECT extversion FROM pg_extension WHERE extname='timescaledb'").fetchone()[0],
            "chunk_time_interval": str(conn.execute("SELECT time_interval FROM timescaledb_information.dimensions WHERE hypertable_name='SalesRecords'").fetchone()[0]),
            "settings": dict(conn.execute("SELECT name, setting || coalesce(unit,'') FROM pg_settings WHERE name IN "
                                          "('shared_buffers','effective_cache_size','work_mem','maintenance_work_mem','max_parallel_workers',"
                                          "'max_parallel_workers_per_gather','max_worker_processes','random_page_cost','effective_io_concurrency',"
                                          "'jit','synchronous_commit','fsync','autovacuum','default_statistics_target','timescaledb.max_background_workers')").fetchall()),
            "indexes_hypertable": [r[0] for r in conn.execute("SELECT indexdef FROM pg_indexes WHERE tablename='SalesRecords' ORDER BY 1").fetchall()],
            "client": f"python {platform.python_version()}, psycopg {psycopg.__version__}",
        }
        setup_plain_table(conn)
        meta["environment"]["indexes_plain"] = [r[0] for r in conn.execute("SELECT indexdef FROM pg_indexes WHERE tablename='SalesRecords_plain' ORDER BY 1").fetchall()]

        for n_rows in SIZES:
            info = load(conn, n_rows)
            meta["sizes"][str(n_rows)] = {"load": info, "plans": {}}
            log(f"\n=== {n_rows:,} rows | chunks={info['chunks']} | hypertable {info['bytes_hypertable_total']/1e6:.1f} MB, plain {info['bytes_plain_total']/1e6:.1f} MB")

            for qname, (template, spec) in QUERIES.items():
                params = params_for(conn, spec)
                sql = {kind: template.format(t=table) for kind, table in TABLES.items()}
                result_rows = {kind: len(conn.execute(sql[kind], params).fetchall()) for kind in TABLES}
                assert result_rows["hypertable"] == result_rows["plain"], f"{qname}: tables disagree {result_rows}"
                meta["sizes"][str(n_rows)]["plans"][qname] = {kind: explain(conn, sql[kind], params) for kind in TABLES}
                for kind in TABLES:                                    # warm-up, untimed
                    for _ in range(WARMUPS):
                        conn.execute(sql[kind], params).fetchall()

                series = {kind: [] for kind in TABLES}
                for i in range(runs):
                    order = ("hypertable", "plain") if i % 2 == 0 else ("plain", "hypertable")   # interleave, alternate who goes first
                    for kind in order:
                        t0 = time.perf_counter()
                        rows = conn.execute(sql[kind], params).fetchall()
                        ms = (time.perf_counter() - t0) * 1000
                        series[kind].append(ms)
                        raw_rows.append({"rows_in_table": n_rows, "query": qname, "table": kind, "run": i + 1,
                                         "client_ms": round(ms, 3), "result_rows": len(rows)})
                log(f"  {qname:34s} result rows {result_rows['hypertable']:>5d} | "
                    f"hypertable first/min/max {series['hypertable'][0]:7.2f}/{min(series['hypertable']):7.2f}/{max(series['hypertable']):7.2f} ms | "
                    f"plain {series['plain'][0]:7.2f}/{min(series['plain']):7.2f}/{max(series['plain']):7.2f} ms")

    with (OUT / "raw_measurements.csv").open("w", newline="", encoding="utf-8") as f:
        w = csv.DictWriter(f, fieldnames=list(raw_rows[0]))
        w.writeheader()
        w.writerows(raw_rows)
    (OUT / "environment_and_plans.json").write_text(json.dumps(meta, indent=2, default=str), encoding="utf-8")
    log(f"\nwrote {len(raw_rows)} raw measurements to {OUT / 'raw_measurements.csv'}")


if __name__ == "__main__":
    main()
