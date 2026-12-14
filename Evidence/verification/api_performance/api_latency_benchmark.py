"""
REST API response-time check for the non-functional target "<= 200 ms" (reviewer gap GAP-08).

Read-only: it only sends GET requests (plus one POST /api/auth/login to obtain the session cookie). It refuses any base URL that is
not localhost / 127.0.0.1, so it cannot be pointed at a production deployment. Credentials come from environment variables and
are never printed or written to disk.

Prerequisites (local only):
  * the application running locally against a local/scratch database with seeded demo data
    (e.g. `docker compose up -d db migrate web` with a .env for a non-production environment),
  * a local PricingManager account: PRICEPRED_BENCH_EMAIL / PRICEPRED_BENCH_PASSWORD.

    ml/.venv/Scripts/python Evidence/verification/api_performance/api_latency_benchmark.py --base-url http://localhost:8080 \
        --warmup 20 --runs 200 --out Evidence/verification/api_performance/raw

Output: api_latency_raw.csv (endpoint, repetition, status, client_ms, bytes, timestamp_utc) and api_latency_summary.csv
(n, mean, median, p95, p99, max, share <= 200 ms). Client wall-clock time on the same host = server time + loopback; it does not
include real network latency, so it verifies the server-side budget only.
"""
from __future__ import annotations

import argparse
import csv
import json
import os
import statistics
import threading
import time
import urllib.parse
import urllib.request
from datetime import datetime, timezone
from http.cookiejar import CookieJar
from pathlib import Path

ENDPOINTS = [  # read-only endpoints used by the dashboard; {pid} = a product with a pending recommendation
    "/api/recommendations/pending",
    "/api/categories",
    "/api/products/{pid}",
    "/api/products/{pid}/recommendation",
    "/api/products/{pid}/recommendations",
    "/api/products/{pid}/audit",
    "/api/dynamics/status",
]
TARGET_MS = 200.0


def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("--base-url", required=True)
    ap.add_argument("--warmup", type=int, default=20)
    ap.add_argument("--runs", type=int, default=200)
    ap.add_argument("--out", type=Path, required=True)
    ap.add_argument("--concurrency", type=int, default=1, help="parallel clients; --runs is split between them")
    ap.add_argument("--label", default="catalog", help="scenario label written into the output file names")
    a = ap.parse_args()
    host = urllib.parse.urlparse(a.base_url).hostname
    if host not in ("localhost", "127.0.0.1"):
        raise SystemExit("refusing: only a local application instance may be benchmarked")
    email, password = os.environ.get("PRICEPRED_BENCH_EMAIL"), os.environ.get("PRICEPRED_BENCH_PASSWORD")
    if not email or not password:
        raise SystemExit("set PRICEPRED_BENCH_EMAIL and PRICEPRED_BENCH_PASSWORD (local test account)")

    opener = urllib.request.build_opener(urllib.request.HTTPCookieProcessor(CookieJar()))
    req = urllib.request.Request(a.base_url + "/api/auth/login", data=json.dumps({"email": email, "password": password}).encode(),
                                 headers={"Content-Type": "application/json"}, method="POST")
    opener.open(req, timeout=30).read()
    # The app runs in Production mode, so its auth cookie is marked Secure; over plain http on localhost urllib would never send
    # it back. Local benchmark only (the host check above): clear the flag on the CLIENT's copy of the cookie.
    for h in opener.handlers:
        if isinstance(h, urllib.request.HTTPCookieProcessor):
            for c in h.cookiejar:
                c.secure = False
    pending = json.loads(opener.open(a.base_url + "/api/recommendations/pending", timeout=30).read())
    items = pending if isinstance(pending, list) else pending.get("items", [])
    if not items:
        raise SystemExit("no pending recommendations: seed demo data and run a recalculation first")
    pid = items[0].get("productId") or items[0].get("ProductId")

    a.out.mkdir(parents=True, exist_ok=True)
    jar = next(h for h in opener.handlers if isinstance(h, urllib.request.HTTPCookieProcessor)).cookiejar

    def client_opener():
        """Each concurrent client gets its own opener with a copy of the session cookie (one login only)."""
        own = CookieJar()
        for c in jar:
            own.set_cookie(c)
        return urllib.request.build_opener(urllib.request.HTTPCookieProcessor(own))

    def worker(client: int, ep: str, url: str, n_warm: int, n_runs: int, barrier: threading.Barrier, out: list) -> None:
        op = client_opener()
        for i in range(n_warm + n_runs):
            if i == n_warm:
                barrier.wait()            # all clients start the measured part together
            t0 = time.perf_counter()
            try:
                with op.open(url, timeout=60) as r:
                    body, status = r.read(), r.status
            except urllib.error.HTTPError as e:
                body, status = b"", e.code
            ms = (time.perf_counter() - t0) * 1000
            if i >= n_warm:
                out.append({"scenario": a.label, "concurrency": a.concurrency, "client": client, "endpoint": ep,
                            "repetition": i - n_warm + 1, "status": status, "client_ms": round(ms, 3), "bytes": len(body),
                            "timestamp_utc": datetime.now(timezone.utc).isoformat(timespec="milliseconds")})

    rows: list = []
    per_client = max(1, a.runs // a.concurrency)
    for ep in ENDPOINTS:
        url = a.base_url + ep.format(pid=pid)
        barrier = threading.Barrier(a.concurrency)
        threads = [threading.Thread(target=worker, args=(c, ep, url, a.warmup if c == 0 else 2, per_client, barrier, rows))
                   for c in range(a.concurrency)]
        for t in threads:
            t.start()
        for t in threads:
            t.join()
    tag = f"{a.label}_c{a.concurrency}"
    with (a.out / f"api_latency_raw_{tag}.csv").open("w", newline="", encoding="utf-8") as f:
        w = csv.DictWriter(f, fieldnames=list(rows[0]))
        w.writeheader()
        w.writerows(rows)
    with (a.out / f"api_latency_summary_{tag}.csv").open("w", newline="", encoding="utf-8") as f:
        w = csv.writer(f)
        w.writerow(["scenario", "concurrency", "endpoint", "n", "non_2xx", "mean_ms", "median_ms", "p95_ms", "p99_ms", "max_ms",
                    "share_le_200ms_pct", "mean_bytes"])
        for ep in ENDPOINTS:
            sel = [r for r in rows if r["endpoint"] == ep]
            v = sorted(r["client_ms"] for r in sel)
            bad = sum(1 for r in sel if not 200 <= r["status"] < 300)
            q = lambda p: v[min(len(v) - 1, int(p * len(v)))]  # noqa: E731
            w.writerow([a.label, a.concurrency, ep, len(v), bad, round(statistics.fmean(v), 3), round(statistics.median(v), 3),
                        q(0.95), q(0.99), v[-1], round(100 * sum(x <= TARGET_MS for x in v) / len(v), 2),
                        round(statistics.fmean(r["bytes"] for r in sel))])
            print(f"{ep:42s} n={len(v):4d} non2xx={bad} median={statistics.median(v):8.2f} p95={q(0.95):8.2f} max={v[-1]:8.2f} ms")
    print(f"wrote {len(rows)} measurements to {a.out}")


if __name__ == "__main__":
    main()
