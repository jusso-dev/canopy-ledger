import { useCallback, useEffect, useState, type FormEvent } from "react";
import { Link, useNavigate, useParams } from "react-router-dom";
import { api, ApiError } from "../api/client";
import { ErrorBanner } from "../components/ErrorBanner";
import { StatusBadge } from "../components/StatusBadge";
import type { SessionInfo, WorkloadView } from "../types/canopy";

interface WorkloadDetailPageProps {
  session: SessionInfo;
}

export function WorkloadDetailPage({ session }: WorkloadDetailPageProps) {
  const { wid = "" } = useParams();
  const navigate = useNavigate();

  const [workload, setWorkload] = useState<WorkloadView | null>(null);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const [submitting, setSubmitting] = useState(false);

  const [classification, setClassification] = useState("unknown");
  const [criticality, setCriticality] = useState("unknown");
  const [excluded, setExcluded] = useState<Set<string>>(new Set());
  const [redirectTeam, setRedirectTeam] = useState("");

  const syncFormState = useCallback((w: WorkloadView) => {
    setClassification(w.classification || w.suggestedClassification || "unknown");
    setCriticality(w.criticality || w.suggestedCriticality || "unknown");
    setExcluded(new Set(w.exclusions));
    setRedirectTeam("");
  }, []);

  const loadWorkload = useCallback(async () => {
    setLoading(true);
    setError(null);
    try {
      const w = await api.getWorkload(wid);
      setWorkload(w);
      syncFormState(w);
    } catch (err) {
      setWorkload(null);
      setError(err instanceof ApiError ? err.message : "Failed to load workload");
    } finally {
      setLoading(false);
    }
  }, [wid, syncFormState]);

  useEffect(() => {
    void loadWorkload();
  }, [loadWorkload, session.actor]);

  if (loading && !workload) {
    return <p>Loading workload...</p>;
  }

  if (!workload) {
    return (
      <>
        <Link to="/">← Workloads</Link>
        <ErrorBanner message={error ?? "Workload not found"} />
      </>
    );
  }

  const assignedTeam = workload.assigned ? session.config.teams[workload.assigned] : null;
  const canConfirm = Boolean(workload.assigned && session.teams.includes(workload.assigned));

  function toggleExclusion(resourceId: string) {
    setExcluded((prev) => {
      const next = new Set(prev);
      if (next.has(resourceId)) {
        next.delete(resourceId);
      } else {
        next.add(resourceId);
      }
      return next;
    });
  }

  async function handleConfirm(e: FormEvent) {
    e.preventDefault();
    if (!workload) return;
    setSubmitting(true);
    setError(null);
    setNotice(null);
    try {
      const updated = await api.submitReview(workload.id, {
        action: "confirm",
        revision: workload.revision,
        classification,
        criticality,
        exclude: Array.from(excluded),
      });
      setWorkload(updated);
      syncFormState(updated);
      setNotice("Workload ownership and governance answers confirmed.");
    } catch (err) {
      setError(err instanceof ApiError ? err.message : "Confirmation failed");
    } finally {
      setSubmitting(false);
    }
  }

  async function handleRedirect(e: FormEvent) {
    e.preventDefault();
    if (!workload) return;
    if (!redirectTeam) {
      setError("Select a configured team");
      return;
    }
    setSubmitting(true);
    setError(null);
    setNotice(null);
    try {
      await api.submitReview(workload.id, {
        action: "redirect",
        revision: workload.revision,
        team: redirectTeam,
      });
      navigate("/");
    } catch (err) {
      setError(err instanceof ApiError ? err.message : "Redirect failed");
    } finally {
      setSubmitting(false);
    }
  }

  return (
    <>
      <Link to="/">← Workloads</Link>
      <h1>{workload.name}</h1>
      <p className="meta-note">{workload.sub}</p>

      <ErrorBanner message={error} onDismiss={() => setError(null)} />
      {notice && (
        <div className="banner banner-info" role="status">
          <span>{notice}</span>
          <button type="button" className="secondary" onClick={() => setNotice(null)}>
            Dismiss
          </button>
        </div>
      )}

      <section>
        <h2>Ownership</h2>
        <dl>
          <dt>Review</dt>
          <dd>
            <StatusBadge status={workload.status} />
          </dd>
          <dt>Support team</dt>
          <dd>{assignedTeam ? assignedTeam.name : "Unassigned"}</dd>
          <dt>Contact</dt>
          <dd>{assignedTeam ? assignedTeam.contact : "Unknown"}</dd>
          <dt>Last confirmation</dt>
          <dd>
            {workload.confirmed || "Requires confirmation"}
            {workload.reviewer ? ` · ${workload.reviewer}` : ""}
          </dd>
          <dt>Data classification</dt>
          <dd>
            {(workload.classification && session.config.classification[workload.classification]) ||
              "Unknown"}
          </dd>
          <dt>Business impact</dt>
          <dd>
            {(workload.criticality && session.config.criticality[workload.criticality]) ||
              "Unknown"}
          </dd>
        </dl>

        <h3>Evidence from inventory tags</h3>
        {(["owner", "classification", "criticality"] as const).map((field) => {
          const votes = workload.evidence[field] ?? {};
          const entries = Object.entries(votes);
          return (
            <p key={field}>
              <strong>{field.charAt(0).toUpperCase() + field.slice(1)}</strong> ·{" "}
              {entries.length > 0
                ? entries.map(([val, count]) => `${val} (${count})`).join(", ")
                : "Unknown"}
            </p>
          );
        })}
      </section>

      <section>
        <h2>Workload resources</h2>
        <p className="meta-note">
          Public network access comes from the Azure resource configuration. An enabled value alone
          does not establish internet reachability.
        </p>
        <div className="table-wrap" style={{ marginTop: "0.75rem" }}>
          <table>
            <thead>
              <tr>
                <th>Resource</th>
                <th>Public network access</th>
                <th>Exclude from tagging</th>
              </tr>
            </thead>
            <tbody>
              {workload.members.map((r) => (
                <tr key={r.id}>
                  <td>
                    {r.name}
                    <small>{r.kind}</small>
                  </td>
                  <td>{r.posture}</td>
                  <td>
                    <input
                      type="checkbox"
                      aria-label={`Exclude ${r.name}`}
                      checked={excluded.has(r.id)}
                      disabled={!canConfirm || submitting}
                      onChange={() => toggleExclusion(r.id)}
                    />
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      </section>

      {canConfirm && (
        <section>
          <h2>Team review</h2>
          <form className="form-grid" onSubmit={handleConfirm}>
            <label htmlFor="classification-select">
              What data does this workload handle?
              <select
                id="classification-select"
                name="classification"
                value={classification}
                onChange={(e) => setClassification(e.target.value)}
              >
                <option value="unknown">Unknown</option>
                {Object.entries(session.config.classification).map(([key, label]) => (
                  <option key={key} value={key}>
                    {label}
                  </option>
                ))}
              </select>
            </label>

            <label htmlFor="criticality-select">
              What happens if it goes offline?
              <select
                id="criticality-select"
                name="criticality"
                value={criticality}
                onChange={(e) => setCriticality(e.target.value)}
              >
                <option value="unknown">Unknown</option>
                {Object.entries(session.config.criticality).map(([key, label]) => (
                  <option key={key} value={key}>
                    {label}
                  </option>
                ))}
              </select>
            </label>

            <div className="button-row">
              <button type="submit" disabled={submitting}>
                {submitting ? "Saving..." : "Confirm workload"}
              </button>
            </div>
          </form>
        </section>
      )}

      <section>
        <h2>Route to another team</h2>
        <form className="form-grid" onSubmit={handleRedirect}>
          <label htmlFor="redirect-team-select">
            New support team
            <select
              id="redirect-team-select"
              name="team"
              value={redirectTeam}
              onChange={(e) => setRedirectTeam(e.target.value)}
            >
              <option value="">Choose team</option>
              {Object.entries(session.config.teams)
                .filter(([key]) => key !== workload.assigned)
                .map(([key, team]) => (
                  <option key={key} value={key}>
                    {team.name}
                  </option>
                ))}
            </select>
          </label>
          <div className="button-row">
            <button type="submit" className="secondary" disabled={submitting}>
              Send for review
            </button>
          </div>
        </form>
      </section>

      {session.isOperator && workload.status === "Confirmed" && (
        <div className="button-row">
          <button type="button" onClick={() => navigate(`/w/${workload.id}/plan`)}>
            Preview tag changes
          </button>
        </div>
      )}
    </>
  );
}
