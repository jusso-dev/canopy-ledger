import json
from urllib.parse import quote
from uuid import UUID

import requests

from .db import dump

ARM = "https://management.azure.com"
TAG_API = "2021-04-01"
QUERY = """Resources | project id, name, type, resourceGroup, subscriptionId, tags,
    publicNetworkAccess=tostring(properties.publicNetworkAccess) | order by id asc"""


def tag(tags, key):
    return next((v for k, v in tags.items() if k.casefold() == key.casefold()), None)


def merge(tags, changes):
    names = {k.casefold() for k in changes}
    return {**{k: v for k, v in tags.items() if k.casefold() not in names}, **changes}


def checked_id(rid, subscriptions):
    parts = rid.split("/")
    if (
        len(parts) < 9
        or parts[0]
        or parts[1].lower() != "subscriptions"
        or parts[3].lower() != "resourcegroups"
        or parts[5].lower() != "providers"
        or str(UUID(parts[2])) not in subscriptions
        or any(p in ("", ".", "..") or any(c in p for c in "%?#\\") for p in parts[1:])
    ):
        raise ValueError("Resource outside allowed Azure scope")
    return rid.lower()


class Azure:
    def __init__(self, cfg):
        from azure.identity import ManagedIdentityCredential

        self.credential = ManagedIdentityCredential(
            client_id=cfg.get("managed_identity_client_id")
        )
        self.subs = cfg["subscriptions"]

    def call(self, method, url, data=None):
        token = self.credential.get_token(ARM + "/.default").token
        res = requests.request(
            method,
            url,
            headers={"Authorization": "Bearer " + token},
            json=data,
            timeout=(5, 30),
            allow_redirects=False,
        )
        if not 200 <= res.status_code < 300:
            raise RuntimeError(f"ARM returned HTTP {res.status_code}")
        return res.json() if res.content else {}

    def inventory(self):
        options = {"resultFormat": "objectArray", "$top": 1000}
        seen = set()
        while True:
            result = self.call(
                "POST",
                ARM
                + "/providers/Microsoft.ResourceGraph/resources?api-version=2022-10-01",
                {"subscriptions": self.subs, "query": QUERY, "options": options},
            )
            yield from result["data"]
            token = result.get("$skipToken")
            if not token:
                if str(result.get("resultTruncated", False)).lower() == "true":
                    raise RuntimeError("Azure returned an incomplete snapshot")
                break
            if token in seen:
                raise RuntimeError("Azure repeated a pagination token")
            seen.add(token)
            options = {**options, "$skipToken": token}

    def url(self, rid):
        checked_id(rid, self.subs)
        return (
            ARM
            + quote(rid, safe="/")
            + "/providers/Microsoft.Resources/tags/default?api-version="
            + TAG_API
        )

    def tags(self, rid):
        return self.call("GET", self.url(rid))["properties"]["tags"] or {}

    def patch(self, rid, changes):
        self.call(
            "PATCH",
            self.url(rid),
            {"operation": "Merge", "properties": {"tags": changes}},
        )


class Demo:
    def __init__(self, db, cfg):
        self.db = db
        self.cfg = cfg

    def inventory(self):
        sub = self.cfg["subscriptions"][0]
        rows = [
            ("Payroll", "Microsoft.Web/sites", "payroll-web", "finance", "Enabled"),
            (
                "Payroll",
                "Microsoft.Storage/storageAccounts",
                "payrolldocs",
                "finance",
                "Disabled",
            ),
            ("Payroll", "Microsoft.Sql/servers", "shared-sql", "", ""),
            ("Reporting", "Microsoft.Web/sites", "report-api", "finance", ""),
            (
                "Reporting",
                "Microsoft.Storage/storageAccounts",
                "reportarchive",
                "platform",
                "",
            ),
            ("Archive", "Microsoft.Storage/storageAccounts", "oldarchive", "", ""),
        ]
        keys = self.cfg["tag_keys"]
        for group, kind, name, team, network in rows:
            rid = f"/subscriptions/{sub}/resourceGroups/{group}/providers/{kind}/{name}"
            tags = {"workload": group, "costCentre": "operations"}
            if team:
                tags.update(
                    {
                        keys["owner"]: team,
                        keys["classification"]: "confidential",
                        keys["criticality"]: "high",
                    }
                )
            self.db.execute(
                "INSERT OR IGNORE INTO demo_tags VALUES(?,?)", (rid.lower(), dump(tags))
            )
            yield {
                "id": rid,
                "name": name,
                "type": kind,
                "resourceGroup": group,
                "subscriptionId": sub,
                "tags": self.tags(rid.lower()),
                "publicNetworkAccess": network,
            }

    def tags(self, rid):
        return json.loads(
            self.db.execute("SELECT tags FROM demo_tags WHERE id=?", (rid,)).fetchone()[
                0
            ]
        )

    def patch(self, rid, changes):
        self.db.execute(
            "UPDATE demo_tags SET tags=? WHERE id=?",
            (dump(merge(self.tags(rid), changes)), rid),
        )


def adapter(db, cfg):
    return Demo(db, cfg) if cfg["mode"] == "demo" else Azure(cfg)
