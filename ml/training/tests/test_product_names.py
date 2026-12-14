import numpy as np
import pandas as pd

from pricepred_ml import synthetic
from pricepred_ml.product_names import CATEGORY_FAMILY, FAMILIES, catalog_names, product_name


def test_a_name_depends_only_on_the_product_id_and_category():
    assert product_name("7c68e7297c7df2535c9f0dcd61007f64", "furniture_decor") == \
        product_name("7c68e7297c7df2535c9f0dcd61007f64", "furniture_decor")
    assert not product_name("7c68e7297c7df2535c9f0dcd61007f64", "furniture_decor").startswith("Product ")


def test_every_mapped_category_has_a_family_and_unknown_ones_fall_back():
    assert set(CATEGORY_FAMILY.values()) <= set(FAMILIES)
    assert product_name("abc", "a_category_nobody_has_seen")   # "general"


def test_names_in_a_catalog_are_unique_and_do_not_depend_on_its_order():
    products = [(f"{i:032x}", "bed_bath_table") for i in range(500)]   # one category: many repeats to disambiguate

    names = catalog_names(products)

    assert len(set(names.values())) == len(products)
    assert names == catalog_names(reversed(products))


def test_the_catalog_gets_names_without_changing_any_cost_or_price():
    panel = pd.DataFrame({
        "product_id": ["a" * 32, "b" * 32, "a" * 32],
        "period": pd.to_datetime(["2018-01-01", "2018-01-01", "2018-02-01"]),
        "price": [10.0, 20.0, 11.0],
        "category": ["toys", "auto", "toys"],
    })

    rng = np.random.default_rng(42)
    catalog = synthetic.generate_product_catalog(panel, rng)

    expected = catalog_names([("a" * 32, "toys", 11.0), ("b" * 32, "auto", 20.0)])   # latest prices
    assert dict(zip(catalog["external_id"], catalog["name"])) == expected
    # The names draw nothing: the function still makes exactly one draw (the cost ratios), so every later number
    # in the pipeline is what it was before the products had names.
    reference = np.random.default_rng(42)
    reference.uniform(0.50, 0.75, size=2)
    assert rng.random() == reference.random()


def test_with_prices_the_kind_of_product_follows_the_price_within_its_category():
    # 100 phones from 10 to 1000: the cheap end gets accessories, the dear end gets phones
    products = [(f"{i:032x}", "telephony", 10.0 * (i + 1)) for i in range(100)]

    names = catalog_names(products)

    cheapest = [names[pid] for pid, _, _ in products[:10]]
    dearest = [names[pid] for pid, _, _ in products[-10:]]
    assert all(any(k in n for k in ("Screen Protector", "Charging Cable", "Phone Case")) for n in cheapest)
    assert all(any(k in n for k in ("Cordless Phone", "Smartphone", "Bluetooth Earbuds")) for n in dearest)
    assert len(set(names.values())) == len(products)
