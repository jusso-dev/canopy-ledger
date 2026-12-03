import { useCallback, useEffect, useRef, useState, type FormEvent } from "react";
import { Link, useNavigate, useParams } from "react-router-dom";
import { api, handleApiError } from "../api/client";
import { ErrorBanner } from "../components/ErrorBanner";
import { ExposureBadge, LifecycleBadge, RiskBadge, runtimeLabel, VulnerabilityCell } from "../components/RiskBadges";
import { StatusBadge } from "../components/StatusBadge";
import type { ResourceRecord, SessionInfo, WorkloadView } from "../types/canopy";

const fmtCount = (n: number | null | undefined, suffix: string) =>
  n === null || n === undefined ? "Unknown" : n === 0 ? "None" : `${n} ${suffix}`;

function getPosture(r: ResourceRecord) {
  const d = r.postureDetails;
  return {
    publicNetworkAccess: d?.publicNetworkAccess || r.posture || "Unknown",
    privateEndpoints: fmtCount(d?.privateEndpointCount, "attached"),
    networkAcls: d?.networkAclDefaultAction || "Unknown",
    defenderFindings: fmtCount(d?.defenderRecommendations, "active"),
    provenance: d?.provenance?.length ? d.provenance.join(", ") : "Unknown",
  };
}

