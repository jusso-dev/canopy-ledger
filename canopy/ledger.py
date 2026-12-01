import hashlib
import json
import secrets
from collections import Counter, defaultdict
from datetime import UTC, datetime, timedelta

from azure.core.exceptions import AzureError

from .cloud import checked_id, tag
from .db import audit, dump, now, transaction


class Conflict(ValueError):
    pass


def fingerprint(value):
    return hashlib.sha256(dump(value).encode()).hexdigest()


def version():
    return secrets.randbits(62)


def members(db, wid):
    return [
        dict(r)
        for r in db.execute(
            "SELECT * FROM resources WHERE workload=? ORDER BY id", (wid,)
        )
    ]


def signature(rows, cfg):
    keys = cfg["tag_keys"].values()
    return fingerprint(
        sorted(
            (r["id"], [tag(json.loads(r["tags"]), k) for k in keys], r["posture"])
            for r in rows
        )
    )


def scan(db, cfg, cloud):
    # Finish paging and validate every record before replacing the previous snapshot.
    baseline = db.execute("SELECT coalesce(max(seq),0) FROM audit").fetchone()[0]
    groups = defaultdict(list)
    seen = set()
    for r in cloud.inventory():
        rid = checked_id(r["id"], cfg["subscriptions"])
        sub = r["subscriptionId"].lower()
        if rid.split("/")[2] != sub or rid in seen:
            raise ValueError("Inconsistent resource identity in snapshot")
        seen.add(rid)
        tags = r.get("tags") or {}
        name = tag(tags, "workload") or r["resourceGroup"]
        wid = fingerprint([sub, name.casefold()])[:24]
        posture = r.get("publicNetworkAccess") or "Unknown"
        groups[wid].append(
            {
                "id": rid,
                "workload": wid,
                "name": r["name"],
                "kind": r["type"],
                "tags": dump(tags),
                "posture": posture,
                "label": name,
                "sub": sub,
            }
        )
    with transaction(db):
        if (
            db.execute("SELECT coalesce(max(seq),0) FROM audit").fetchone()[0]
            != baseline
        ):
            raise Conflict("Ledger changed during discovery. Retry the scan.")
        db.execute("DELETE FROM resources")
        for wid, rows in groups.items():
            sig = signature(rows, cfg)
            w = db.execute("SELECT * FROM workloads WHERE id=?", (wid,)).fetchone()
            if w is None:
                db.execute(
                    "INSERT INTO workloads(id,name,sub,revision,signature) VALUES(?,?,?,?,?)",
                    (wid, rows[0]["label"], rows[0]["sub"], version(), sig),
                )
            elif w["signature"] != sig:
                db.execute(
                    """UPDATE workloads SET revision=?,signature=?,confirmed=NULL,
                    reviewer=NULL WHERE id=?""",
                    (version(), sig, wid),
                )
                audit(
                    db,
                    "inventory",
                    "review-invalidated",
                    wid,
                    {"reason": "membership or evidence changed"},
                )
            db.executemany(
                """INSERT INTO resources VALUES(:id,:workload,:name,:kind,:tags,:posture)""",
                rows,
            )
        db.execute(
            "DELETE FROM workloads WHERE id NOT IN (SELECT workload FROM resources)"
        )
        db.execute("INSERT OR REPLACE INTO meta VALUES('last_scan',?)", (now(),))
        audit(
            db,
            "inventory",
            "scan",
            None,
            {"resources": len(seen), "workloads": len(groups)},
        )
    return len(seen)


def workload(db, cfg, wid):
    raw = db.execute("SELECT * FROM workloads WHERE id=?", (wid,)).fetchone()
    if raw is None:
        raise KeyError(wid)
    w = dict(raw)
    w["members"] = members(db, wid)
    w["exclusions"] = set(json.loads(w["exclusions"]))
    w["evidence"] = {}
    w["conflicts"] = []
    for field, key in cfg["tag_keys"].items():
        votes = Counter(
            tag(json.loads(r["tags"]), key)
            for r in w["members"]
            if r["id"] not in w["exclusions"]
        )
        votes.pop(None, None)
        allowed = cfg["teams"] if field == "owner" else cfg[field]
        w["evidence"][field] = dict(sorted(votes.items()))
        if len(votes) > 1 or any(v not in allowed for v in votes):
            w["conflicts"].append(field)
        suggestion = (
            next(iter(votes))
            if len(votes) == 1 and next(iter(votes)) in allowed
            else None
        )
        w["suggested_" + field] = suggestion
    w["assigned"] = w["team"] if w["team"] in cfg["teams"] else w["suggested_owner"]
    stale = w["confirmed"] and datetime.fromisoformat(w["confirmed"]) + timedelta(
        days=cfg["review_days"]
    ) <= datetime.now(UTC)
    if stale:
        w["status"] = "Review overdue"
    elif w["confirmed"]:
        w["status"] = "Confirmed"
    elif w["conflicts"]:
        w["status"] = "Conflicting answers"
    else:
        w["status"] = "No confirmed owner"
    return w


