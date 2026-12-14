"""
Browser end-to-end check of the administration screens (real Edge, real WebSocket circuit). Not part of the automated suite:
it needs a running app on http://localhost:5099 seeded with `--seed`, and Playwright (`pip install playwright`). It changes
data (rules, users, prices), so run it against a scratch database.

    PRICEPRED_E2E_PASSWORD=... python e2e_admin.py <screenshot-dir>
"""
from __future__ import annotations

import os
import sys
import uuid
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


class Session:
    """One browser profile: its own cookies, its own circuit, its own error log."""

    def __init__(self, browser, width: int = 1440, height: int = 900):
        self.context = browser.new_context(viewport={"width": width, "height": height}, locale="uk-UA", color_scheme="light")
        self.page = self.context.new_page()
        self.problems: list[str] = []
        self.circuits = 0
        self.page.on("pageerror", lambda e: self.problems.append(f"pageerror: {e}"))
        self.page.on("console", self._on_console)

    def _on_console(self, m) -> None:
        # A 403 the test provokes on purpose is reported as a console error by the browser; anything else is a real problem.
        if m.type == "error" and "403" not in m.text:
            self.problems.append(f"console.error: {m.text}")
        if "WebSocket connected" in m.text:
            self.circuits += 1

    def open(self, path: str) -> None:
        """Full page load, then wait until the page is interactive: clicks before the circuit connects are lost."""
        before = self.circuits
        self.page.goto(BASE + path)
        for _ in range(100):
            if self.circuits > before:
                self.page.wait_for_timeout(300)
                return
            self.page.wait_for_timeout(100)
        raise AssertionError(f"Blazor circuit did not connect on {path}")

    def sign_in(self, email: str, password: str) -> None:
        self.page.goto(BASE + "/login")
        self.page.fill("#email", email)
        self.page.fill("#password", password)
        before = self.circuits
        self.page.click("button[type=submit]")
        self.page.wait_for_selector("h1:has-text('Рекомендації')")
        for _ in range(100):
            if self.circuits > before:
                self.page.wait_for_timeout(300)
                return
            self.page.wait_for_timeout(100)
        raise AssertionError("Blazor circuit did not connect after sign-in")


def rules_field(page, label: str):
    return page.locator(".form-grid .field", has_text=label).locator("input")


