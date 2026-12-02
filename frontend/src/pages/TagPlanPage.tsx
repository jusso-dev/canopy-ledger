import { useEffect, useState } from "react";
import { Link, useParams } from "react-router-dom";
import { api, ApiError, notifyUnauthorized } from "../api/client";
import { ErrorBanner } from "../components/ErrorBanner";
import { StatusBadge } from "../components/StatusBadge";
import type { ApplyPlanResponse, PlanPreviewResponse, SessionInfo } from "../types/canopy";

interface TagPlanPageProps {
  session: SessionInfo;
}

export function TagPlanPage({ session }: TagPlanPageProps) {
  const { wid = "" } = useParams();
  const [preview, setPreview] = useState<PlanPreviewResponse | null>(null);
  const [applied, setApplied] = useState<ApplyPlanResponse | null>(null);
  const [loading, setLoading] = useState(true);
  const [applying, setApplying] = useState(false);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    let active = true;
    async function generate() {
      setLoading(true);
      setError(null);
      setApplied(null);
      try {
        const res = await api.previewPlan(wid);
        if (active) setPreview(res);
      } catch (err) {
        if (err instanceof ApiError && err.isUnauthorized) {
          notifyUnauthorized();
        }
        if (active) {
          setError(err instanceof ApiError ? err.message : "Failed to preview tag changes");
        }
      } finally {
        if (active) setLoading(false);
      }
    }
    void generate();
    return () => {
      active = false;
    };
  }, [wid, session.actor]);

  async function handleApply() {
    if (!preview) return;
    setApplying(true);
    setError(null);
    try {
      const res = await api.applyPlan(preview.planId);
      setApplied(res);
    } catch (err) {
      if (err instanceof ApiError && err.isUnauthorized) {
        notifyUnauthorized();
      }
      setError(err instanceof ApiError ? err.message : "Failed to apply tag changes");
    } finally {
      setApplying(false);
    }
  }

  if (loading) {
    return <p>Generating tag change preview...</p>;
  }

  if (!preview) {
    return (
      <>
        <Link to={`/w/${wid}`}>← Back to workload</Link>
        <ErrorBanner message={error ?? "Unable to load preview"} />
      </>
    );
  }

  const writableCount = preview.entries.filter((e) => !e.unavailable).length;

  return (
    <>
      <Link to={`/w/${preview.workload.id}`}>← {preview.workload.name}</Link>
      <ErrorBanner message={error} onDismiss={() => setError(null)} />

      {!applied ? (
        <>
          <h1>Tag change preview</h1>
          <p className="meta-note">
            Previews expire after 15 minutes. Unrelated tags and excluded resources are left untouched.
          </p>

          {preview.entries.length === 0 ? (
            <section>
              <p>All included resources already match the confirmed answers.</p>
            </section>
          ) : (
            preview.entries.map((entry) => (
              <section key={entry.id}>
                <h2 className="rid">{entry.id}</h2>
                {entry.unavailable ? (
                  <p>
                    Tag values unavailable ({entry.unavailable}). This resource will be skipped.
                  </p>
                ) : (
                  <div className="table-wrap">
                    <table>
                      <thead>
                        <tr>
                          <th>Tag</th>
                          <th>Current</th>
                          <th>Proposed</th>
                        </tr>
                      </thead>
                      <tbody>
                        {Object.entries(entry.changes ?? {}).map(([tagKey, [before, after]]) => (
                          <tr key={tagKey}>
                            <td>{tagKey}</td>
                            <td>{before ?? "Absent"}</td>
                            <td>{after}</td>
                          </tr>
                        ))}
                      </tbody>
                    </table>
                  </div>
                )}
              </section>
            ))
          )}

          {writableCount > 0 && (
            <div className="button-row">
              <button type="button" disabled={applying} onClick={handleApply}>
                {applying ? "Applying..." : `Apply to ${writableCount} resource(s)`}
              </button>
            </div>
          )}
        </>
      ) : (
        <>
          <h1>Tag change results</h1>
          <section>
            {applied.results.map((item) => (
              <p key={item.resourceId} className="rid">
                <StatusBadge status={item.state} /> · {item.resourceId}
              </p>
            ))}
          </section>
          <div className="button-row">
            <Link to="/audit">View audit history</Link>
          </div>
        </>
      )}
    </>
  );
}
