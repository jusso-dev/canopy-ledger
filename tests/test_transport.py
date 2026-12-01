import json
import unittest
from http.server import BaseHTTPRequestHandler, HTTPServer
from threading import Thread
from unittest.mock import Mock, patch

from canopy.cloud import Azure
from canopy.notify import send_card


class Transport(unittest.TestCase):
    def test_arm_requests_over_loopback(self):
        sub = "11111111-1111-4111-8111-111111111111"
        rid = f"/subscriptions/{sub}/resourceGroups/apps/providers/Microsoft.Web/sites/payroll"
        tags = {"costCentre": "finance"}
        calls = []

        class Endpoint(BaseHTTPRequestHandler):
            def log_message(self, *args):
                pass

            def reply(self, body):
                self.send_response(200)
                self.send_header("Content-Type", "application/json")
                self.end_headers()
                self.wfile.write(json.dumps(body).encode())

            def record(self):
                body = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
                calls.append((self.command, self.path, body))
                return body

            def do_POST(self):
                body = self.record()
                if body["options"].get("$skipToken") == "page2":
                    self.reply({"data": [], "resultTruncated": "false"})
                else:
                    self.reply({"data": [{"id": rid}], "$skipToken": "page2"})

            def do_GET(self):
                self.reply({"properties": {"tags": tags}})

            def do_PATCH(self):
                body = self.record()
                if body["operation"] != "Merge":
                    self.send_error(400)
                    return
                tags.update(body["properties"]["tags"])
                self.reply({"properties": {"tags": tags}})

        with patch("socket.getfqdn", return_value="localhost"):
            server = HTTPServer(("127.0.0.1", 0), Endpoint)
        thread = Thread(target=server.serve_forever, daemon=True)
        thread.start()
        try:
            cloud = Azure.__new__(Azure)
            cloud.subs = [sub]
            cloud.credential = Mock()
            cloud.credential.get_token.return_value.token = "fixture"
            with patch("canopy.cloud.ARM", f"http://127.0.0.1:{server.server_port}"):
                self.assertEqual(list(cloud.inventory()), [{"id": rid}])
                cloud.patch(rid, {"ownerTeam": "finance"})
                self.assertEqual(
                    cloud.tags(rid), {"ownerTeam": "finance", "costCentre": "finance"}
                )
                self.assertEqual([c[0] for c in calls], ["POST", "POST", "PATCH"])
                self.assertIn(
                    rid + "/providers/Microsoft.Resources/tags/default", calls[-1][1]
                )
        finally:
            server.shutdown()
            thread.join()
            server.server_close()

    def test_workflow_rejects_redirect_and_handles_acceptance(self):
        cfg = {"teams": {"finance": {"workflow_env": "TEST_CANOPY_WORKFLOW"}}}
        with (
            patch.dict(
                "os.environ",
                {"TEST_CANOPY_WORKFLOW": "https://example.invalid/fixture"},
            ),
            patch("canopy.notify.requests.post") as post,
        ):
            post.return_value.status_code = 302
            with self.assertRaises(RuntimeError):
                send_card(cfg, "finance", {})
            post.return_value.status_code = 202
            send_card(cfg, "finance", {"type": "message"})
            self.assertFalse(post.call_args.kwargs["allow_redirects"])
