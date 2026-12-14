"""
How far apart are real prices for the same product in two Ukrainian shops? The synthetic layer assumes a competitor differs by
+/-5-15% (config.COMPETITOR_DEVIATION). Separate pilot: nothing here feeds production.

Shops. Ten were checked on 2026-11-04. Rozetka and Comfy refuse automated clients. The terms of Prom.ua, Hotline and Epicentr ban
automated collection or copying, and Foxtrot, Moyo and Allo restrict public use or require consent, so none of these are used.
Citrus and Brain showed no such rule on the legal pages found: that is not permission, so check before relying on this.

How it behaves: an honest client name, at most one request per 3 seconds per shop's turn, robots.txt rules obeyed, and a shop is dropped
for the rest of the run after any 403 or 429. Pairs are found from sitemap URLs, so only likely matches are fetched. Raw data stays in
the git-ignored ml/data/raw/ua_prices; only aggregates are written to the repository.

    cd ml/training
    ../.venv/Scripts/python -I -u experiments/ua_price_gaps.py collect [max_pairs_per_category]
    ../.venv/Scripts/python -I -u experiments/ua_price_gaps.py analyze
"""
from __future__ import annotations

import csv
import gzip
import json
import random
import re
import sys
import time
import urllib.error
import urllib.request
from collections import defaultdict
from pathlib import Path
from statistics import median

sys.stdout.reconfigure(encoding="utf-8")

REPO = Path(__file__).resolve().parents[3]
RAW = REPO / "ml/data/raw/ua_prices"
RESULTS = Path(__file__).with_name("ua_price_gaps_results.json")
UA = "PricePredThesisResearch/0.1 (academic study of retail price dispersion; low volume)"
DELAY_SECONDS = 3
ROBOTS = {"citrus": "https://citrus.ua/robots.txt", "brain": "https://brain.com.ua/robots.txt"}

# category: (Citrus's first path segment, Brain's slug prefix in Ukrainian URLs)
CATEGORIES = {
    "smartphones": ("smartfony", "Mobilniy_telefon"),
    "laptops": ("noutbuki-i-ultrabuki", "Noutbuk"),
    "tvs": ("televizory", "Televizor"),
    "monitors": ("monitory", "Monitor"),
    "headphones": ("naushniki", "Navushniki"),
}
ASSUMED_LOW, ASSUMED_HIGH = 0.05, 0.15   # config.COMPETITOR_DEVIATION
SUSPECT_RATIO = 1.5                      # a bigger gap is more likely a wrong match than a real price: reported separately
CODE = re.compile(r"^(?=(?:.*[a-z]){2})(?=(?:.*\d){2})[a-z0-9]{5,}$")   # two letters and two digits: "b01370" is only a code's tail
MEMORY = re.compile(r"^\d+(gb|tb|mb|hz|gbssd|tbssd)$")
COLOURS = {"black", "white", "silver", "gray", "grey", "blue", "green", "red", "yellow", "gold", "pink", "purple", "beige", "orange", "brown", "violet"}
NOT_NEW_SLUG = {"utsinka", "uczinka", "ucinka", "utsenka", "refurbished", "bu", "vzhivaniy", "vzhyvanyi", "vzhivanij"}
NOT_NEW_NAME = re.compile(r"(?i)уцінк|уценк|б/в|б/у|вживан|відновлен|refurb")


def tokens(text: str) -> list[str]:
    return [t for t in re.split(r"[^a-z0-9]+", text.lower()) if t]


def codes(toks: list[str]) -> set[str]:
    return {t for t in toks if CODE.match(t) and not MEMORY.match(t)}


def near(a: str, b: str) -> bool:
    return a != b and len(a) == len(b) and sum(x != y for x, y in zip(a, b)) <= 2


def conflict(a: list[str], b: list[str]) -> bool:
    """Signs of two different variants: nearly equal model codes (PA248QV and PA278QV), other memory, or other colours."""
    ca, cb = codes(a), codes(b)
    if any(near(x, y) for x in ca - cb for y in cb - ca):
        return True
    memory_a, memory_b = {t for t in a if MEMORY.match(t)}, {t for t in b if MEMORY.match(t)}
    if memory_a and memory_b and not memory_a & memory_b:
        return True
    colours_a, colours_b = set(a) & COLOURS, set(b) & COLOURS
    return bool(colours_a and colours_b and not colours_a & colours_b)


def citrus_slug(url: str) -> list[str]:
    return tokens(re.sub(r"-\d+\.html$", "", url.rsplit("/", 1)[-1]))


def brain_slug(url: str, prefix: str) -> list[str]:
    name = re.sub(r"-p\d+\.html$", "", url.rsplit("/", 1)[-1])
    return tokens(name[len(prefix):])


