import argparse

from .cloud import adapter
from .config import settings
from .db import connect, initialise
from .ledger import scan
from .notify import notify
from .web import create_app


def main():
    parser = argparse.ArgumentParser(description="Canopy Ledger operations")
    parser.add_argument("command", choices=["scan", "notify", "serve"])
    parser.add_argument("--port", type=int, default=8000)
    args = parser.parse_args()
    cfg = settings()
    initialise(cfg)
    if args.command == "serve":
        if cfg["mode"] != "demo":
            parser.error("Use the authenticated App Service deployment for Azure mode")
        create_app(cfg).run(host="127.0.0.1", port=args.port)
        return
    db = connect(cfg["db"])
    try:
        if args.command == "scan":
            print(f"{scan(db, cfg, adapter(db, cfg))} resources discovered")
        else:
            results = notify(db, cfg)
            for wid, state in results:
                print(wid, state)
            if any(state == "failed" for _, state in results):
                raise SystemExit(1)
    finally:
        db.close()
