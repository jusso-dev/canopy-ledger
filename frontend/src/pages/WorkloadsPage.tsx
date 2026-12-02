import { useCallback, useEffect, useState, type FormEvent } from "react";
import { Link, useSearchParams } from "react-router-dom";
import { api, ApiError } from "../api/client";
import { ErrorBanner } from "../components/ErrorBanner";
import { StatusBadge } from "../components/StatusBadge";
import type { SessionInfo, WorkloadsListResponse } from "../types/canopy";

interface WorkloadsPageProps {
  session: SessionInfo;
}

const QUEUES = [
  "No confirmed owner",
  "Conflicting answers",
  "Review overdue",
  "Confirmed",
];

export function WorkloadsPage({ session }: WorkloadsPageProps) {
  const [searchParams, setSearchParams] = useSearchParams();
  const activeQuery = searchParams.get("q") ?? "";
  const activeQueue = searchParams.get("queue") ?? "";

  const [inputQuery, setInputQuery] = useState(activeQuery);
  const [data, setData] = useState<WorkloadsListResponse | null>(null);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const [busyOp, setBusyOp] = useState<"scan" | "notify" | null>(null);

  useEffect(() => {
    setInputQuery(activeQuery);
  }, [activeQuery]);

  const loadWorkloads = useCallback(async () => {
    setLoading(true);
    setError(null);
    try {
      const res = await api.listWorkloads(activeQuery, activeQueue);
      setData(res);
    } catch (err) {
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
    const next = new URLSearchParams();
    if (inputQuery.trim()) next.set("q", inputQuery.trim());
    if (activeQueue) next.set("queue", activeQueue);
    setSearchParams(next);
  }

  function handleQueueSelect(queue: string) {
    const next = new URLSearchParams();
    if (activeQuery) next.set("q", activeQuery);
    if (queue) next.set("queue", queue);
    setSearchParams(next);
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
      setError(err instanceof ApiError ? err.message : "Notification run failed");
    } finally {
      setBusyOp(null);
    }
  }

  const totalCount = data
    ? Object.values(data.counts).reduce((sum, val) => sum + val, 0)
    : 0;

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

      <form onSubmit={handleSearchSubmit}>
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
          {activeQuery && (
            <button
              type="button"
              className="secondary"
              onClick={() => {
                setInputQuery("");
                const next = new URLSearchParams();
                if (activeQueue) next.set("queue", activeQueue);
                setSearchParams(next);
              }}
            >
              Clear
            </button>
          )}
        </div>
      </form>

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

      <div className="table-wrap">
        <table>
          <thead>
            <tr>
              <th>Workload</th>
              <th>Support team</th>
              <th>Review</th>
              <th>Resources</th>
            </tr>
          </thead>
          <tbody>
            {loading && !data ? (
              <tr>
                <td colSpan={4}>Loading workloads...</td>
              </tr>
            ) : data && data.items.length > 0 ? (
              data.items.map((w) => {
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
                    <td>{w.members.length}</td>
                  </tr>
                );
              })
            ) : (
              <tr>
                <td colSpan={4}>No matching workloads.</td>
              </tr>
            )}
          </tbody>
        </table>
      </div>
    </>
  );
}
