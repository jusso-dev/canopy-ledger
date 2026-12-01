import os
from urllib.parse import urlsplit

import requests

from .db import audit, now, transaction
from .ledger import workload


def send_card(cfg, team, payload):
    url = os.environ.get(cfg["teams"][team]["workflow_env"], "")
    if urlsplit(url).scheme != "https" or not urlsplit(url).hostname:
        raise ValueError("Configure an HTTPS Teams Workflow URL for this team")
    res = requests.post(url, json=payload, timeout=(5, 15), allow_redirects=False)
    if not 200 <= res.status_code < 300:
        raise RuntimeError(f"Teams returned HTTP {res.status_code}")


def notify(db, cfg, deliver=send_card):
    base = cfg.get("public_url", "").rstrip("/")
    if cfg["mode"] == "azure" and (
        urlsplit(base).scheme != "https" or not urlsplit(base).hostname
    ):
        raise ValueError("Set public_url to the authenticated HTTPS site")
    results = []
    for row in db.execute("SELECT id FROM workloads ORDER BY name").fetchall():
        with transaction(db):
            w = workload(db, cfg, row["id"])
            team = w["assigned"]
            if w["status"] == "Confirmed" or not team:
                continue
            cycle = f"{w['revision']}:{team}:{w['status']}"
            if db.execute(
                "SELECT 1 FROM deliveries WHERE workload=? AND cycle=?",
                (w["id"], cycle),
            ).fetchone():
                continue
            card = {
                "type": "AdaptiveCard",
                "version": "1.4",
                "body": [
                    {
                        "type": "TextBlock",
                        "text": "Does your team look after " + w["name"] + "?",
                        "weight": "Bolder",
                        "wrap": True,
                    },
                    {
                        "type": "FactSet",
                        "facts": [
                            {"title": "Team", "value": cfg["teams"][team]["name"]},
                            {"title": "Resources", "value": str(len(w["members"]))},
                            {
                                "title": "Owner evidence",
                                "value": str(w["evidence"]["owner"]),
                            },
                            {
                                "title": "Data",
                                "value": cfg["classification"].get(
                                    w["classification"]
                                    or w["suggested_classification"],
                                    "Unknown",
                                ),
                            },
                            {
                                "title": "Outage impact",
                                "value": cfg["criticality"].get(
                                    w["criticality"] or w["suggested_criticality"],
                                    "Unknown",
                                ),
                            },
                        ],
                    },
                ],
                "actions": [
                    {
                        "type": "Action.OpenUrl",
                        "title": "Review workload",
                        "url": (base or "http://localhost:8000") + "/w/" + w["id"],
                    }
                ],
            }
            payload = {
                "type": "message",
                "attachments": [
                    {
                        "contentType": "application/vnd.microsoft.card.adaptive",
                        "contentUrl": None,
                        "content": card,
                    }
                ],
            }
            try:
                if cfg["mode"] == "azure" or deliver is not send_card:
                    deliver(cfg, team, payload)
            except (ValueError, OSError, RuntimeError) as exc:
                audit(
                    db,
                    "scheduler",
                    "notification-failed",
                    w["id"],
                    {"team": team, "reason": type(exc).__name__},
                )
                results.append((w["id"], "failed"))
                continue
            stamp = now()
            db.execute("INSERT INTO deliveries VALUES(?,?,?)", (w["id"], cycle, stamp))
            state = "demo-card" if cfg["mode"] == "demo" else "workflow-accepted"
            audit(db, "scheduler", state, w["id"], {"team": team})
            results.append((w["id"], state))
    return results
