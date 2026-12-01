"""Optional full-browser pilot. Run with playwright and an installed Chromium browser."""

import os
import tempfile
from pathlib import Path
from threading import Thread

from playwright.sync_api import expect, sync_playwright
from werkzeug.serving import make_server

from canopy.cloud import Demo
from canopy.config import settings
from canopy.db import connect, initialise
from canopy.ledger import scan
from canopy.web import create_app


def main():
    with tempfile.TemporaryDirectory() as directory:
        os.environ.update(
            CANOPY_MODE="demo",
            CANOPY_CONFIG="",
            CANOPY_DB=str(Path(directory) / "demo.sqlite"),
        )
        cfg = settings()
        initialise(cfg)
        db = connect(cfg["db"])
        try:
            scan(db, cfg, Demo(db, cfg))
        finally:
            db.close()
        server = make_server("127.0.0.1", 0, create_app(cfg))
        thread = Thread(target=server.serve_forever, daemon=True)
        thread.start()
        try:
            with sync_playwright() as driver:
                browser = driver.chromium.launch(
                    executable_path=os.getenv("CHROMIUM_PATH") or None
                )
                try:
                    page = browser.new_page()
                    page.goto(f"http://127.0.0.1:{server.server_port}")
                    page.get_by_role("searchbox").fill("payroll-web")
                    page.get_by_role("button", name="Search", exact=True).click()
                    expect(
                        page.get_by_role("link", name="Payroll", exact=True)
                    ).to_be_visible()
                    expect(
                        page.get_by_role("link", name="Reporting", exact=True)
                    ).to_have_count(0)
                    page.get_by_label("Local demo role").select_option("demo-reviewer")
                    page.get_by_role("button", name="Switch role").click()
                    page.get_by_role("link", name="Payroll", exact=True).click()
                    page.get_by_role("button", name="Confirm workload").click()
                    expect(page.get_by_text("Confirmed", exact=True)).to_be_visible()
                    page.get_by_label("Local demo role").select_option("demo-ops")
                    page.get_by_role("button", name="Switch role").click()
                    page.get_by_role("link", name="Payroll", exact=True).click()
                    page.get_by_role("button", name="Preview tag changes").click()
                    expect(page.get_by_role("cell", name="ownerTeam")).to_be_visible()
                    page.get_by_role("button", name="Apply to 1 resource(s)").click()
                    expect(page.get_by_text("applied", exact=True)).to_be_visible()
                    page.get_by_role("link", name="Audit history").click()
                    expect(
                        page.get_by_role("cell", name="demo-reviewer", exact=True)
                    ).to_be_visible()
                    print(
                        "Browser pilot passed: search, review, preview, apply and audit"
                    )
                finally:
                    browser.close()
        finally:
            server.shutdown()
            thread.join()
            server.server_close()


if __name__ == "__main__":
    main()
