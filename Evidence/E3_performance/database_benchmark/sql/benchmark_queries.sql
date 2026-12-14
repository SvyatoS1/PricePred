-- Queries of benchmarks/timescale_vs_postgres.py (QUERIES), rendered for both tables.
-- {t} = "SalesRecords" (TimescaleDB hypertable) or "SalesRecords_plain" (plain PostgreSQL table).
-- %s = bound parameter (psycopg, server-side prepare disabled). __ALL_PRODUCT_IDS__ = array of all 1000 product ids.

-- Q1_history_90d; parameters: ['2026-07-03', '2026-10-01']
SELECT "SaleDate", "Quantity", "Price" FROM "SalesRecords" WHERE "ProductId" = md5('bench-product-500')::uuid AND "SaleDate" >= %s AND "SaleDate" < %s ORDER BY "SaleDate";
SELECT "SaleDate", "Quantity", "Price" FROM "SalesRecords_plain" WHERE "ProductId" = md5('bench-product-500')::uuid AND "SaleDate" >= %s AND "SaleDate" < %s ORDER BY "SaleDate";

-- Q1b_history_365d; parameters: ['2025-10-01', '2026-10-01']
SELECT "SaleDate", "Quantity", "Price" FROM "SalesRecords" WHERE "ProductId" = md5('bench-product-500')::uuid AND "SaleDate" >= %s AND "SaleDate" < %s ORDER BY "SaleDate";
SELECT "SaleDate", "Quantity", "Price" FROM "SalesRecords_plain" WHERE "ProductId" = md5('bench-product-500')::uuid AND "SaleDate" >= %s AND "SaleDate" < %s ORDER BY "SaleDate";

-- Q2_nightly_window_all_products; parameters: ['__ALL_PRODUCT_IDS__', '2026-07-01', '2026-10-01']
SELECT "ProductId", SUM("Quantity")::bigint, SUM("Quantity" * "Price"), MIN("SaleDate") FROM "SalesRecords" WHERE "ProductId" = ANY(%s) AND "SaleDate" >= %s AND "SaleDate" < %s GROUP BY "ProductId";
SELECT "ProductId", SUM("Quantity")::bigint, SUM("Quantity" * "Price"), MIN("SaleDate") FROM "SalesRecords_plain" WHERE "ProductId" = ANY(%s) AND "SaleDate" >= %s AND "SaleDate" < %s GROUP BY "ProductId";

-- Q3_monthly_trend_full_history; parameters: []
SELECT date_trunc('month', "SaleDate") AS m, SUM("Quantity"), AVG("Price") FROM "SalesRecords" WHERE "ProductId" = md5('bench-product-500')::uuid GROUP BY 1 ORDER BY 1;
SELECT date_trunc('month', "SaleDate") AS m, SUM("Quantity"), AVG("Price") FROM "SalesRecords_plain" WHERE "ProductId" = md5('bench-product-500')::uuid GROUP BY 1 ORDER BY 1;