def find_pairs(citrus: list[str], brain: list[str]) -> dict[str, list[tuple[str, str]]]:
    """A pair shares a manufacturer's code, or has exactly the same words."""
    out: dict[str, list[tuple[str, str]]] = {}
    for category, (segment, prefix) in CATEGORIES.items():
        by_code, by_words = defaultdict(list), defaultdict(list)
        for url in brain:
            name = url.rsplit("/", 1)[-1]
            if "/ukr/" in url and name.startswith(prefix):
                toks = brain_slug(url, prefix)
                for code in codes(toks):
                    by_code[code].append(url)
                by_words[frozenset(toks)].append(url)
        pairs, used = [], set()
        for url in citrus:
            if url.split("/")[3] != segment:
                continue
            toks = citrus_slug(url)
            if NOT_NEW_SLUG & set(toks):
                continue
            matches = by_words.get(frozenset(toks), [])
            if not matches:
                shared = [by_code[c] for c in codes(toks) if len(by_code.get(c, [])) == 1]
                matches = shared[0] if shared else []
            if len(matches) == 1 and matches[0] not in used and not conflict(toks, brain_slug(matches[0], prefix)):
                used.add(matches[0])
                pairs.append((url, matches[0]))
        out[category] = pairs
    return out


class Robots:
    def __init__(self, text: str):
        self.rules, applies = [], False
        for line in text.splitlines():
            line = line.split("#")[0].strip()
            if line.lower().startswith("user-agent:"):
                applies = line.split(":", 1)[1].strip() == "*"
            elif applies and line.lower().startswith("disallow:"):
                rule = line.split(":", 1)[1].strip()
                if rule:
                    self.rules.append(re.compile(re.escape(rule).replace(r"\*", ".*").replace(r"\$", "$")))

    def allowed(self, url: str) -> bool:
        path = "/" + url.split("/", 3)[3]
        return not any(r.match(path) for r in self.rules)


def fetch(url: str) -> tuple[int | str, str]:
    time.sleep(DELAY_SECONDS)
    req = urllib.request.Request(url, headers={"User-Agent": UA, "Accept-Language": "uk", "Accept-Encoding": "gzip"})
    try:
        with urllib.request.urlopen(req, timeout=60) as r:
            body = r.read()
            if body[:2] == b"\x1f\x8b":
                body = gzip.decompress(body)
            return r.status, body.decode("utf-8", "replace")
    except urllib.error.HTTPError as e:
        return e.code, ""
    except Exception as e:  # a timeout or dropped connection loses one page, not the run
        return type(e).__name__, ""


def parse_product(page: str) -> dict | None:
    """The page's own structured data only: a price guessed from page text could be a neighbouring product's."""
    for m in re.finditer(r"<script[^>]+application/ld\+json[^>]*>(.*?)</script>", page, flags=re.S):
        try:
            data = json.loads(m.group(1).strip())
        except ValueError:
            continue
        for item in data if isinstance(data, list) else [data]:
            if isinstance(item, dict) and item.get("@type") == "Product":
                offer = item.get("offers")
                offer = offer[0] if isinstance(offer, list) and offer else offer
                if isinstance(offer, dict) and offer.get("price") and offer.get("priceCurrency") == "UAH":
                    return {"name": item.get("name") or "", "mpn": item.get("mpn") or "", "price": float(offer["price"]),
                            "availability": str(offer.get("availability", "")).rsplit("/", 1)[-1]}
    return None


def collect(max_pairs: int) -> None:
    citrus = (RAW / "citrus_urls.txt").read_text(encoding="utf-8").split()
    brain = (RAW / "brain_urls.txt").read_text(encoding="utf-8").split()
    all_pairs = find_pairs(citrus, brain)
    rules = {shop: Robots(fetch(url)[1]) for shop, url in ROBOTS.items()}

    path = RAW / "pairs.csv"
    done, stored = set(), defaultdict(int)
    if path.exists():
        with path.open(encoding="utf-8", newline="") as f:
            for r in csv.DictReader(f):
                done.add(r["citrus_url"])
                stored[r["category"]] += 1      # the limit is per category across runs, so resuming does not exceed it
    fields = ["category", "observed_on", "citrus_url", "brain_url", "citrus_name", "brain_name", "brain_mpn", "citrus_price", "brain_price",
              "citrus_availability", "brain_availability"]
    new_file = not path.exists()
    refused: set[str] = set()
    with path.open("a", encoding="utf-8", newline="") as f:
        writer = csv.DictWriter(f, fields)
        if new_file:
            writer.writeheader()
        rng = random.Random(42)
        for category, pairs in all_pairs.items():
            rng.shuffle(pairs)
            print(f"{category}: {len(pairs)} likely pairs, fetching up to {max_pairs}", flush=True)
            fetched = stored[category]
            for citrus_url, brain_url in pairs:
                if fetched >= max_pairs or refused:
                    break
                if citrus_url in done or not (rules["citrus"].allowed(citrus_url) and rules["brain"].allowed(brain_url)):
                    continue
                products = {}
                for shop, url in (("citrus", citrus_url), ("brain", brain_url)):
                    status, page = fetch(url)
                    if status in (403, 429):
                        refused.add(shop)
                        print(f"{shop} answered {status}: stopping, and not retrying", flush=True)
                        break
                    products[shop] = parse_product(page) if status == 200 else None
                if refused:
                    break
                fetched += 1
                a, b = products["citrus"], products["brain"]
                if a and b:
                    writer.writerow({"category": category, "observed_on": time.strftime("%Y-%m-%d"), "citrus_url": citrus_url, "brain_url": brain_url,
                                     "citrus_name": a["name"], "brain_name": b["name"], "brain_mpn": b["mpn"], "citrus_price": a["price"], "brain_price": b["price"],
                                     "citrus_availability": a["availability"], "brain_availability": b["availability"]})
                    f.flush()
                if fetched % 20 == 0:
                    print(f"  {category}: {fetched}", flush=True)
    print("refused by:", sorted(refused) or "nobody", flush=True)


