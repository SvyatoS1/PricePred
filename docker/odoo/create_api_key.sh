#!/usr/bin/env sh
# Creates an API key for the Odoo administrator (for local development) and prints it.
# The key is shown once and cannot be read back later: put it in Erp__Odoo__ApiKey (and ODOO_API_KEY for seed_odoo.py).
#
#   docker compose --profile erp stop odoo     # not required, but avoids two Odoo processes on one database
#   sh docker/odoo/create_api_key.sh [database] [days-valid]
#
# For anything beyond local use, create a dedicated integration user in Odoo with only the product access it needs.
set -eu
DB="${1:-pricepred_erp}"
DAYS="${2:-90}"

docker compose --profile erp run --rm -T odoo odoo shell -d "$DB" --no-http <<PY 2>/dev/null | sed -n 's/^APIKEY=//p'
import datetime
admin = env.ref('base.user_admin')
key = env['res.users.apikeys'].with_user(admin).sudo()._generate(None, 'pricepred-sync', datetime.datetime.now() + datetime.timedelta(days=$DAYS))
print("APIKEY=" + key)
env.cr.commit()
PY
