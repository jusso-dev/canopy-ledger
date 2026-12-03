import { useEffect, useState } from "react";
import { api, handleApiError } from "../api/client";
import { ErrorBanner } from "../components/ErrorBanner";
import type { AuditEntry, SessionInfo } from "../types/canopy";

export function AuditHistoryPage({ session }: { session: SessionInfo }) {
  const [rows, setRows] = useState<AuditEntry[]>([]);
  const [hasMore, setHasMore] = useState(false);
  const [nextBefore, setNextBefore] = useState<number | null>(null);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    let active = true;
    (async () => {
      setLoading(true); setError(null);
      try {
        const res = await api.getAudit();
        if (active) { setRows(res.rows); setHasMore(res.hasMore); setNextBefore(res.nextBefore); }
      } catch (err) { if (active) setError(handleApiError(err, "Failed to load audit history")); }
      finally { if (active) setLoading(false); }
    })();
    return () => { active = false; };
  }, [session.actor]);

  async function loadOlder() {
    if (nextBefore === null) return;
    setLoading(true); setError(null);
    try {
      const res = await api.getAudit(nextBefore);
      setRows((prev) => [...prev, ...res.rows]); setHasMore(res.hasMore); setNextBefore(res.nextBefore);
    } catch (err) { setError(handleApiError(err, "Failed to load older events")); }
    finally { setLoading(false); }
  }

  return (
    <>
      <h1>Audit history</h1>
      <ErrorBanner message={error} onDismiss={() => setError(null)} />
      <div className="table-wrap">
        <table>
          <thead><tr><th>Time (UTC)</th><th>Actor</th><th>Event</th><th>Workload and detail</th></tr></thead>
          <tbody>
            {loading && rows.length === 0 ? <tr><td colSpan={4}>Loading audit history...</td></tr>
              : rows.length > 0 ? rows.map((row) => (
                <tr key={row.seq}>
                  <td>{row.at}</td><td>{row.actor}</td><td>{row.event}</td>
                  <td className="rid">{row.workload || "Inventory"}<small>{row.detail}</small></td>
                </tr>
              )) : <tr><td colSpan={4}>No audit entries recorded yet.</td></tr>}
          </tbody>
        </table>
      </div>
      {hasMore && (
        <div className="button-row"><button type="button" className="secondary" disabled={loading} onClick={loadOlder}>Older events</button></div>
      )}
    </>
  );
}
