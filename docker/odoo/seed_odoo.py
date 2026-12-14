"""Load the pricing catalog into Odoo, so the ERP sync has something to read and write.

Each PricePred product becomes an Odoo product whose internal reference (default_code) is the product's ExternalId, which is
how OdooClient matches them. Products whose reference already exists in Odoo are skipped, so the script can be re-run.

    python docker/odoo/seed_odoo.py                    # reads the catalog from the compose "db" service
    python docker/odoo/seed_odoo.py --limit 50         # only the first 50 products

Settings (environment): ODOO_URL (default http://localhost:8069), ODOO_DB (default pricepred_erp), ODOO_API_KEY (required;
see create_api_key.sh). Standard library only.
"""
import argparse
import csv
import io
import json
import os
import subprocess
import sys
import urllib.error
import urllib.request

BATCH = 200


def call(model, method, body):
    request = urllib.request.Request(
        f"{os.environ.get('ODOO_URL', 'http://localhost:8069').rstrip('/')}/json/2/{model}/{method}",
        data=json.dumps(body).encode(),
        headers={
            "Authorization": f"bearer {os.environ['ODOO_API_KEY']}",
            "X-Odoo-Database": os.environ.get("ODOO_DB", "pricepred_erp"),
            "Content-Type": "application/json; charset=utf-8",
        },
    )
    try:
        with urllib.request.urlopen(request, timeout=120) as response:
            return json.load(response)
    except urllib.error.HTTPError as e:
        sys.exit(f"Odoo {model}.{method} failed: HTTP {e.code}: {e.read()[:300].decode(errors='replace')}")


def read_catalog(limit):
    query = (
        'SELECT "ExternalId", "Name", "Category", "Cost", "CurrentPrice" FROM "Products" '
        'WHERE "ExternalId" IS NOT NULL AND "IsActive" ORDER BY "ExternalId"'
        + (f" LIMIT {int(limit)}" if limit else "")
    )
    out = subprocess.run(
        ["docker", "compose", "exec", "-T", "db", "psql", "-U", "postgres", "-d", "pricepred",
         "-c", f"COPY ({query}) TO STDOUT WITH CSV"],
        capture_output=True, text=True, encoding="utf-8", check=True,
    ).stdout
    return list(csv.reader(io.StringIO(out)))


def main():
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--limit", type=int, default=0, help="only the first N products (default: all)")
    limit = parser.parse_args().limit
    if "ODOO_API_KEY" not in os.environ:
        sys.exit("Set ODOO_API_KEY (see docker/odoo/create_api_key.sh).")

    catalog = read_catalog(limit)
    created = skipped = 0
    for start in range(0, len(catalog), BATCH):
        chunk = catalog[start:start + BATCH]
        existing = {
            row["default_code"]
            for row in call("product.template", "search_read",
                            {"domain": [["default_code", "in", [r[0] for r in chunk]]], "fields": ["default_code"],
                             "context": {"active_test": False}})
        }
        new = [
            {
                "default_code": code,
                "name": name,
                "list_price": float(price),
                "standard_price": float(cost),
                "type": "consu",
                "description": f"Category: {category}",
            }
            for code, name, category, cost, price in chunk if code not in existing
        ]
        skipped += len(chunk) - len(new)
        if new:
            call("product.template", "create", {"vals_list": new})
            created += len(new)
        print(f"{min(start + BATCH, len(catalog))}/{len(catalog)}", end="\r", flush=True)
    print(f"\nCreated {created} products, skipped {skipped} that already existed.")


if __name__ == "__main__":
    main()
