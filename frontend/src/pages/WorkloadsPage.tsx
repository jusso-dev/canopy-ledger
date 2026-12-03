import { useCallback, useEffect, useMemo, useState, type FormEvent } from "react";
import { Link, useSearchParams } from "react-router-dom";
import { api, handleApiError } from "../api/client";
import { ErrorBanner } from "../components/ErrorBanner";
import { RiskBadge } from "../components/RiskBadges";
import { StatusBadge } from "../components/StatusBadge";
import type { PreflightReport, SessionInfo, WorkloadsListResponse } from "../types/canopy";
import { downloadTextFile, workloadsToCsv, workloadsToJson } from "../utils/export";

const QUEUES = ["No confirmed owner", "Conflicting answers", "Review overdue", "Confirmed"];
const UNASSIGNED = "unassigned";

export function WorkloadsPage({ session }: { session: SessionInfo }) {
  const [searchParams, setSearchParams] = useSearchParams();
  const activeQuery = searchParams.get("q") ?? "";
  const activeQueue = searchParams.get("queue") ?? "";
  const activeSub = searchParams.get("sub") ?? "";
  const activeTeam = searchParams.get("team") ?? "";

  const [inputQuery, setInputQuery] = useState(activeQuery);
  const [data, setData] = useState<WorkloadsListResponse | null>(null);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const [busyOp, setBusyOp] = useState<"scan" | "notify" | "preflight" | null>(null);
  const [preflight, setPreflight] = useState<PreflightReport | null>(null);

  useEffect(() => { setInputQuery(activeQuery); }, [activeQuery]);

  const updateParams = useCallback(
    (patch: Partial<{ q: string; queue: string; sub: string; team: string }>, replace = false) => {
      const next = new URLSearchParams();
      const vals = { q: patch.q ?? activeQuery, queue: patch.queue ?? activeQueue, sub: patch.sub ?? activeSub, team: patch.team ?? activeTeam };
      for (const [k, v] of Object.entries(vals)) if (v) next.set(k, v);
      setSearchParams(next, { replace });
    },
    [activeQuery, activeQueue, activeSub, activeTeam, setSearchParams]
  );

  useEffect(() => {
    const trimmed = inputQuery.trim();
    if (trimmed === activeQuery) return;
    const t = window.setTimeout(() => updateParams({ q: trimmed }, true), 250);
    return () => window.clearTimeout(t);
  }, [inputQuery, activeQuery, updateParams]);

  const loadWorkloads = useCallback(async () => {
    setLoading(true); setError(null);
    try { setData(await api.listWorkloads(activeQuery, activeQueue)); }
    catch (err) { setError(handleApiError(err, "Failed to load workloads")); }
    finally { setLoading(false); }
  }, [activeQuery, activeQueue]);

  useEffect(() => { void loadWorkloads(); }, [loadWorkloads, session.actor]);

  async function runOp(op: "scan" | "notify" | "preflight", fn: () => Promise<void>, fallback: string) {
    setBusyOp(op); setError(null); if (op !== "preflight") setNotice(null);
    try { await fn(); }
    catch (err) { setError(handleApiError(err, fallback)); }
    finally { setBusyOp(null); }
  }

  const subscriptions = useMemo(() => {
    const s = new Set<string>(activeSub ? [activeSub] : []);
    for (const item of data?.items ?? []) if (item.sub) s.add(item.sub);
    return Array.from(s).sort((a, b) => a.localeCompare(b));
  }, [data, activeSub]);

  const filteredItems = useMemo(() => (data?.items ?? []).filter((w) => {
    if (activeSub && w.sub !== activeSub) return false;
    if (!activeTeam) return true;
    const isUnassigned = !w.assigned || !session.config.teams[w.assigned];
    return activeTeam === UNASSIGNED ? isUnassigned : w.assigned === activeTeam;
  }), [data, activeSub, activeTeam, session.config.teams]);

  const exportFile = (kind: "csv" | "json") => {
    const stamp = new Date().toISOString().slice(0, 10);
    downloadTextFile(
      kind === "csv" ? workloadsToCsv(filteredItems, session.config) : workloadsToJson(filteredItems, session.config),
      `canopy-workloads-${stamp}.${kind}`,
      kind === "csv" ? "text/csv;charset=utf-8" : "application/json;charset=utf-8"
    );
  };

  const totalCount = data ? Object.values(data.counts).reduce((s, v) => s + v, 0) : 0;
  const hasActiveFacets = Boolean(activeSub || activeTeam);

  return (
    <>
      <div className="page-header">
        <div>
          <h1>Workload register</h1>
          {data?.lastScan && <p className="meta-note">Last inventory scan (UTC): {data.lastScan}</p>}
        </div>
        {session.isOperator && (
          <div className="ops-actions">
            <button type="button" className="secondary" disabled={busyOp !== null} onClick={() => runOp("scan", async () => {
              const res = await api.runScan();
              setNotice(`Scan complete: ${res.resourcesDiscovered} resource(s) discovered.`);
              await loadWorkloads();
            }, "Scan failed")}>{busyOp === "scan" ? "Scanning..." : "Run scan"}</button>
            <button type="button" className="secondary" disabled={busyOp !== null} onClick={() => runOp("notify", async () => {
              const res = await api.runNotify();
              setNotice(res.results.length === 0
                ? "No new review cards needed for the current review cycle."
                : `Processed ${res.results.length} review card(s): ${res.results.map((r) => r.state).join(", ")}.`);
            }, "Notification run failed")}>{busyOp === "notify" ? "Notifying..." : "Send review cards"}</button>
            <button type="button" className="secondary" disabled={busyOp !== null} onClick={() => runOp("preflight", async () => {
              setPreflight(await api.getPreflight());
            }, "Preflight diagnostics failed")}>{busyOp === "preflight" ? "Checking..." : "Preflight check"}</button>
          </div>
        )}
      </div>

      <ErrorBanner message={error} onDismiss={() => setError(null)} />
      {notice && (
        <div className="banner banner-info" role="status">
          <span>{notice}</span>
          <button type="button" className="secondary" onClick={() => setNotice(null)}>Dismiss</button>
        </div>
      )}

      {preflight && (
        <section aria-label="Preflight diagnostics">
          <div className="page-header" style={{ marginBottom: "0.75rem" }}>
            <div>
              <h2>Preflight diagnostics</h2>
              <p className="meta-note">Overall status: <strong>{preflight.status}</strong> · Mode: {preflight.mode} · Checked (UTC): {preflight.checkedAt}</p>
            </div>
            <button type="button" className="secondary" onClick={() => setPreflight(null)}>Close</button>
          </div>
          <div className="table-wrap">
            <table>
              <thead><tr><th>Check</th><th>Status</th><th>Summary</th></tr></thead>
              <tbody>
                {preflight.checks.map((c) => (
                  <tr key={c.name}><td>{c.name}</td><td><StatusBadge status={c.status} /></td><td>{c.message}</td></tr>
                ))}
              </tbody>
            </table>
          </div>
        </section>
      )}

      <div className="filter-toolbar">
        <form className="search-form" onSubmit={(e: FormEvent) => { e.preventDefault(); updateParams({ q: inputQuery.trim() }); }}>
          <label htmlFor="q">Find a workload, resource or team</label>
          <div className="search-row">
            <input id="q" name="q" type="search" value={inputQuery} onChange={(e) => setInputQuery(e.target.value)} placeholder="Resource name or Azure ID" />
            <button type="submit">Search</button>
            {(inputQuery || activeQuery) && (
              <button type="button" className="secondary" onClick={() => { setInputQuery(""); updateParams({ q: "" }); }}>Clear</button>
            )}
          </div>
        </form>

        <div className="facet-controls">
          <div className="facet-field">
            <label htmlFor="sub-filter">Subscription</label>
            <select id="sub-filter" name="sub" value={activeSub} onChange={(e) => updateParams({ sub: e.target.value })}>
              <option value="">All subscriptions</option>
              {subscriptions.map((sub) => <option key={sub} value={sub}>{sub}</option>)}
            </select>
          </div>
          <div className="facet-field">
            <label htmlFor="team-filter">Support team</label>
            <select id="team-filter" name="team" value={activeTeam} onChange={(e) => updateParams({ team: e.target.value })}>
              <option value="">All teams</option>
              {Object.entries(session.config.teams).map(([key, t]) => <option key={key} value={key}>{t.name}</option>)}
              <option value={UNASSIGNED}>Unassigned</option>
            </select>
          </div>
          {hasActiveFacets && <button type="button" className="secondary facet-reset" onClick={() => updateParams({ sub: "", team: "" })}>Reset filters</button>}
          {session.isOperator && (
            <div className="export-actions">
              <button type="button" className="secondary" disabled={filteredItems.length === 0} onClick={() => exportFile("csv")}>Export CSV</button>
              <button type="button" className="secondary" disabled={filteredItems.length === 0} onClick={() => exportFile("json")}>Export JSON</button>
            </div>
          )}
        </div>
      </div>

      <nav className="queues" aria-label="Review queues">
        <button type="button" aria-pressed={activeQueue === ""} onClick={() => updateParams({ queue: "" })}>All <b>{totalCount}</b></button>
        {QUEUES.map((label) => (
          <button key={label} type="button" aria-pressed={activeQueue === label} onClick={() => updateParams({ queue: label })}>
            {label} <b>{data?.counts[label] ?? 0}</b>
          </button>
        ))}
      </nav>

      {data && hasActiveFacets && (
        <p className="meta-note filter-summary" role="status">Showing {filteredItems.length} of {data.items.length} workload(s)</p>
      )}

      <div className="table-wrap">
        <table>
          <thead><tr><th>Workload</th><th>Support team</th><th>Review</th><th>Threat risk</th><th>Resources</th></tr></thead>
          <tbody>
            {loading && !data ? (
              <tr><td colSpan={5}>Loading workloads...</td></tr>
            ) : data && filteredItems.length > 0 ? (
              filteredItems.map((w) => (
                <tr key={w.id}>
                  <td>
                    <Link to={`/w/${w.id}`}>{w.name}</Link>
                    <small>{w.sub}</small>
                    {w.matches.map((r) => (
                      <small key={r.id}>{r.name}{w.exclusions.includes(r.id) ? " · Excluded from this ownership confirmation" : ""}</small>
                    ))}
                  </td>
                  <td>{w.assigned && session.config.teams[w.assigned] ? session.config.teams[w.assigned].name : "Unassigned"}</td>
                  <td><StatusBadge status={w.status} /></td>
                  <td>{w.risk ? <RiskBadge level={w.risk.level} title={w.risk.reasons.join("\n") || undefined} /> : <span className="muted">No compute</span>}</td>
                  <td>{w.members.length}</td>
                </tr>
              ))
            ) : (
              <tr><td colSpan={5}>No matching workloads.</td></tr>
            )}
          </tbody>
        </table>
      </div>
    </>
  );
}
