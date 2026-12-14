#!/usr/bin/env bash
# NEW (2026-11-30): large-scale TimescaleDB benchmark (10 and 15 million rows, compression, continuous aggregates, chunk intervals,
# cold cache) in an ISOLATED, throwaway container. Never touches pricepred-db-1 or its volume.
#   bash Evidence/E3_performance/reproduction/large_scale/run_large_scale.sh
#   env: LARGE_SIZES=10000000,15000000  LARGE_RUNS=20  COLD_RUNS=3  COLD_MEMORY=1g  SKIP_D=1 (no chunk-interval series)
#   run of 2026-11-30 (time-limited): LARGE_SIZES=15000000 LARGE_RUNS=10 COLD_RUNS=2 SKIP_D=1   (smoke test: LARGE_SIZES=200000,300000)
# Requires: Docker running, image timescale/timescaledb:2.30.2-pg16, dotnet-ef, ml/.venv with psycopg.
set -euo pipefail
cd "$(dirname "$0")/../../../.."                    # repo root
NAME=evidence-bench-db-large
PORT=55433
TAG="${OUT_TAG:-large_scale}"
LOGDIR=Evidence/E3_performance/database_benchmark/logs
mkdir -p "$LOGDIR"
PW="$(ml/.venv/Scripts/python -c 'import secrets;print(secrets.token_hex(16))')"   # ephemeral, never written to disk

if docker ps -a --format '{{.Names}}' | grep -qx "$NAME"; then echo "container $NAME already exists - remove it first"; exit 1; fi
docker run -d --name "$NAME" --shm-size=1g -e POSTGRES_PASSWORD="$PW" -e POSTGRES_DB=pricepred_bench -p 127.0.0.1:$PORT:5432 \
  timescale/timescaledb:2.30.2-pg16 > /dev/null
trap 'docker rm -f -v "$NAME" > /dev/null 2>&1 || true' EXIT   # removes ONLY the throwaway container and its anonymous volume
wait_ready() { until docker exec "$NAME" pg_isready -U postgres -d pricepred_bench > /dev/null 2>&1; do sleep 2; done; sleep 3; }
until docker logs "$NAME" 2>&1 | grep -q "PostgreSQL init process complete"; do sleep 2; done
wait_ready

CONN="Host=127.0.0.1;Port=$PORT;Database=pricepred_bench;Username=postgres;Password=$PW"
PRICEPRED_MIGRATIONS_CONNECTION="$CONN" dotnet ef database update -p src/Infrastructure -s src/Infrastructure \
  > "$LOGDIR/${TAG}_migrations.log" 2>&1

{ docker exec "$NAME" psql -U postgres -d pricepred_bench -Atc "SELECT version(); SELECT extversion FROM pg_extension WHERE extname='timescaledb';"
  docker exec "$NAME" sh -c 'nproc; grep MemTotal /proc/meminfo'; docker info --format 'docker {{.ServerVersion}}, VM {{.NCPU}} CPU, {{.MemTotal}} bytes'; } \
  > "$LOGDIR/${TAG}_server_versions.txt"

BENCH_CONTAINER="$NAME" BENCH_DSN="host=127.0.0.1 port=$PORT dbname=pricepred_bench user=postgres password=$PW" \
  OUT_TAG="$TAG" ml/.venv/Scripts/python -u Evidence/E3_performance/reproduction/large_scale/large_scale_benchmark.py 2>&1 \
  | tee "$LOGDIR/${TAG}_benchmark_console.log"
echo "done; container $NAME removed on exit"
