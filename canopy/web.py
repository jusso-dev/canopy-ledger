import base64
import binascii
import hmac
import json
import secrets
from urllib.parse import urlsplit

from azure.core.exceptions import AzureError
from flask import Flask, abort, g, redirect, render_template, request, session, url_for
from requests import RequestException

from .cloud import adapter
from .config import settings
from .db import connect, initialise
from .ledger import Conflict, apply, decide, plan, workload


def create_app(config=None):
    app = Flask(__name__)
    cfg = config or settings()
    initialise(cfg)
    db = connect(cfg["db"])
    try:
        db.execute(
            "INSERT OR IGNORE INTO meta VALUES('session_key',?)",
            (secrets.token_hex(32),),
        )
        app.secret_key = db.execute(
            "SELECT value FROM meta WHERE key='session_key'"
        ).fetchone()[0]
    finally:
        db.close()
    app.config.update(
        MAX_CONTENT_LENGTH=1024 * 1024,
        SESSION_COOKIE_SAMESITE="Lax",
        SESSION_COOKIE_SECURE=cfg["mode"] == "azure",
        SESSION_COOKIE_HTTPONLY=True,
    )

    @app.before_request
    def identify():
        if cfg["mode"] == "demo":
            if urlsplit(request.url_root).hostname not in {
                "localhost",
                "127.0.0.1",
                "::1",
            } or request.remote_addr not in {"127.0.0.1", "::1"}:
                abort(403)
            actor = session.get("actor", cfg["operators"][0])
        else:
            # Only supported behind tenant-locked Azure App Service Authentication.
            try:
                raw = base64.b64decode(
                    request.headers.get("X-MS-CLIENT-PRINCIPAL", ""), validate=True
                )
                principal = json.loads(raw)
                claims = {c["typ"]: c["val"] for c in principal["claims"]}
                tenant = claims.get("tid") or claims.get(
                    "http://schemas.microsoft.com/identity/claims/tenantid"
                )
                actor = claims.get("oid") or claims.get(
                    "http://schemas.microsoft.com/identity/claims/objectidentifier"
                )
                if (
                    principal["auth_typ"] != "aad"
                    or tenant != cfg["tenant_id"]
                    or not actor
                ):
                    abort(403)
            except (ValueError, TypeError, KeyError, binascii.Error):
                abort(401)
        g.actor = actor
        g.ops = actor in cfg["operators"]
        g.teams = {k for k, t in cfg["teams"].items() if actor in t["members"]}
        if not g.ops and not g.teams:
            abort(403)
        g.db = connect(cfg["db"])
        if "csrf" not in session:
            session["csrf"] = secrets.token_hex(24)
        if request.method == "POST" and not hmac.compare_digest(
            session["csrf"], request.form.get("csrf", "")
        ):
            abort(403)

    @app.teardown_request
    def close(_error):
        if "db" in g:
            g.db.close()

    @app.after_request
    def secure(response):
        response.headers["Cache-Control"] = "no-store"
        response.headers["Referrer-Policy"] = "no-referrer"
        response.headers["Content-Security-Policy"] = (
            "default-src 'self'; frame-ancestors 'none'; form-action 'self'; base-uri 'none'"
        )
        return response

    @app.context_processor
    def context():
        return {"cfg": cfg}

    @app.errorhandler(AzureError)
    @app.errorhandler(RequestException)
    @app.errorhandler(RuntimeError)
    def upstream(_exc):
        return render_template(
            "error.html",
            message="Azure could not complete the request. Check the managed identity, scope and service availability.",
        ), 502

    @app.errorhandler(Conflict)
    def stale(exc):
        return render_template("error.html", message=str(exc)), 409

    @app.errorhandler(ValueError)
    def bad(exc):
        return render_template("error.html", message=str(exc)), 400

    @app.errorhandler(PermissionError)
    def denied(_exc):
        abort_response = render_template(
            "error.html", message="This action requires another role."
        )
        return abort_response, 403

    def view(wid):
        try:
            w = workload(g.db, cfg, wid)
        except KeyError:
            abort(404)
        if not g.ops and w["assigned"] not in g.teams:
            abort(404)
        return w

    @app.get("/")
    def index():
        q = request.args.get("q", "").strip().casefold()
        state = request.args.get("queue", "")
        items = []
        for row in g.db.execute("SELECT id FROM workloads ORDER BY name"):
            w = workload(g.db, cfg, row["id"])
            if not g.ops and w["assigned"] not in g.teams:
                continue
            if q and not any(
                q in s.casefold()
                for s in [
                    w["name"],
                    w["assigned"] or "",
                    *[r["id"] for r in w["members"]],
                ]
            ):
                continue
            w["matches"] = [r for r in w["members"] if q and q in r["id"].casefold()]
            items.append(w)
        queues = [
            "No confirmed owner",
            "Conflicting answers",
            "Review overdue",
            "Confirmed",
        ]
        counts = {label: sum(w["status"] == label for w in items) for label in queues}
        return render_template(
            "index.html",
            items=[w for w in items if not state or w["status"] == state],
            q=q,
            queue=state,
            counts=counts,
        )

    @app.post("/demo/actor")
    def demo_actor():
        if cfg["mode"] != "demo":
            abort(404)
        actor = request.form.get("actor", "")
        available = cfg["operators"] + [
            p for t in cfg["teams"].values() for p in t["members"]
        ]
        if actor not in available:
            abort(400)
        session.clear()
        session["actor"] = actor
        return redirect(url_for("index"), 303)

    @app.get("/w/<wid>")
    def detail(wid):
        return render_template("workload.html", w=view(wid))

    @app.post("/w/<wid>/review")
    def review(wid):
        w = view(wid)
        action = request.form["action"]
        team = request.form.get("team") if action == "redirect" else w["assigned"]
        decide(
            g.db,
            cfg,
            wid,
            g.actor,
            int(request.form["revision"]),
            action,
            team,
            request.form.get("classification"),
            request.form.get("criticality"),
            request.form.getlist("exclude"),
        )
        return redirect(
            url_for("index") if action == "redirect" else url_for("detail", wid=wid),
            303,
        )

    @app.post("/w/<wid>/preview")
    def preview(wid):
        if not g.ops:
            abort(403)
        w = view(wid)
        pid, entries = plan(g.db, cfg, adapter(g.db, cfg), wid, g.actor)
        return render_template("plan.html", w=w, pid=pid, entries=entries, results=None)

    @app.post("/plans/<pid>/apply")
    def write(pid):
        if not g.ops:
            abort(403)
        p = g.db.execute("SELECT workload FROM plans WHERE id=?", (pid,)).fetchone()
        if not p:
            abort(404)
        w = view(p["workload"])
        results = apply(g.db, cfg, adapter(g.db, cfg), pid, g.actor)
        return render_template("plan.html", w=w, results=results)

    @app.get("/audit")
    def history():
        if not g.ops:
            abort(403)
        before = request.args.get("before", 2**63 - 1, type=int)
        rows = g.db.execute(
            "SELECT * FROM audit WHERE seq<? ORDER BY seq DESC LIMIT 100", (before,)
        ).fetchall()
        return render_template("audit.html", rows=rows)

    return app
