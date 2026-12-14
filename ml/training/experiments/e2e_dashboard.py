"""
Browser end-to-end check of the Blazor dashboard (real Edge, real WebSocket circuit). Not part of the automated suite:
it needs a running app on http://localhost:5099 seeded with `--seed`, and Playwright (`pip install playwright`).

    PRICEPRED_E2E_PASSWORD=... python e2e_dashboard.py <screenshot-dir>
"""
from __future__ import annotations

import json
import os
import sys
import urllib.request
from pathlib import Path

from playwright.sync_api import expect, sync_playwright

BASE = "http://localhost:5099"
OUT = Path(sys.argv[1]) if len(sys.argv) > 1 else Path(".")
OUT.mkdir(parents=True, exist_ok=True)
PASSWORD = os.environ["PRICEPRED_E2E_PASSWORD"]


def check(label: str, ok: bool, detail: str = "") -> None:
    print(f"[{'PASS' if ok else 'FAIL'}] {label}{(' - ' + detail) if detail else ''}", flush=True)
    if not ok:
        check.failed += 1


check.failed = 0


def main() -> None:
    with sync_playwright() as p:
        browser = p.chromium.launch(channel="msedge", headless=True)
        context = browser.new_context(viewport={"width": 1440, "height": 900}, locale="uk-UA", color_scheme="light")
        page = context.new_page()
        problems: list[str] = []
        circuit = {"up": False}

        def on_console(m):
            if m.type == "error":
                problems.append(f"console.error: {m.text}")
            if "WebSocket connected" in m.text:
                circuit["up"] = True   # the Blazor circuit is live: components are now interactive

        page.on("pageerror", lambda e: problems.append(f"pageerror: {e}"))
        page.on("console", on_console)

        def wait_for_circuit() -> None:
            # A server-rendered page is not interactive until the SignalR circuit connects; clicks before that are lost.
            page.wait_for_function("() => true")
            for _ in range(100):
                if circuit["up"]:
                    return
                page.wait_for_timeout(100)
            raise AssertionError("Blazor circuit did not connect within 10 s")

        # --- anonymous -> redirected to the login page
        page.goto(BASE + "/")
        page.wait_for_url("**/login**")
        check("anonymous visitor is redirected to /login", "/login" in page.url, page.url)
        page.screenshot(path=str(OUT / "01-login.png"))

        # --- wrong password, then right password
        page.fill("#email", "manager@pricepred.local")
        page.fill("#password", "wrong")
        page.click("button[type=submit]")
        expect(page.get_by_text("Incorrect email or password.")).to_be_visible()
        check("wrong password shows an error", True)
        page.fill("#password", PASSWORD)
        page.click("button[type=submit]")
        page.wait_for_selector("table.selectable tbody tr")
        wait_for_circuit()
        check("login lands on the review queue", page.url.rstrip("/") == BASE, page.url)

        # --- the queue
        rows = page.locator("table.selectable tbody tr")
        count_text = page.locator("p.count").inner_text()
        check("queue lists recommendations", rows.count() > 0, f"{rows.count()} rows on page 1; {count_text}")
        check("header shows the user", "manager@pricepred.local" in page.locator("header.topbar").inner_text())
        sync_strip = page.locator("section.sync").inner_text()
        check("sync strip says when prices were read from the ERP", ("ERP" in sync_strip or "Odoo" in sync_strip) and "Prices" in sync_strip, sync_strip.replace("\n", " ")[:120])
        page.screenshot(path=str(OUT / "02-queue.png"))

        def open_first_detail() -> None:
            # A click in the first instants after the circuit connects can arrive before the interactive render has attached
            # its handlers and is dropped (inherent to Blazor Server; humans don't hit that window). Retry like a user would.
            for _ in range(6):
                rows.first.locator("button.rowbtn").click()
                try:
                    page.wait_for_selector("svg.shap-svg", timeout=3000)
                    return
                except Exception:  # noqa: BLE001
                    continue
            raise AssertionError("detail panel did not open")

        # --- open a detail (interactive: this needs the SignalR circuit)
        first_name = rows.first.locator("button.rowbtn").inner_text()
        open_first_detail()
        check("detail panel opens with a SHAP chart", page.locator("g.bar-row").count() >= 2, f"{page.locator('g.bar-row').count()} bars")
        check("detail shows the selected product", first_name in page.locator("section.detail h2").inner_text())
        check("policy banner is shown for a binding recommendation", page.locator("div.banner.info").count() > 0)
        page.screenshot(path=str(OUT / "03-detail.png"))

        # --- chart hover/focus readout
        page.locator("g.bar-row").first.hover()
        check("hovering a bar shows the readout", "demand forecast" in page.locator("p.readout").inner_text(), page.locator("p.readout").inner_text())
        # UI updates travel over the WebSocket, so assertions must wait for the DOM instead of reading it instantly.
        page.locator("button.link", has_text="Show as table").click()
        expect(page.locator("table.shap-table tbody tr").first).to_be_visible()
        check("table view toggles on", page.locator("table.shap-table tbody tr").count() >= 2)
        page.locator("button.link", has_text="Hide table").click()
        expect(page.locator("table.shap-table")).to_have_count(0)

        # --- client-side validation of the manual price
        page.fill(".price-editor input", "999999")
        expect(page.locator("p.hint.error")).to_have_count(1)
        check("out-of-range price is rejected client-side", True, page.locator("p.hint").first.inner_text())
        check("submit stays disabled", page.locator(".price-editor button[type=submit]").is_disabled())
        page.fill(".price-editor input", "abc")
        expect(page.locator("p.hint.error")).to_contain_text("must be a number")
        check("non-numeric price is rejected", True)
        page.screenshot(path=str(OUT / "04-invalid-price.png"))

        # --- confirm the first recommendation for real
        pending_before = int(page.locator("p.count").inner_text().split(":")[1])
        page.locator("button.primary").click()
        page.wait_for_selector("p.banner.ok")
        check("confirm shows a success banner", "confirmed" in page.locator("p.banner.ok").inner_text().lower(), page.locator("p.banner.ok").inner_text())
        page.wait_for_function("(n) => parseInt(document.querySelector('p.count').innerText.split(':')[1]) < n", arg=pending_before)
        check("confirmed product left the queue", True, f"{pending_before} -> {page.locator('p.count').inner_text()}")
        page.screenshot(path=str(OUT / "05-after-confirm.png"))

        # --- the audit/history page
        page.locator("a", has_text="Price history").first.click()
        # Wait for the history page itself: the queue page has an <h1> too, so waiting for "h1" would read the old page.
        page.wait_for_url("**/history")
        audit = page.locator("section[aria-labelledby=audit-title] table.data")
        expect(audit.locator("tbody tr").first).to_be_visible()
        check("history page lists the audit entry", audit.locator("tbody tr").count() >= 1)
        check("history shows who changed it", "manager@pricepred.local" in audit.inner_text())
        transfer = page.locator("section[aria-labelledby=sync-title]").inner_text()
        check("history shows the price's transfer to the ERP", "Delivered" in transfer or "Waiting to be sent" in transfer, transfer.replace("\n", " ")[-80:])
        page.screenshot(path=str(OUT / "06-history.png"))
        page.go_back()  # a client-side navigation inside the same circuit: no new WebSocket, nothing to wait for
        page.wait_for_selector("table.selectable tbody tr")

        # --- live refresh: trigger a recalculation from outside and watch the open page update WITHOUT a reload
        marker = page.evaluate("() => { window.__noReload = true; return true; }")
        req = urllib.request.Request(BASE + "/dev/recalculate", method="POST")
        urllib.request.urlopen(req).read()
        page.wait_for_selector("p.banner.info:has-text('Recalculation finished')", timeout=30000)
        check("live notice appears after a recalculation", True, page.locator("p.banner.info").first.inner_text())
        check("without a page reload", page.evaluate("() => window.__noReload === true"))

        # --- dark mode
        page.emulate_media(color_scheme="dark")
        open_first_detail()
        page.screenshot(path=str(OUT / "07-dark-detail.png"))
        bg = page.evaluate("() => getComputedStyle(document.body).backgroundColor")
        check("dark mode switches the surface", bg != "rgb(245, 244, 241)", bg)

        # --- logout
        page.emulate_media(color_scheme="light")
        page.get_by_role("button", name="Sign out").click()
        page.wait_for_url("**/login**")
        page.goto(BASE + "/")
        page.wait_for_url("**/login**")
        check("logout ends the session", "/login" in page.url)

        check("no JavaScript errors or console errors", not problems, "; ".join(problems[:5]))
        browser.close()

    print(f"\n{'ALL CHECKS PASSED' if not check.failed else str(check.failed) + ' CHECK(S) FAILED'}")
    sys.exit(1 if check.failed else 0)


if __name__ == "__main__":
    main()
