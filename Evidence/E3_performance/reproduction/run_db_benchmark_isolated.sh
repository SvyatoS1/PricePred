#!/usr/bin/env bash
# NEW REPRODUCTION of E3 (database) in an ISOLATED, throwaway TimescaleDB container. Never touches pricepred-db-1 or its volume.
#   bash Evidence/E3_performance/reproduction/run_db_benchmark_isolated.sh [runs=20]
#   MATCH_ORIGINAL_SETTINGS=1 bash ... : before loading, applies (ALTER SYSTEM + restart) the server settings recorded by the
#       ORIGINAL run in benchmarks/results/environment_and_plans.json; a fresh timescale image otherwise auto-tunes itself
#       (timescaledb-tune at init) to very different values. Output then goes to raw/reproduced_matched_settings.
# Requires: Docker running, image timescale/timescaledb:2.30.2-pg16, dotnet-ef, ml/.venv with psycopg.
set -euo pipefail
cd "$(dirname "$0")/../../.."                       # repo root
RUNS="${1:-20}"
NAME=evidence-bench-db
PORT=55433
SUFFIX=""
[ "${MATCH_ORIGINAL_SETTINGS:-0}" = "1" ] && SUFFIX="_matched_settings"
LOGDIR=Evidence/E3_performance/database_benchmark/logs
OUTDIR=Evidence/E3_performance/database_benchmark/raw/reproduced$SUFFIX
mkdir -p "$LOGDIR" "$OUTDIR"
PW="$(ml/.venv/Scripts/python -c 'import secrets;print(secrets.token_hex(16))')"   # ephemeral, never written to disk

if docker ps -a --format '{{.Names}}' | grep -qx "$NAME"; then echo "container $NAME already exists - remove it first"; exit 1; fi
docker run -d --name "$NAME" -e POSTGRES_PASSWORD="$PW" -e POSTGRES_DB=pricepred_bench -p 127.0.0.1:$PORT:5432 \
  timescale/timescaledb:2.30.2-pg16 > /dev/null
trap 'docker rm -f "$NAME" > /dev/null 2>&1 || true' EXIT     # removes ONLY the throwaway container (anonymous volume included)
wait_ready() { until docker exec "$NAME" pg_isready -U postgres -d pricepred_bench > /dev/null 2>&1; do sleep 2; done; sleep 3; }
# the image's init phase runs a temporary server (pg_isready already says "ready") and then restarts it: wait for the real one
until docker logs "$NAME" 2>&1 | grep -q "PostgreSQL init process complete"; do sleep 2; done
wait_ready

if [ -n "$SUFFIX" ]; then
  ml/.venv/Scripts/python - > "$LOGDIR/matched_settings.sql" <<'EOF'
import json
s = json.load(open("benchmarks/results/environment_and_plans.json", encoding="utf-8"))["environment"]["settings"]
# The original script recorded `setting || unit`, so a value of 16384 pages with unit 8kB was stored as "163848kB".
# Decode the parameters whose pg_settings unit is 8kB back to kB (16384 * 8kB = 131072kB = 128MB).
PAGE_UNIT = {"shared_buffers", "effective_cache_size"}
for k, v in sorted(s.items()):
    if k in PAGE_UNIT and v.endswith("8kB"):
        v = f"{int(v[:-3]) * 8}kB"
    print(f"ALTER SYSTEM SET {k} = '{v}';")
EOF
  docker exec -i "$NAME" psql -v ON_ERROR_STOP=1 -U postgres -d pricepred_bench < "$LOGDIR/matched_settings.sql" > "$LOGDIR/reproduced${SUFFIX}_alter_system.log"
  docker restart "$NAME" > /dev/null
  wait_ready
fi

CONN="Host=localhost;Port=$PORT;Database=pricepred_bench;Username=postgres;Password=$PW"
PRICEPRED_MIGRATIONS_CONNECTION="$CONN" dotnet ef database update -p src/Infrastructure -s src/Infrastructure \
  > "$LOGDIR/reproduced${SUFFIX}_migrations.log" 2>&1

docker exec "$NAME" psql -U postgres -d pricepred_bench -Atc "SELECT version(); SELECT extversion FROM pg_extension WHERE extname='timescaledb';" \
  > "$LOGDIR/reproduced${SUFFIX}_server_versions.txt"
docker exec "$NAME" sh -c 'nproc; grep MemTotal /proc/meminfo' >> "$LOGDIR/reproduced${SUFFIX}_server_versions.txt"

EVIDENCE_DB_OUT="reproduced$SUFFIX" BENCH_DSN="host=localhost port=$PORT dbname=pricepred_bench user=postgres password=$PW" \
  ml/.venv/Scripts/python -u Evidence/E3_performance/reproduction/reproduce_db_benchmark.py "$RUNS" 2>&1 | tee "$LOGDIR/reproduced${SUFFIX}_benchmark_console.log"

docker exec "$NAME" pg_dump -U postgres -d pricepred_bench --schema-only --no-owner --no-privileges \
  -t '"SalesRecords"' -t '"SalesRecords_plain"' -t '"Products"' > Evidence/E3_performance/database_benchmark/sql/database_schema${SUFFIX}.sql
echo "done; container $NAME removed on exit"
