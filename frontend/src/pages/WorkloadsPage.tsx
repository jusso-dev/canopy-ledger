import { useCallback, useEffect, useMemo, useState, type FormEvent } from "react";
import { Link, useSearchParams } from "react-router-dom";
import { api, ApiError, notifyUnauthorized } from "../api/client";
import { ErrorBanner } from "../components/ErrorBanner";
import { RiskBadge } from "../components/RiskBadges";
import { StatusBadge } from "../components/StatusBadge";
import type { PreflightReport, SessionInfo, WorkloadsListResponse } from "../types/canopy";
import {
  downloadTextFile,
  workloadsToCsv,
  workloadsToJson,
} from "../utils/export";

interface WorkloadsPageProps {
  session: SessionInfo;
}

const QUEUES = [
  "No confirmed owner",
  "Conflicting answers",
  "Review overdue",
  "Confirmed",
];

const UNASSIGNED_TEAM_FILTER = "unassigned";
const SEARCH_DEBOUNCE_MS = 250;

export function WorkloadsPage({ session }: WorkloadsPageProps) {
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

  useEffect(() => {
    setInputQuery(activeQuery);
  }, [activeQuery]);

  const updateParams = useCallback(
    (
      patch: Partial<{ q: string; queue: string; sub: string; team: string }>,
      replace = false
    ) => {
      const next = new URLSearchParams();
      const nextQ = patch.q !== undefined ? patch.q : activeQuery;
      const nextQueue = patch.queue !== undefined ? patch.queue : activeQueue;
      const nextSub = patch.sub !== undefined ? patch.sub : activeSub;
      const nextTeam = patch.team !== undefined ? patch.team : activeTeam;

      if (nextQ) next.set("q", nextQ);
      if (nextQueue) next.set("queue", nextQueue);
      if (nextSub) next.set("sub", nextSub);
      if (nextTeam) next.set("team", nextTeam);
      setSearchParams(next, { replace });
    },
    [activeQuery, activeQueue, activeSub, activeTeam, setSearchParams]
  );

  useEffect(() => {
    const trimmed = inputQuery.trim();
    if (trimmed === activeQuery) return;
    const timer = window.setTimeout(() => {
      updateParams({ q: trimmed }, true);
    }, SEARCH_DEBOUNCE_MS);
    return () => window.clearTimeout(timer);
  }, [inputQuery, activeQuery, updateParams]);

  const loadWorkloads = useCallback(async () => {
    setLoading(true);
    setError(null);
    try {
      const res = await api.listWorkloads(activeQuery, activeQueue);
      setData(res);
    } catch (err) {
      if (err instanceof ApiError && err.isUnauthorized) {
        notifyUnauthorized();
      }
      setError(err instanceof ApiError ? err.message : "Failed to load workloads");
    } finally {
      setLoading(false);
    }
  }, [activeQuery, activeQueue]);

  useEffect(() => {
    void loadWorkloads();
  }, [loadWorkloads, session.actor]);

  function handleSearchSubmit(e: FormEvent) {
    e.preventDefault();
    updateParams({ q: inputQuery.trim() });
  }

  function handleClearSearch() {
    setInputQuery("");
    updateParams({ q: "" });
  }

  function handleQueueSelect(queue: string) {
    updateParams({ queue });
  }

  function handleResetFacets() {
    updateParams({ sub: "", team: "" });
  }

  async function handleRunScan() {
    setBusyOp("scan");
    setError(null);
    setNotice(null);
    try {
      const res = await api.runScan();
      setNotice(`Scan complete: ${res.resourcesDiscovered} resource(s) discovered.`);
      await loadWorkloads();
    } catch (err) {
      if (err instanceof ApiError && err.isUnauthorized) {
        notifyUnauthorized();
      }
      setError(err instanceof ApiError ? err.message : "Scan failed");
    } finally {
      setBusyOp(null);
    }
  }

  async function handleRunNotify() {
    setBusyOp("notify");
    setError(null);
    setNotice(null);
    try {
      const res = await api.runNotify();
      if (res.results.length === 0) {
        setNotice("No new review cards needed for the current review cycle.");
      } else {
        setNotice(
          `Processed ${res.results.length} review card(s): ${res.results
            .map((r) => r.state)
            .join(", ")}.`
        );
      }
    } catch (err) {
      if (err instanceof ApiError && err.isUnauthorized) {
        notifyUnauthorized();
      }
      setError(err instanceof ApiError ? err.message : "Notification run failed");
    } finally {
      setBusyOp(null);
    }
  }

  async function handleRunPreflight() {
    setBusyOp("preflight");
    setError(null);
    try {
      const report = await api.getPreflight();
      setPreflight(report);
    } catch (err) {
      if (err instanceof ApiError && err.isUnauthorized) {
        notifyUnauthorized();
      }
      setError(err instanceof ApiError ? err.message : "Preflight diagnostics failed");
    } finally {
      setBusyOp(null);
    }
  }

  const subscriptions = useMemo(() => {
    const subs = new Set<string>();
    for (const item of data?.items ?? []) {
      if (item.sub) subs.add(item.sub);
    }
    if (activeSub) subs.add(activeSub);
    return Array.from(subs).sort((a, b) => a.localeCompare(b));
  }, [data, activeSub]);

  const filteredItems = useMemo(() => {
    if (!data) return [];
    return data.items.filter((w) => {
      if (activeSub && w.sub !== activeSub) return false;
      if (activeTeam) {
        const isUnassigned = !w.assigned || !session.config.teams[w.assigned];
        if (activeTeam === UNASSIGNED_TEAM_FILTER) {
          if (!isUnassigned) return false;
        } else if (w.assigned !== activeTeam) {
          return false;
        }
      }
      return true;
    });
  }, [data, activeSub, activeTeam, session.config.teams]);

  function handleExportCsv() {
    const stamp = new Date().toISOString().slice(0, 10);
    const csv = workloadsToCsv(filteredItems, session.config);
    downloadTextFile(csv, `canopy-workloads-${stamp}.csv`, "text/csv;charset=utf-8");
  }

  function handleExportJson() {
    const stamp = new Date().toISOString().slice(0, 10);
    const json = workloadsToJson(filteredItems, session.config);
    downloadTextFile(
      json,
      `canopy-workloads-${stamp}.json`,
      "application/json;charset=utf-8"
    );
  }

  const totalCount = data
    ? Object.values(data.counts).reduce((sum, val) => sum + val, 0)
    : 0;

  const hasActiveFacets = Boolean(activeSub || activeTeam);

  return (
    <>
      <div className="page-header">
        <div>
          <h1>Workload register</h1>
          {data?.lastScan && (
            <p className="meta-note">Last inventory scan (UTC): {data.lastScan}</p>
          )}
        </div>
        {session.isOperator && (
          <div className="ops-actions">
            <button
              type="button"
              className="secondary"
              disabled={busyOp !== null}
              onClick={handleRunScan}
            >
              {busyOp === "scan" ? "Scanning..." : "Run scan"}
            </button>
            <button
              type="button"
              className="secondary"
              disabled={busyOp !== null}
              onClick={handleRunNotify}
            >
              {busyOp === "notify" ? "Notifying..." : "Send review cards"}
            </button>
            <button
              type="button"
              className="secondary"
              disabled={busyOp !== null}
              onClick={handleRunPreflight}
            >
              {busyOp === "preflight" ? "Checking..." : "Preflight check"}
            </button>
          </div>
        )}
      </div>

      <ErrorBanner message={error} onDismiss={() => setError(null)} />
      {notice && (
        <div className="banner banner-info" role="status">
          <span>{notice}</span>
          <button type="button" className="secondary" onClick={() => setNotice(null)}>
            Dismiss
          </button>
        </div>
      )}

      {preflight && (
        <section aria-label="Preflight diagnostics">
          <div className="page-header" style={{ marginBottom: "0.75rem" }}>
            <div>
              <h2>Preflight diagnostics</h2>
              <p className="meta-note">
                Overall status: <strong>{preflight.status}</strong> · Mode: {preflight.mode} · Checked (UTC):{" "}
                {preflight.checkedAt}
              </p>
            </div>
            <button type="button" className="secondary" onClick={() => setPreflight(null)}>
              Close
            </button>
          </div>
          <div className="table-wrap">
            <table>
              <thead>
                <tr>
                  <th>Check</th>
                  <th>Status</th>
                  <th>Summary</th>
                </tr>
              </thead>
              <tbody>
                {preflight.checks.map((check) => (
                  <tr key={check.name}>
                    <td>{check.name}</td>
                    <td>
                      <StatusBadge status={check.status} />
                    </td>
                    <td>{check.message}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        </section>
      )}

      <div className="filter-toolbar">
        <form className="search-form" onSubmit={handleSearchSubmit}>
          <label htmlFor="q">Find a workload, resource or team</label>
          <div className="search-row">
            <input
              id="q"
              name="q"
              type="search"
              value={inputQuery}
              onChange={(e) => setInputQuery(e.target.value)}
              placeholder="Resource name or Azure ID"
            />
            <button type="submit">Search</button>
            {(inputQuery || activeQuery) && (
              <button
                type="button"
                className="secondary"
                onClick={handleClearSearch}
              >
                Clear
              </button>
            )}
          </div>
        </form>

        <div className="facet-controls">
          <div className="facet-field">
            <label htmlFor="sub-filter">Subscription</label>
            <select
              id="sub-filter"
              name="sub"
              value={activeSub}
              onChange={(e) => updateParams({ sub: e.target.value })}
            >
              <option value="">All subscriptions</option>
              {subscriptions.map((sub) => (
                <option key={sub} value={sub}>
                  {sub}
                </option>
              ))}
            </select>
          </div>

          <div className="facet-field">
            <label htmlFor="team-filter">Support team</label>
            <select
              id="team-filter"
              name="team"
              value={activeTeam}
              onChange={(e) => updateParams({ team: e.target.value })}
            >
              <option value="">All teams</option>
              {Object.entries(session.config.teams).map(([key, team]) => (
                <option key={key} value={key}>
                  {team.name}
                </option>
              ))}
              <option value={UNASSIGNED_TEAM_FILTER}>Unassigned</option>
            </select>
          </div>

          {hasActiveFacets && (
            <button
              type="button"
              className="secondary facet-reset"
              onClick={handleResetFacets}
            >
              Reset filters
            </button>
          )}

          {session.isOperator && (
            <div className="export-actions">
              <button
                type="button"
                className="secondary"
                disabled={filteredItems.length === 0}
                onClick={handleExportCsv}
              >
                Export CSV
              </button>
              <button
                type="button"
                className="secondary"
                disabled={filteredItems.length === 0}
                onClick={handleExportJson}
              >
                Export JSON
              </button>
            </div>
          )}
        </div>
      </div>

      <nav className="queues" aria-label="Review queues">
        <button
          type="button"
          aria-pressed={activeQueue === ""}
          onClick={() => handleQueueSelect("")}
        >
          All <b>{totalCount}</b>
        </button>
        {QUEUES.map((label) => (
          <button
            key={label}
            type="button"
            aria-pressed={activeQueue === label}
            onClick={() => handleQueueSelect(label)}
          >
            {label} <b>{data?.counts[label] ?? 0}</b>
          </button>
        ))}
      </nav>

      {data && hasActiveFacets && (
        <p className="meta-note filter-summary" role="status">
          Showing {filteredItems.length} of {data.items.length} workload(s)
        </p>
      )}

      <div className="table-wrap">
        <table>
          <thead>
            <tr>
              <th>Workload</th>
              <th>Support team</th>
              <th>Review</th>
              <th>Threat risk</th>
              <th>Resources</th>
            </tr>
          </thead>
          <tbody>
            {loading && !data ? (
              <tr>
                <td colSpan={5}>Loading workloads...</td>
              </tr>
            ) : data && filteredItems.length > 0 ? (
              filteredItems.map((w) => {
                const teamName =
                  w.assigned && session.config.teams[w.assigned]
                    ? session.config.teams[w.assigned].name
                    : "Unassigned";
                return (
                  <tr key={w.id}>
                    <td>
                      <Link to={`/w/${w.id}`}>{w.name}</Link>
                      <small>{w.sub}</small>
                      {w.matches.map((r) => (
                        <small key={r.id}>
                          {r.name}
                          {w.exclusions.includes(r.id)
                            ? " · Excluded from this ownership confirmation"
                            : ""}
                        </small>
                      ))}
                    </td>
                    <td>{teamName}</td>
                    <td>
                      <StatusBadge status={w.status} />
                    </td>
                    <td>
                      {w.risk ? (
                        <RiskBadge level={w.risk.level} title={w.risk.reasons.join("\n") || undefined} />
                      ) : (
                        <span className="muted">No compute</span>
                      )}
                    </td>
                    <td>{w.members.length}</td>
                  </tr>
                );
              })
            ) : (
              <tr>
                <td colSpan={5}>No matching workloads.</td>
              </tr>
            )}
          </tbody>
        </table>
      </div>
    </>
  );
}