def same_product(row: dict) -> bool:
    """Checked again on the real names: a shared manufacturer's code, or the same words apart from the type of product."""
    a, b = tokens(row["citrus_name"]), tokens(row["brain_name"])
    if NOT_NEW_NAME.search(row["citrus_name"]) or NOT_NEW_NAME.search(row["brain_name"]) or conflict(a, b):
        return False
    if codes(a) & codes(b):
        return True
    mpn = tokens(row["brain_mpn"])
    if mpn and any(m in a for m in mpn if CODE.match(m)):
        return True
    # transliterated or Cyrillic product-type words disappear in tokens(), so Latin words of the two names can be compared directly
    return bool(a) and set(a) == set(b)


def share(values: list[float], test) -> float:
    return round(100 * sum(1 for v in values if test(v)) / len(values), 1) if values else float("nan")


def summary(gaps: list[float]) -> dict:
    ordered = sorted(gaps)
    q = lambda p: round(100 * ordered[min(int(p * len(ordered)), len(ordered) - 1)], 1)  # noqa: E731
    return {"pairs": len(gaps), "median_gap_pct": q(0.5), "p25_pct": q(0.25), "p75_pct": q(0.75), "p90_pct": q(0.9),
            "identical_pct": share(gaps, lambda g: g == 0), "under_5_pct": share(gaps, lambda g: g < ASSUMED_LOW),
            "within_5_15_pct": share(gaps, lambda g: ASSUMED_LOW <= g <= ASSUMED_HIGH), "over_15_pct": share(gaps, lambda g: g > ASSUMED_HIGH)}


def analyze() -> None:
    with (RAW / "pairs.csv").open(encoding="utf-8", newline="") as f:
        rows = list(csv.DictReader(f))
    verified = [r for r in rows if same_product(r)]
    in_stock = [r for r in verified if r["citrus_availability"].lower() == "instock" and r["brain_availability"].lower() == "instock"]

    by_category, gaps, suspect, signed = defaultdict(list), [], [], []
    for r in in_stock:
        a, b = float(r["citrus_price"]), float(r["brain_price"])
        if max(a, b) / min(a, b) > SUSPECT_RATIO:
            suspect.append(r)
            continue
        gap = abs(a - b) / ((a + b) / 2)
        gaps.append(gap)
        signed.append((a - b) / ((a + b) / 2))
        by_category[r["category"]].append(gap)

    result = {
        "observed_on": sorted({r["observed_on"] for r in rows}), "pages_pairs_stored": len(rows), "same_product_verified": len(verified),
        "in_stock_at_both": len(in_stock), "excluded_gap_over_50pct": len(suspect),
        "assumption": f"+/-{ASSUMED_LOW:.0%} to {ASSUMED_HIGH:.0%}", "all": summary(gaps),
        "citrus_cheaper_pct": share(signed, lambda s: s < 0), "brain_cheaper_pct": share(signed, lambda s: s > 0), "median_signed_pct": round(100 * median(signed), 1) if signed else None,
        "by_category": {k: summary(v) for k, v in by_category.items()},
    }
    RESULTS.write_text(json.dumps(result, indent=2), encoding="utf-8")
    print(json.dumps(result, indent=2))
    print("\nexcluded as probable wrong matches:")
    for r in suspect[:12]:
        print(" ", r["citrus_price"], r["brain_price"], "|", r["citrus_name"][:58], "|", r["brain_name"][:58])
    print("\nrandom sample of accepted pairs, to read by eye:")
    for r in random.Random(7).sample(in_stock, min(14, len(in_stock))):
        print(" ", r["citrus_price"], r["brain_price"], "|", r["citrus_name"][:58], "|", r["brain_name"][:58])


if __name__ == "__main__":
    if sys.argv[1] == "collect":
        collect(int(sys.argv[2]) if len(sys.argv) > 2 else 60)
    else:
        analyze()