def main() -> None:
    with sync_playwright() as p:
        browser = p.chromium.launch(channel="msedge", headless=True)
        admin = Session(browser)
        page = admin.page

        admin.sign_in("admin@pricepred.local", PASSWORD)
        nav = page.locator("nav.mainnav").inner_text()
        check("administrators see the administration sections", "Товари" in nav and "Користувачі" in nav and "Фонові завдання" in nav, nav.replace("\n", " · "))
        page.screenshot(path=str(OUT / "a1-queue-with-nav.png"))

        # --- the catalog
        page.get_by_role("link", name="Товари", exact=True).click()
        page.wait_for_selector("h1:has-text('Товари та правила цін')")
        expect(page.locator("table.selectable tbody tr").first).to_be_visible()
        check("the catalog lists products", page.locator("table.selectable tbody tr").count() > 0, page.locator("p.count").inner_text())
        page.screenshot(path=str(OUT / "a2-catalog.png"))

        page.fill("#search", "Product 0")
        page.locator("form.filters button[type=submit]").click()
        expect(page.locator("p.count")).not_to_have_text("Знайдено: 1916")
        expect(page.locator("p.count")).to_contain_text("Знайдено")
        check("search narrows the catalog", True, page.locator("p.count").inner_text())

        # --- the rule editor
        row = page.locator("table.selectable tbody tr").first
        name = row.locator("button.rowbtn").inner_text()
        row.locator("button.rowbtn").click()
        expect(page.locator("form.rules-form")).to_be_visible()
        check("selecting a product opens its rules", name in page.locator("aside.side h2").inner_text(), name)
        check("nothing to save before a change", page.locator("form.rules-form button.primary").is_disabled())
        corridor = page.locator(".preview").inner_text()
        page.screenshot(path=str(OUT / "a3-rules-editor.png"))

        change = rules_field(page, "Максимальна зміна")
        change.fill("5" if change.input_value() != "5" else "10")   # either way the corridor moves, so the script can run repeatedly
        expect(page.locator(".preview")).not_to_have_text(corridor)
        check("the allowed corridor follows the typing", True, page.locator(".preview").inner_text())

        cost = rules_field(page, "Собівартість")
        original_cost = cost.input_value()
        cost.fill("abc")
        expect(page.locator(".field .hint.error")).to_contain_text("число")
        check("a typo is flagged on its field and blocks saving", page.locator("form.rules-form button.primary").is_disabled())
        page.screenshot(path=str(OUT / "a4-rules-invalid.png"))

        cost.fill("99999")
        expect(page.locator(".rules-form .banner.warn")).to_contain_text("суперечать")
        check("contradictory rules are explained and need a tick", page.locator("form.rules-form button.primary").is_disabled())
        page.screenshot(path=str(OUT / "a5-rules-contradiction.png"))
        cost.fill(original_cost)

        page.locator("form.rules-form button.primary").click()
        expect(page.locator("section.detail .banner.ok")).to_contain_text("Правила збережено")
        check("saving reports success", True)
        page.screenshot(path=str(OUT / "a6-rules-saved.png"))
        page.locator("section.detail .banner.ok button").click()
        expect(page.locator("section.detail .banner.ok")).to_contain_text("Перерахунок запущено")
        check("a recalculation can be started from there", True)

        # --- the rule change is in the product's history, attributed
        page.locator("aside.side a.btn.link").click()
        page.wait_for_url("**/history")
        rules = page.locator("section[aria-labelledby=rules-title]")
        expect(rules.locator("tbody tr").first).to_be_visible()
        text = rules.inner_text()
        check("the history shows who changed which rule", "admin@pricepred.local" in text and "Максимальна зміна ціни" in text, text.replace("\n", " ")[-90:])
        page.screenshot(path=str(OUT / "a7-history-rules.png"), full_page=True)

        # --- users
        page.get_by_role("link", name="Користувачі", exact=True).click()
        page.wait_for_selector("h1:has-text('Користувачі')")
        expect(page.locator("tbody tr").first).to_be_visible()
        own = page.locator("tbody tr", has_text="admin@pricepred.local")
        check("your own row cannot lock you out", own.locator("select").is_disabled() and own.locator("button").count() == 0)
        page.screenshot(path=str(OUT / "a8-users.png"))

        email = f"e2e-{uuid.uuid4().hex[:8]}@shop.ua"
        page.fill("#new-email", email)
        page.locator("form.filters button.primary").click()
        secret = page.locator("code.secret")
        expect(secret).to_be_visible()
        temporary = secret.inner_text()
        check("adding a user shows a temporary password once", len(temporary) == 16)
        page.screenshot(path=str(OUT / "a9-user-created.png"))
        expect(page.locator("tbody tr", has_text=email)).to_be_visible()

        # --- the new person signs in, changes the password, and has no administration
        person = Session(browser)
        other = person.page
        person.sign_in(email, temporary)
        nav = other.locator("nav.mainnav").inner_text()
        check("a manager sees no administration sections", "Товари" not in nav and "Користувачі" not in nav, nav.replace("\n", " · "))
        response = other.goto(BASE + "/admin/users")
        check("a manager is refused the admin pages", response is not None and response.status == 403, str(response.status if response else None))
        person.open("/")

        other.get_by_role("link", name="Змінити пароль").click()
        other.wait_for_selector("h1:has-text('Зміна пароля')")
        other.screenshot(path=str(OUT / "a10-change-password.png"))
        other.fill("#current", "wrong")
        other.fill("#new", "a-brand-new-password")
        other.fill("#repeat", "a-brand-new-password")
        other.get_by_role("button", name="Змінити пароль").click()
        expect(other.locator(".banner.error")).to_contain_text("Поточний пароль неправильний")
        check("a wrong current password is refused", True)
        other.fill("#current", temporary)
        other.fill("#new", "a-brand-new-password")
        other.fill("#repeat", "a-brand-new-password")
        other.get_by_role("button", name="Змінити пароль").click()
        expect(other.locator(".banner.ok")).to_contain_text("Пароль змінено")
        check("changing the password works and keeps the session", "/account/password" in other.url)

        before = person.circuits
        other.get_by_role("link", name="Рекомендації", exact=True).click()
        other.wait_for_selector("h1:has-text('Рекомендації')")
        for _ in range(100):
            if person.circuits > before:
                break
            other.wait_for_timeout(100)
        check("from the static page, navigation returns to the live dashboard", person.circuits > before)

        # --- the administrator deactivates them: their session ends
        admin_row = page.locator("tbody tr", has_text=email)
        admin_row.get_by_role("button", name="Деактивувати").click()
        expect(admin_row).to_contain_text("сесії користувача завершаться")
        page.screenshot(path=str(OUT / "a11-user-deactivate-confirm.png"))
        admin_row.get_by_role("button", name="Підтвердити").click()
        expect(admin_row).to_contain_text("Деактивований")
        check("deactivating asks first, then applies", True)
        other.goto(BASE + "/")
        other.wait_for_url("**/login**")
        check("a deactivated user's session ends at the next request", "/login" in other.url)
        other.fill("#email", email)
        other.fill("#password", "a-brand-new-password")
        other.click("button[type=submit]")
        expect(other.get_by_text("Невірна електронна пошта або пароль.")).to_be_visible()
        check("a deactivated user cannot sign in", True)

        # --- the background jobs dashboard
        page.get_by_role("link", name="Фонові завдання").click()
        page.wait_for_url("**/hangfire**")
        check("the jobs dashboard opens for administrators", "PricePred" in page.title() or page.locator("body").inner_text() != "", page.url)

        # --- phone width and dark mode
        narrow = Session(browser, width=390, height=844)
        narrow.sign_in("admin@pricepred.local", PASSWORD)
        overflow = narrow.page.evaluate("() => document.documentElement.scrollWidth - document.documentElement.clientWidth")
        check("the review queue fits a phone without sideways scrolling", overflow <= 0, f"{overflow}px")
        narrow.open("/admin/users")
        overflow = narrow.page.evaluate("() => document.documentElement.scrollWidth - document.documentElement.clientWidth")
        check("the users page fits a phone without sideways scrolling", overflow <= 0, f"{overflow}px")
        narrow.page.screenshot(path=str(OUT / "a12-users-phone.png"), full_page=True)
        narrow.open("/admin/products")
        overflow = narrow.page.evaluate("() => document.documentElement.scrollWidth - document.documentElement.clientWidth")
        check("the catalog fits a phone without sideways scrolling", overflow <= 0, f"{overflow}px")
        narrow.page.emulate_media(color_scheme="dark")
        narrow.page.locator("button.rowbtn").first.click()
        expect(narrow.page.locator("form.rules-form")).to_be_visible()
        narrow.page.locator("form.rules-form").scroll_into_view_if_needed()
        narrow.page.screenshot(path=str(OUT / "a13-rules-phone-dark.png"))

        problems = admin.problems + person.problems + narrow.problems
        check("no JavaScript errors or console errors", not problems, "; ".join(problems[:5]))
        browser.close()

    print(f"\n{'ALL CHECKS PASSED' if not check.failed else str(check.failed) + ' CHECK(S) FAILED'}")
    sys.exit(1 if check.failed else 0)


if __name__ == "__main__":
    main()
