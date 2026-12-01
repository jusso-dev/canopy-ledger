import json
import sqlite3
from contextlib import contextmanager
from datetime import UTC, datetime
from pathlib import Path


def now():
    return datetime.now(UTC).isoformat(timespec="seconds")


def dump(value):
    return json.dumps(value, sort_keys=True, separators=(",", ":"))


def connect(path):
    Path(path).parent.mkdir(parents=True, exist_ok=True)
    db = sqlite3.connect(path, timeout=30, isolation_level=None)
    db.row_factory = sqlite3.Row
    db.execute("PRAGMA foreign_keys=ON")
    return db


def initialise(cfg):
    db = connect(cfg["db"])
    try:
        db.executescript("""
        CREATE TABLE IF NOT EXISTS meta(key TEXT PRIMARY KEY, value TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS workloads(id TEXT PRIMARY KEY, name TEXT, sub TEXT, revision INTEGER,
          signature TEXT, team TEXT, classification TEXT, criticality TEXT,
          confirmed TEXT, reviewer TEXT, exclusions TEXT NOT NULL DEFAULT '[]');
        CREATE TABLE IF NOT EXISTS resources(id TEXT PRIMARY KEY, workload TEXT REFERENCES workloads(id),
          name TEXT, kind TEXT, tags TEXT, posture TEXT);
        CREATE INDEX IF NOT EXISTS resources_workload ON resources(workload);
        CREATE TABLE IF NOT EXISTS audit(seq INTEGER PRIMARY KEY, at TEXT, actor TEXT,
          event TEXT, workload TEXT, detail TEXT);
        CREATE TABLE IF NOT EXISTS deliveries(workload TEXT, cycle TEXT, at TEXT,
          PRIMARY KEY(workload,cycle));
        CREATE TABLE IF NOT EXISTS plans(id TEXT PRIMARY KEY, workload TEXT, revision INTEGER,
          created TEXT, entries TEXT);
        CREATE TABLE IF NOT EXISTS demo_tags(id TEXT PRIMARY KEY, tags TEXT);
        """)
        # Prevent a live process from opening a fixture database, or crossing tenants.
        realm = cfg["mode"] + ":" + cfg.get("tenant_id", "local")
        with transaction(db):
            db.execute("INSERT OR IGNORE INTO meta VALUES('realm',?)", (realm,))
            if (
                db.execute("SELECT value FROM meta WHERE key='realm'").fetchone()[0]
                != realm
            ):
                raise ValueError("Database belongs to another tenant or mode")
    finally:
        db.close()


@contextmanager
def transaction(db):
    db.execute("BEGIN IMMEDIATE")
    try:
        yield
        db.commit()
    except BaseException:
        db.rollback()
        raise


def audit(db, actor, event, workload, detail):
    db.execute(
        "INSERT INTO audit(at,actor,event,workload,detail) VALUES(?,?,?,?,?)",
        (now(), actor, event, workload, dump(detail)),
    )