def decide(
    db,
    cfg,
    wid,
    actor,
    revision,
    action,
    team,
    classification=None,
    criticality=None,
    exclusions=(),
):
    with transaction(db):
        w = workload(db, cfg, wid)
        assigned = cfg["teams"].get(w["assigned"], {})
        ops = actor in cfg["operators"]
        if actor not in assigned.get("members", []) and not ops:
            raise PermissionError("Review belongs to another team")
        if w["revision"] != revision:
            raise Conflict("This review changed. Reload before responding.")
        if team not in cfg["teams"]:
            raise ValueError("Select a configured team")
        if action == "redirect":
            if team == w["assigned"]:
                raise ValueError("Select a different team")
            db.execute(
                """UPDATE workloads SET team=?,revision=?,confirmed=NULL,reviewer=NULL
                       WHERE id=?""",
                (team, version(), wid),
            )
            detail = {"from": w["assigned"], "to": team}
        elif action == "confirm":
            if team != w["assigned"] or actor not in cfg["teams"][team]["members"]:
                raise PermissionError("A member of the assigned team must confirm")
            if any(
                value != "unknown" and value not in cfg[field]
                for field, value in (
                    ("classification", classification),
                    ("criticality", criticality),
                )
            ):
                raise ValueError("Invalid classification or criticality")
            ids = {r["id"] for r in w["members"]}
            excluded = set(exclusions)
            if not excluded < ids:
                raise ValueError(
                    "Select at least one included resource and only listed resources"
                )
            db.execute(
                """UPDATE workloads SET team=?, classification=?,criticality=?,exclusions=?,
                       confirmed=?,reviewer=?,revision=? WHERE id=?""",
                (
                    team,
                    classification,
                    criticality,
                    dump(sorted(excluded)),
                    now(),
                    actor,
                    version(),
                    wid,
                ),
            )
            detail = {
                "team": team,
                "classification": classification,
                "criticality": criticality,
                "excluded": sorted(excluded),
            }
        else:
            raise ValueError("Unknown decision")
        audit(db, actor, action, wid, detail)


def governed(cfg, w):
    result = {cfg["tag_keys"]["owner"]: w["team"]}
    for field in ("classification", "criticality"):
        if w[field] in cfg[field]:
            result[cfg["tag_keys"][field]] = w[field]
    return result


def plan(db, cfg, cloud, wid, actor):
    if actor not in cfg["operators"]:
        raise PermissionError("Operations access required")
    with transaction(db):
        w = workload(db, cfg, wid)
        if w["status"] != "Confirmed":
            raise Conflict("A current team confirmation is required")
        entries = []
        for r in w["members"]:
            if r["id"] in w["exclusions"]:
                continue
            try:
                tags = cloud.tags(r["id"])
            except (AzureError, RuntimeError, OSError, ValueError, KeyError) as exc:
                entries.append({"id": r["id"], "unavailable": type(exc).__name__})
                continue
            changes = {
                k: [tag(tags, k), v]
                for k, v in governed(cfg, w).items()
                if tag(tags, k) != v
            }
            if changes:
                entries.append(
                    {
                        "id": r["id"],
                        "changes": changes,
                        "expected": {k: tag(tags, k) for k in governed(cfg, w)},
                    }
                )
        pid = secrets.token_hex(16)
        db.execute(
            "INSERT INTO plans VALUES(?,?,?,?,?)",
            (pid, wid, w["revision"], now(), dump(entries)),
        )
        return pid, entries


def apply(db, cfg, cloud, pid, actor):
    if actor not in cfg["operators"]:
        raise PermissionError("Operations access required")
    p = db.execute("SELECT * FROM plans WHERE id=?", (pid,)).fetchone()
    if not p:
        raise KeyError(pid)
    results = []
    for item in json.loads(p["entries"]):
        if "unavailable" in item:
            results.append((item["id"], "skipped: preview unavailable"))
            continue
        # Serialize each entry with reviews and inventory. A failed batch remains resumable.
        with transaction(db):
            w = workload(db, cfg, p["workload"])
            if (
                w["revision"] != p["revision"]
                or w["status"] != "Confirmed"
                or datetime.fromisoformat(p["created"]) + timedelta(minutes=15)
                <= datetime.now(UTC)
            ):
                raise Conflict(
                    "Preview expired or confirmation changed. Preview again."
                )
            rid, diff = item["id"], item["changes"]
            desired = governed(cfg, w)
            if set(desired) != set(item["expected"]) or any(
                desired.get(k) != pair[1] for k, pair in diff.items()
            ):
                raise Conflict("Governance configuration changed. Preview again.")
            try:
                live = cloud.tags(rid)
                if any(
                    tag(live, k) != v
                    for k, v in item["expected"].items()
                    if k not in diff
                ):
                    state = "drift: preview again"
                elif all(tag(live, k) == pair[1] for k, pair in diff.items()):
                    state = "already applied"
                elif any(tag(live, k) != pair[0] for k, pair in diff.items()):
                    state = "drift: preview again"
                else:
                    cloud.patch(rid, {k: pair[1] for k, pair in diff.items()})
                    live = cloud.tags(rid)
                    state = (
                        "applied"
                        if all(tag(live, k) == pair[1] for k, pair in diff.items())
                        else "unverified"
                    )
                if state in ("applied", "already applied"):
                    db.execute(
                        "UPDATE resources SET tags=? WHERE id=?", (dump(live), rid)
                    )
                    db.execute(
                        "UPDATE workloads SET signature=? WHERE id=?",
                        (signature(members(db, w["id"]), cfg), w["id"]),
                    )
            except (AzureError, RuntimeError, OSError, ValueError, KeyError) as exc:
                # Exception strings can contain sensitive request details.
                state = "failed: " + type(exc).__name__
            audit(
                db,
                actor,
                "apply",
                w["id"],
                {"resource": rid, "result": state, "keys": sorted(diff), "plan": pid},
            )
            results.append((rid, state))
    return results