export function WorkloadDetailPage({ session }: { session: SessionInfo }) {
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
  const [copiedId, setCopiedId] = useState<string | null>(null);
  const copyTimerRef = useRef<number | null>(null);

  useEffect(() => () => { if (copyTimerRef.current !== null) window.clearTimeout(copyTimerRef.current); }, []);

  const syncForm = useCallback((w: WorkloadView) => {
    setClassification(w.classification || w.suggestedClassification || "unknown");
    setCriticality(w.criticality || w.suggestedCriticality || "unknown");
    setExcluded(new Set(w.exclusions));
    setRedirectTeam("");
  }, []);

  const loadWorkload = useCallback(async () => {
    setLoading(true); setError(null);
    try { const w = await api.getWorkload(wid); setWorkload(w); syncForm(w); }
    catch (err) { setWorkload(null); setError(handleApiError(err, "Failed to load workload")); }
    finally { setLoading(false); }
  }, [wid, syncForm]);

  useEffect(() => { void loadWorkload(); }, [loadWorkload, session.actor]);

  async function copyId(resourceId: string) {
    try {
      if (navigator.clipboard?.writeText) await navigator.clipboard.writeText(resourceId);
      setCopiedId(resourceId);
      if (copyTimerRef.current !== null) window.clearTimeout(copyTimerRef.current);
      copyTimerRef.current = window.setTimeout(() => setCopiedId((cur) => (cur === resourceId ? null : cur)), 2000);
    } catch { setError("Unable to copy resource ID to clipboard."); }
  }

  if (loading && !workload) return <p>Loading workload...</p>;
  if (!workload) return <><Link to="/">← Workloads</Link><ErrorBanner message={error ?? "Workload not found"} /></>;

  const assignedTeam = workload.assigned ? session.config.teams[workload.assigned] : null;
  const canConfirm = Boolean(workload.assigned && session.teams.includes(workload.assigned));

  async function handleConfirm(e: FormEvent) {
    e.preventDefault();
    if (!workload) return;
    setSubmitting(true); setError(null); setNotice(null);
    try {
      const updated = await api.submitReview(workload.id, {
        action: "confirm", revision: workload.revision, classification, criticality, exclude: Array.from(excluded),
      });
      setWorkload(updated); syncForm(updated);
      setNotice("Workload ownership and governance answers confirmed.");
    } catch (err) { setError(handleApiError(err, "Confirmation failed")); }
    finally { setSubmitting(false); }
  }

  async function handleRedirect(e: FormEvent) {
    e.preventDefault();
    if (!workload) return;
    if (!redirectTeam) { setError("Select a configured team"); return; }
    setSubmitting(true); setError(null); setNotice(null);
    try {
      await api.submitReview(workload.id, { action: "redirect", revision: workload.revision, team: redirectTeam });
      navigate("/");
    } catch (err) { setError(handleApiError(err, "Redirect failed")); }
    finally { setSubmitting(false); }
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
          <button type="button" className="secondary" onClick={() => setNotice(null)}>Dismiss</button>
        </div>
      )}

      <section>
        <h2>Ownership</h2>
        <dl>
          <dt>Review</dt><dd><StatusBadge status={workload.status} /></dd>
          <dt>Support team</dt><dd>{assignedTeam ? assignedTeam.name : "Unassigned"}</dd>
          <dt>Contact</dt><dd>{assignedTeam ? assignedTeam.contact : "Unknown"}</dd>
          <dt>Last confirmation</dt><dd>{workload.confirmed || "Requires confirmation"}{workload.reviewer ? ` · ${workload.reviewer}` : ""}</dd>
          <dt>Data classification</dt><dd>{(workload.classification && session.config.classification[workload.classification]) || "Unknown"}</dd>
          <dt>Business impact</dt><dd>{(workload.criticality && session.config.criticality[workload.criticality]) || "Unknown"}</dd>
        </dl>
        <h3>Evidence from inventory tags</h3>
        {(["owner", "classification", "criticality"] as const).map((field) => {
          const entries = Object.entries(workload.evidence[field] ?? {});
          return (
            <p key={field}>
              <strong>{field.charAt(0).toUpperCase() + field.slice(1)}</strong> ·{" "}
              {entries.length > 0 ? entries.map(([val, count]) => `${val} (${count})`).join(", ") : "Unknown"}
            </p>
          );
        })}
      </section>

      {workload.risk && (
        <section aria-labelledby="runtime-heading">
          <div className="page-header" style={{ marginBottom: "0.5rem" }}>
            <h2 id="runtime-heading">Runtimes &amp; threat exposure</h2>
            <RiskBadge level={workload.risk.level} />
          </div>
          {workload.risk.reasons.length > 0 && (
            <ul className="risk-reasons">{workload.risk.reasons.map((r) => <li key={r}>{r}</li>)}</ul>
          )}
          <div className="table-wrap" style={{ marginTop: "0.75rem" }}>
            <table>
              <thead><tr><th>Resource</th><th>Runtime</th><th>Support</th><th>Known vulnerabilities</th><th>Network exposure</th></tr></thead>
              <tbody>
                {workload.members.filter((m) => m.compute).map((m) => {
                  const c = m.compute!;
                  const rows = c.runtimes.length > 0 ? c.runtimes : [null];
                  return rows.map((rt, idx) => (
                    <tr key={`${m.id}-${rt ? `${rt.stack}@${rt.version}` : "none"}`}>
                      {idx === 0 && (
                        <td rowSpan={rows.length}>
                          <div className="resource-name">{m.name}</div>
                          <small>{c.hostingKind}{c.os ? ` · ${c.os}` : ""}{c.identity ? ` · ${c.identity} identity` : ""}</small>
                          {c.images.map((img) => <small key={img} className="rid">{img}</small>)}
                        </td>
                      )}
                      <td>{rt ? <>{runtimeLabel(rt)}<small className="rid">{rt.raw}</small></> : "Unknown"}</td>
                      <td>{rt ? <LifecycleBadge lifecycle={rt.lifecycle} /> : "—"}</td>
                      <td>
                        {rt ? <VulnerabilityCell v={rt.vulnerabilities} /> : "—"}
                        {rt?.vulnerabilities?.top.slice(0, 3).map((v) => (
                          <small key={v.id}>
                            {v.url ? <a href={v.url} target="_blank" rel="noopener noreferrer">{v.id}</a> : v.id} · {v.severity}
                            {v.kev ? " · KEV" : ""}{v.fixedIn.length > 0 ? ` · fixed in ${v.fixedIn.join(", ")}` : ""}
                          </small>
                        ))}
                      </td>
                      {idx === 0 && (
                        <td rowSpan={rows.length}>
                          <ExposureBadge exposure={c.network.exposure} />
                          {c.network.paths.map((p) => <small key={p}>{p}</small>)}
                          <small>{[
                            c.network.httpsOnly === false ? "HTTP allowed" : c.network.httpsOnly ? "HTTPS only" : null,
                            c.network.minTlsVersion ? `TLS ≥ ${c.network.minTlsVersion}` : null,
                            c.network.ftpsState ? `FTP: ${c.network.ftpsState}` : null,
                          ].filter(Boolean).join(" · ")}</small>
                        </td>
                      )}
                    </tr>
                  ));
                })}
              </tbody>
            </table>
          </div>
          <p className="meta-note" style={{ marginTop: "0.6rem" }}>
            App Service runtimes are patched by the platform, so CVEs are checked against the newest patch of the version line. A clean result doesn't prove the runtime is safe.
          </p>
        </section>
      )}

      <section>
        <h2>Workload resources</h2>
        <p className="meta-note">Public network access comes from the Azure resource configuration. An enabled value alone does not establish internet reachability.</p>
        <div className="table-wrap" style={{ marginTop: "0.75rem" }}>
          <table>
            <thead>
              <tr><th>Resource</th><th>Public network access</th><th>Private endpoints</th><th>Network ACLs</th><th>Defender findings</th><th>Source</th><th>Exclude</th></tr>
            </thead>
            <tbody>
              {workload.members.map((r) => {
                const p = getPosture(r);
                return (
                  <tr key={r.id}>
                    <td>
                      <div className="resource-name">{r.name}</div>
                      <small>{r.kind}</small>
                      <div className="resource-actions">
                        <button type="button" className="compact-action" title={r.id} onClick={() => void copyId(r.id)}>{copiedId === r.id ? "Copied!" : "Copy ID"}</button>
                        <a className="compact-action-link" href={`https://portal.azure.com/#resource${r.id}`} target="_blank" rel="noopener noreferrer">
                          Azure Portal <span aria-hidden="true">↗</span>
                        </a>
                      </div>
                    </td>
                    <td>{p.publicNetworkAccess}</td><td>{p.privateEndpoints}</td><td>{p.networkAcls}</td><td>{p.defenderFindings}</td><td>{p.provenance}</td>
                    <td>
                      <input type="checkbox" aria-label={`Exclude ${r.name}`} checked={excluded.has(r.id)} disabled={!canConfirm || submitting}
                        onChange={() => setExcluded((prev) => { const n = new Set(prev); if (n.has(r.id)) n.delete(r.id); else n.add(r.id); return n; })} />
                    </td>
                  </tr>
                );
              })}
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
              <select id="classification-select" name="classification" value={classification} onChange={(e) => setClassification(e.target.value)}>
                <option value="unknown">Unknown</option>
                {Object.entries(session.config.classification).map(([k, label]) => <option key={k} value={k}>{label}</option>)}
              </select>
            </label>
            <label htmlFor="criticality-select">
              What happens if it goes offline?
              <select id="criticality-select" name="criticality" value={criticality} onChange={(e) => setCriticality(e.target.value)}>
                <option value="unknown">Unknown</option>
                {Object.entries(session.config.criticality).map(([k, label]) => <option key={k} value={k}>{label}</option>)}
              </select>
            </label>
            <div className="button-row"><button type="submit" disabled={submitting}>{submitting ? "Saving..." : "Confirm workload"}</button></div>
          </form>
        </section>
      )}

      <section>
        <h2>Route to another team</h2>
        <form className="form-grid" onSubmit={handleRedirect}>
          <label htmlFor="redirect-team-select">
            New support team
            <select id="redirect-team-select" name="team" value={redirectTeam} onChange={(e) => setRedirectTeam(e.target.value)}>
              <option value="">Choose team</option>
              {Object.entries(session.config.teams).filter(([k]) => k !== workload.assigned).map(([k, t]) => <option key={k} value={k}>{t.name}</option>)}
            </select>
          </label>
          <div className="button-row"><button type="submit" className="secondary" disabled={submitting}>Send for review</button></div>
        </form>
      </section>

      {session.isOperator && workload.status === "Confirmed" && (
        <div className="button-row">
          <button type="button" onClick={() => navigate(`/w/${workload.id}/plan`)}>Preview tag changes</button>
        </div>
      )}
    </>
  );
}
