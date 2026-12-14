#!/bin/sh
# Runs once on first container start (empty data dir). Creates the least-privilege runtime role.
# The app connects as pricepred_app; migrations run as the owner (POSTGRES_USER) in the one-shot "migrate" service.
set -eu

psql -v ON_ERROR_STOP=1 --username "$POSTGRES_USER" --dbname "$POSTGRES_DB" \
     -v app_password="$PRICEPRED_APP_PASSWORD" <<'EOSQL'
CREATE ROLE pricepred_app LOGIN PASSWORD :'app_password';
GRANT CONNECT ON DATABASE pricepred TO pricepred_app;
GRANT USAGE ON SCHEMA public TO pricepred_app;
-- Hangfire keeps its tables in its own schema, pre-created here and owned by the app role. The role deliberately has
-- NO "CREATE ON DATABASE": with it, the app role could create a schema that shadows names (e.g. create_hypertable)
-- resolved unqualified by migrations running as the superuser.
CREATE SCHEMA hangfire AUTHORIZATION pricepred_app;
-- Tables created later by the owner (EF migrations) are readable/writable by default; the migrations that create
-- "AuditLog" and "__EFMigrationsHistory" explicitly revoke what the runtime role must not have.
ALTER DEFAULT PRIVILEGES IN SCHEMA public GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO pricepred_app;
ALTER DEFAULT PRIVILEGES IN SCHEMA public GRANT USAGE, SELECT ON SEQUENCES TO pricepred_app;
EOSQL
