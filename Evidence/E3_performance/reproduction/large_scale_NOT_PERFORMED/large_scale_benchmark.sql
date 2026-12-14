-- =====================================================================================================================
-- PREPARED, NOT PERFORMED (2026-11-30). Reviewer gap GAP-09: TimescaleDB at 10-15 million rows WITH native compression and
-- continuous aggregates, against plain PostgreSQL (with an equivalent materialized view, for a fair comparison).
--
-- Run ONLY in an isolated throwaway container (see README.md in this folder), never against pricepred-db-1:
-- it TRUNCATEs "SalesRecords" and DELETEs "Products" in the target database (same as benchmarks/timescale_vs_postgres.py).
-- Schema: the application's EF migrations must have been applied first (hypertable "SalesRecords", 30-day chunks).
-- psql variables: -v rows=12000000  (10 000 000 .. 15 000 000)
-- =====================================================================================================================
\set ON_ERROR_STOP on
\timing on

-- ---------------------------------------------------------------- 1. data (same generator as the 10k-1M benchmark)
TRUNCATE "SalesRecords";
DELETE FROM "Products";
INSERT INTO "Products" ("Id","Name","Category","Cost","MinPrice","MaxPrice","CurrentPrice","MinMarginThreshold","MaxPriceChangePercent","IsActive")
SELECT md5('bench-product-'||g)::uuid, 'bench '||g, 'cat'||(g % 20), 50, 60, 200, 100, 0.15, 0.10, true FROM generate_series(1,1000) g;

SELECT setseed(0.42);
INSERT INTO "SalesRecords" ("ProductId","SaleDate","Quantity","Price")
SELECT md5('bench-product-'||(1+floor(random()*1000)::int))::uuid,
       timestamptz '2023-10-01' + random() * (timestamptz '2026-10-01' - timestamptz '2023-10-01'),
       1+floor(random()*20)::int, round((5+random()*495)::numeric, 2)
FROM generate_series(1, :rows);

DROP TABLE IF EXISTS "SalesRecords_plain";
CREATE TABLE "SalesRecords_plain" (LIKE "SalesRecords" INCLUDING DEFAULTS INCLUDING CONSTRAINTS INCLUDING INDEXES INCLUDING IDENTITY);
INSERT INTO "SalesRecords_plain" SELECT * FROM "SalesRecords";
VACUUM ANALYZE "SalesRecords"; VACUUM ANALYZE "SalesRecords_plain"; VACUUM ANALYZE "Products";

-- ---------------------------------------------------------------- 2. series A: uncompressed hypertable vs plain table
--   Run Q1, Q1b, Q2, Q3 of Evidence/E3_performance/database_benchmark/sql/benchmark_queries.sql with the same harness
--   (3 warm-ups, 20 interleaved timed runs); record sizes:
SELECT hypertable_size('"SalesRecords"') AS hyper_bytes, pg_total_relation_size('"SalesRecords_plain"') AS plain_bytes,
       (SELECT count(*) FROM timescaledb_information.chunks WHERE hypertable_name='SalesRecords') AS chunks;

-- ---------------------------------------------------------------- 3. series B: native compression (columnstore)
--   Chunks older than the last 90 days of the simulated span are compressed (the "hot" window stays row-store, as a
--   pricing system writes recent sales). segmentby ProductId matches the per-product history queries.
ALTER TABLE "SalesRecords" SET (timescaledb.compress, timescaledb.compress_segmentby = '"ProductId"',
                                timescaledb.compress_orderby = '"SaleDate" DESC');
SELECT count(compress_chunk(c, if_not_compressed => true))
FROM show_chunks('"SalesRecords"', older_than => timestamptz '2026-07-03') c;
VACUUM ANALYZE "SalesRecords";
SELECT pg_size_pretty(before_compression_total_bytes) AS before, pg_size_pretty(after_compression_total_bytes) AS after
FROM hypertable_compression_stats('"SalesRecords"');
--   Re-run Q1, Q1b, Q2, Q3 (same harness).

-- ---------------------------------------------------------------- 4. series C: continuous aggregate vs plain materialized view
CREATE MATERIALIZED VIEW sales_monthly_cagg WITH (timescaledb.continuous) AS
SELECT "ProductId", time_bucket(INTERVAL '1 month', "SaleDate") AS month,
       SUM("Quantity") AS units, SUM("Quantity" * "Price") AS revenue, COUNT(*) AS n
FROM "SalesRecords" GROUP BY "ProductId", time_bucket(INTERVAL '1 month', "SaleDate") WITH NO DATA;
CALL refresh_continuous_aggregate('sales_monthly_cagg', NULL, NULL);

CREATE MATERIALIZED VIEW sales_monthly_plain_mv AS
SELECT "ProductId", date_trunc('month', "SaleDate") AS month,
       SUM("Quantity") AS units, SUM("Quantity" * "Price") AS revenue, COUNT(*) AS n
FROM "SalesRecords_plain" GROUP BY 1, 2;
CREATE INDEX ON sales_monthly_plain_mv ("ProductId", month);
ANALYZE sales_monthly_plain_mv;

--   Q3c (monthly trend of one product from the aggregate) - time both, same harness:
--   SELECT month, units, revenue / NULLIF(units,0) FROM sales_monthly_cagg     WHERE "ProductId" = md5('bench-product-500')::uuid ORDER BY month;
--   SELECT month, units, revenue / NULLIF(units,0) FROM sales_monthly_plain_mv WHERE "ProductId" = md5('bench-product-500')::uuid ORDER BY month;
--   Q2c (all products, last 3 months, from the aggregate):
--   SELECT "ProductId", SUM(units), SUM(revenue) FROM sales_monthly_cagg     WHERE month >= '2026-07-01' AND month < '2026-10-01' GROUP BY 1;
--   SELECT "ProductId", SUM(units), SUM(revenue) FROM sales_monthly_plain_mv WHERE month >= '2026-07-01' AND month < '2026-10-01' GROUP BY 1;
--   Also record: refresh time of the cagg after inserting 1 day of new rows vs REFRESH MATERIALIZED VIEW of the plain view
--   (the plain view must be fully recomputed; this is where TimescaleDB is expected to differ).
