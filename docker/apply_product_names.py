"""Give the demo catalog readable product names, where it still has the placeholders "Product 7c68e729".

Olist has no product names, so older seeds named every product "Product <first 8 characters of its id>". This script
replaces only those placeholders (a name anyone set by hand is left alone; --force replaces every name), in up to three
places:

  1. ml/data/processed/products.csv   (what `--seed` loads into an empty database)
  2. the PricePred database           (compose service "db"; prices, rules and history are not touched)
  3. Odoo                             (compose service "odoo", profile "erp"; skipped with --skip-odoo)

The names come from ml/training/pricepred_ml/product_names.py: stable per product, unique in the catalog, and the kind of
product suits the current price within its category.

    ml/.venv/Scripts/python docker/apply_product_names.py [--skip-odoo] [--odoo-db pricepred_erp] [--force]
"""
import argparse
import base64
import csv
import io
import json
import re
import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "ml" / "training"))
from pricepred_ml.product_names import catalog_names  # noqa: E402

CSV_PATH = ROOT / "ml" / "data" / "processed" / "products.csv"
PLACEHOLDER = re.compile(r"Product [0-9a-f]{8}")


def compose(*args, stdin=None):
    return subprocess.run(["docker", "compose", *args], cwd=ROOT, input=stdin, capture_output=True, text=True,
                          encoding="utf-8", check=True).stdout


def catalog_from_database():
    out = compose("exec", "-T", "db", "psql", "-U", "postgres", "-d", "pricepred", "-c",
                  'COPY (SELECT "ExternalId", "Category", "CurrentPrice" FROM "Products" WHERE "ExternalId" IS NOT NULL) TO STDOUT WITH CSV')
    return [(external_id, category, float(price)) for external_id, category, price in csv.reader(io.StringIO(out))]


def update_csv(names, force):
    if not CSV_PATH.exists():
        print(f"{CSV_PATH.relative_to(ROOT)}: not found, skipped")
        return
    with CSV_PATH.open(encoding="utf-8", newline="") as f:
        rows = list(csv.DictReader(f))
        fields = list(rows[0].keys()) if rows else []
    changed = 0
    for row in rows:
        new = names.get(row["external_id"])
        if new and row["name"] != new and (force or PLACEHOLDER.fullmatch(row["name"])):
            row["name"] = new
            changed += 1
    with CSV_PATH.open("w", encoding="utf-8", newline="") as f:
        writer = csv.DictWriter(f, fieldnames=fields, lineterminator="\n")
        writer.writeheader()
        writer.writerows(rows)
    print(f"{CSV_PATH.relative_to(ROOT)}: {changed} names replaced")


def update_database(names, force):
    data = io.StringIO()
    csv.writer(data, lineterminator="\n").writerows(sorted(names.items()))
    script = (
        "BEGIN;\n"
        "CREATE TEMP TABLE new_names (external_id text PRIMARY KEY, name text NOT NULL) ON COMMIT DROP;\n"
        "COPY new_names FROM STDIN WITH (FORMAT csv);\n" + data.getvalue() + "\\.\n"
        'UPDATE "Products" p SET "Name" = n.name FROM new_names n\n'
        " WHERE p.\"ExternalId\" = n.external_id AND p.\"Name\" <> n.name"
        + ("" if force else " AND p.\"Name\" ~ '^Product [0-9a-f]{8}$'") + ";\n"
        "COMMIT;\n"
    )
    out = compose("exec", "-T", "db", "psql", "-U", "postgres", "-d", "pricepred", "-v", "ON_ERROR_STOP=1", stdin=script)
    updated = re.search(r"UPDATE (\d+)", out)
    print(f"PricePred database: {updated.group(1) if updated else '?'} names replaced")


ODOO_SHELL = """
import base64, json, re
mapping = json.loads(base64.b64decode("{payload}").decode("utf-8"))
templates = env["product.template"].with_context(active_test=False).search([("default_code", "in", list(mapping))])
changed = 0
for t in templates:
    new = mapping.get(t.default_code)
    if new and t.name != new and ({force} or re.fullmatch(r"Product [0-9a-f]{{8}}", t.name or "")):
        t.name = new
        changed += 1
env.cr.commit()
print("RENAMED=%d" % changed)
"""


def update_odoo(names, database, force):
    payload = base64.b64encode(json.dumps(names).encode("utf-8")).decode("ascii")
    out = compose("--profile", "erp", "run", "--rm", "-T", "odoo", "odoo", "shell", "-d", database, "--no-http",
                  stdin=ODOO_SHELL.format(payload=payload, force="True" if force else "False"))
    renamed = re.search(r"RENAMED=(\d+)", out)
    print(f"Odoo ({database}): {renamed.group(1) if renamed else '?'} names replaced")


def main():
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--skip-odoo", action="store_true", help="do not touch Odoo")
    parser.add_argument("--odoo-db", default="pricepred_erp", help="Odoo database (default: pricepred_erp)")
    parser.add_argument("--force", action="store_true", help="replace every name, not only the placeholders")
    args = parser.parse_args()

    catalog = catalog_from_database()
    names = catalog_names(catalog)
    print(f"{len(names)} products, {len(set(names.values()))} distinct names")

    update_csv(names, args.force)
    update_database(names, args.force)
    if not args.skip_odoo:
        update_odoo(names, args.odoo_db, args.force)


if __name__ == "__main__":
    main()
