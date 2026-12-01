import base64
import json
import os
import re
import tempfile
import unittest
from datetime import UTC, datetime, timedelta
from pathlib import Path
from unittest.mock import Mock, patch

from canopy.cloud import Azure, Demo, checked_id, tag
from canopy.config import settings
from canopy.db import connect, initialise
from canopy.ledger import Conflict, apply, decide, plan, scan, workload
from canopy.notify import notify
from canopy.web import create_app


class Pilot(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        with patch.dict(os.environ, {"CANOPY_MODE": "demo", "CANOPY_CONFIG": ""}):
            self.cfg = settings()
        self.cfg["db"] = str(Path(self.tmp.name) / "ledger.sqlite")
        initialise(self.cfg)
        self.db = connect(self.cfg["db"])
        self.addCleanup(self.db.close)
        self.cloud = Demo(self.db, self.cfg)
        scan(self.db, self.cfg, self.cloud)
        self.wid = self.wid_for("Payroll")
        self.app = create_app(self.cfg)
        self.client = self.app.test_client()

    def wid_for(self, name):
        return self.db.execute(
            "SELECT id FROM workloads WHERE name=?", (name,)
        ).fetchone()[0]

    def w(self):
        return workload(self.db, self.cfg, self.wid)

    def confirm(self, **kwargs):
        decide(
            self.db,
            self.cfg,
            self.wid,
            "demo-reviewer",
            self.w()["revision"],
            "confirm",
            "finance",
            kwargs.get("classification", "confidential"),
            kwargs.get("criticality", "high"),
            kwargs.get("exclude", []),
        )

    def preview(self):
        return plan(self.db, self.cfg, self.cloud, self.wid, "demo-ops")

    def write(self, pid):
        return apply(self.db, self.cfg, self.cloud, pid, "demo-ops")

    def post(self, url, data=None):
        self.client.get("/")
        with self.client.session_transaction() as sess:
            token = sess["csrf"]
        return self.client.post(url, data={"csrf": token, **(data or {})})

    def test_inventory_search_conflict_and_unknown(self):
        self.assertEqual(len(self.w()["members"]), 3)
        self.assertEqual(self.w()["evidence"]["owner"], {"finance": 2})
        self.assertIn(b"Payroll", self.client.get("/?q=PAYROLL-WEB").data)
        self.assertNotIn(b"payroll-web", self.client.get("/?q=nothing").data)
        self.assertEqual(
            workload(self.db, self.cfg, self.wid_for("Reporting"))["status"],
            "Conflicting answers",
        )
        self.assertIsNone(
            workload(self.db, self.cfg, self.wid_for("Archive"))["assigned"]
        )
        page = self.client.get("/w/" + self.wid).data
        for value in [b"Enabled", b"Disabled", b"Unknown", b"Public network access"]:
            self.assertIn(value, page)

    def test_partial_or_corrupt_scan_preserves_snapshot(self):
        def interrupted():
            yield next(self.cloud.inventory())
            raise RuntimeError("interrupted")

        with self.assertRaises(RuntimeError):
            scan(self.db, self.cfg, Mock(inventory=interrupted))
        self.assertEqual(len(self.w()["members"]), 3)
        row = next(self.cloud.inventory())
        with self.assertRaises(ValueError):
            scan(self.db, self.cfg, Mock(inventory=lambda: [row, row]))
        self.assertEqual(len(self.w()["members"]), 3)

    def test_separate_subscription_and_material_change(self):
        self.confirm()
        rows = list(self.cloud.inventory())
        moved = dict(rows[0])
        sub = "22222222-2222-4222-8222-222222222222"
        self.cfg["subscriptions"].append(sub)
        moved["id"] = moved["id"].replace(moved["subscriptionId"], sub)
        moved["subscriptionId"] = sub
        scan(self.db, self.cfg, Mock(inventory=lambda: [*rows[1:], moved]))
        self.assertEqual(
            self.db.execute(
                "SELECT count(*) FROM workloads WHERE name='Payroll'"
            ).fetchone()[0],
            2,
        )
        self.assertIsNone(self.w()["confirmed"])

    def test_routing_access_revision_and_membership(self):
        old = self.w()["revision"]
        with self.assertRaises(PermissionError):
            decide(
                self.db, self.cfg, self.wid, "demo-platform", old, "confirm", "finance"
            )
        decide(
            self.db, self.cfg, self.wid, "demo-reviewer", old, "redirect", "platform"
        )
        with self.assertRaises(PermissionError):
            self.confirm()
        with self.assertRaises(Conflict):
            decide(
                self.db,
                self.cfg,
                self.wid,
                "demo-platform",
                old,
                "confirm",
                "platform",
                "internal",
                "low",
            )
        with self.assertRaises(ValueError):
            decide(
                self.db,
                self.cfg,
                self.wid,
                "demo-platform",
                self.w()["revision"],
                "confirm",
                "platform",
                "internal",
                "low",
                ["wrong"],
            )

    def test_unknown_exclusion_expiry(self):
        omitted = self.w()["members"][0]["id"]
        self.confirm(classification="unknown", exclude=[omitted])
        _, entries = self.preview()
        self.assertTrue(
            all(
                e["id"] != omitted and "dataClassification" not in e["changes"]
                for e in entries
            )
        )
        self.db.execute(
            "UPDATE workloads SET confirmed=? WHERE id=?",
            ((datetime.now(UTC) - timedelta(days=91)).isoformat(), self.wid),
        )
        self.assertEqual(self.w()["status"], "Review overdue")
        with self.assertRaises(Conflict):
            self.preview()

    def test_tag_guard_drift_replay_and_persistence(self):
        with self.assertRaises(Conflict):
            self.preview()
        self.confirm()
        pid, entries = self.preview()
        rid = entries[0]["id"]
        self.cloud.patch(rid, {"businessCriticality": "low"})
        self.assertEqual(self.write(pid)[0][1], "drift: preview again")
        updated, _ = self.preview()
        self.assertEqual(self.write(updated)[0][1], "applied")
        self.assertEqual(self.write(updated)[0][1], "already applied")
        self.assertEqual(tag(self.cloud.tags(rid), "costCentre"), "operations")
        scan(self.db, self.cfg, self.cloud)
        self.assertEqual(self.w()["status"], "Confirmed")
        with connect(self.cfg["db"]) as another:
            self.assertIn(
                "demo-ops",
                another.execute(
                    "SELECT actor FROM audit WHERE event='apply'"
                ).fetchone(),
            )

    def test_no_reverting_partial_failure(self):
        self.confirm(criticality="low")
        pid, entries = self.preview()
        self.assertEqual(len(entries), 3)
        real = self.cloud.patch

        def flaky(rid, changes):
            if rid == entries[1]["id"]:
                raise RuntimeError("synthetic")
            real(rid, changes)

        with patch.object(self.cloud, "patch", side_effect=flaky):
            result = self.write(pid)
        self.assertEqual(
            [v for _, v in result], ["applied", "failed: RuntimeError", "applied"]
        )
        self.assertEqual(
            [v for _, v in self.write(pid)],
            ["already applied", "applied", "already applied"],
        )

    def test_unreadable_preview_skips_only_one_resource(self):
        self.confirm(criticality="low")
        blocked = self.w()["members"][0]["id"]
        read = self.cloud.tags

        def filtered(rid):
            if rid == blocked:
                raise RuntimeError("not taggable")
            return read(rid)

        with patch.object(self.cloud, "tags", side_effect=filtered):
            pid, entries = self.preview()
        self.assertEqual(entries[0]["unavailable"], "RuntimeError")
        self.assertEqual(
            [s for _, s in self.write(pid)],
            ["skipped: preview unavailable", "applied", "applied"],
        )

    def test_excluded_resource_search_marks_exception(self):
        row = self.w()["members"][0]
        self.confirm(exclude=[row["id"]])
        self.assertIn(
            b"Excluded from this ownership confirmation",
            self.client.get("/", query_string={"q": row["id"]}).data,
        )

    def test_previews_expire_and_reject_changed_reviews(self):
        self.confirm()
        pid, _ = self.preview()
        self.db.execute("UPDATE plans SET created='2000-01-01T00:00:00+00:00'")
        with self.assertRaises(Conflict):
            self.write(pid)
        pid, _ = self.preview()
        self.confirm()
        with self.assertRaises(Conflict):
            self.write(pid)

    def test_notifications_retry_dedupe_and_expiry(self):
        deliver = Mock(side_effect=RuntimeError("secret URL"))
        self.assertEqual(notify(self.db, self.cfg, deliver)[0][1], "failed")
        deliver.side_effect = None
        self.assertEqual(len(notify(self.db, self.cfg, deliver)), 1)
        _, team, payload = deliver.call_args.args
        self.assertEqual(team, "finance")
        self.assertTrue(
            payload["attachments"][0]["content"]["actions"][0]["url"].endswith(self.wid)
        )
        self.assertEqual(notify(self.db, self.cfg, deliver), [])
        self.confirm()
        self.assertEqual(notify(self.db, self.cfg, deliver), [])
        self.db.execute(
            "UPDATE workloads SET confirmed='2000-01-01T00:00:00+00:00' WHERE id=?",
            (self.wid,),
        )
        self.assertEqual(len(notify(self.db, self.cfg, deliver)), 1)
        self.assertNotIn(
            "secret URL",
            str([r[0] for r in self.db.execute("SELECT detail FROM audit")]),
        )

    def test_http_end_to_end(self):
        url = "/w/" + self.wid
        self.assertEqual(
            self.post("/demo/actor", {"actor": "demo-reviewer"}).status_code, 303
        )
        self.assertEqual(self.client.get("/audit").status_code, 403)
        self.assertEqual(self.post(url + "/preview").status_code, 403)
        self.assertEqual(self.client.post(url + "/review").status_code, 403)
        result = self.post(
            url + "/review",
            {
                "action": "confirm",
                "revision": self.w()["revision"],
                "classification": "confidential",
                "criticality": "high",
            },
        )
        self.assertEqual(result.status_code, 303)
        self.post("/demo/actor", {"actor": "demo-ops"})
        preview = self.post(url + "/preview")
        self.assertEqual(preview.status_code, 200)
        pid = re.search(rb"/plans/([a-f0-9]+)/apply", preview.data)[1].decode()
        self.assertIn(b"applied", self.post("/plans/" + pid + "/apply").data)
        self.assertIn(b"demo-reviewer", self.client.get("/audit").data)
        self.assertIn(b"confirmed", self.client.get(url).data.lower())

    def test_host_scope_and_csrf(self):
        self.assertEqual(
            self.client.get("/", base_url="http://evil.example").status_code, 403
        )
        self.assertEqual(
            self.client.get("/", environ_base={"REMOTE_ADDR": "10.0.0.1"}).status_code,
            403,
        )
        self.post("/demo/actor", {"actor": "demo-platform"})
        self.assertEqual(self.client.get("/w/" + self.wid).status_code, 404)
        self.assertEqual(self.post("/plans/any/apply").status_code, 403)

    def test_hosted_identity_and_demo_separation(self):
        cfg = {**self.cfg, "mode": "azure", "tenant_id": "tenant"}
        with self.assertRaises(ValueError):
            initialise(cfg)
        cfg["db"] = str(Path(self.tmp.name) / "azure.sqlite")
        client = create_app(cfg).test_client()
        self.assertEqual(client.get("/").status_code, 401)

        def principal(tenant, actor):
            p = {
                "auth_typ": "aad",
                "claims": [{"typ": "tid", "val": tenant}, {"typ": "oid", "val": actor}],
            }
            return {
                "X-MS-CLIENT-PRINCIPAL": base64.b64encode(
                    json.dumps(p).encode()
                ).decode()
            }

        self.assertEqual(
            client.get("/", headers=principal("wrong", "demo-ops")).status_code, 403
        )
        self.assertEqual(
            client.get("/", headers=principal("tenant", "stranger")).status_code, 403
        )
        self.assertEqual(
            client.get("/", headers=principal("tenant", "demo-ops")).status_code, 200
        )

    def test_arg_pagination_and_arm_merge_contract(self):
        cloud = Azure.__new__(Azure)
        cloud.subs = self.cfg["subscriptions"]
        cloud.call = Mock(
            side_effect=[{"data": [1], "$skipToken": "next"}, {"data": [2]}]
        )
        self.assertEqual(list(cloud.inventory()), [1, 2])
        self.assertEqual(cloud.call.call_args.args[2]["options"]["$skipToken"], "next")
        cloud.call = Mock()
        rid = self.w()["members"][0]["id"]
        cloud.patch(rid, {"ownerTeam": "finance"})
        method, url, body = cloud.call.call_args.args
        self.assertEqual((method, body["operation"]), ("PATCH", "Merge"))
        self.assertTrue(url.startswith("https://management.azure.com" + rid))
        with self.assertRaises(ValueError):
            checked_id(
                rid.replace(
                    self.cfg["subscriptions"][0], "11111111-2222-4333-8444-555555555555"
                ),
                cloud.subs,
            )

    def test_truncated_snapshot_and_concurrent_change(self):
        cloud = Azure.__new__(Azure)
        cloud.subs = self.cfg["subscriptions"]
        cloud.call = Mock(return_value={"data": [], "resultTruncated": "true"})
        with self.assertRaises(RuntimeError):
            list(cloud.inventory())

        def changed():
            yield from self.cloud.inventory()
            self.confirm()

        with self.assertRaises(Conflict):
            scan(self.db, self.cfg, Mock(inventory=changed))
        self.assertEqual(self.w()["status"], "Confirmed")


if __name__ == "__main__":
    unittest.main()
