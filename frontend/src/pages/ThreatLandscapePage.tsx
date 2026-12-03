import { useCallback, useEffect, useMemo, useState } from "react";
import { Link } from "react-router-dom";
import { api, ApiError, notifyUnauthorized } from "../api/client";
import { ErrorBanner } from "../components/ErrorBanner";
import {
  ExposureBadge,
  LifecycleBadge,
  RiskBadge,
  runtimeLabel,
  VulnerabilityCell,
} from "../components/RiskBadges";
import type {
  ExposureClass,
  RiskLevel,
  SessionInfo,
  ThreatLandscapeResponse,
} from "../types/canopy";
import {
  catalogToCsv,
  catalogToJson,
  downloadTextFile,
  filterCatalog,
  type CatalogFilters,
} from "../utils/threatExport";

interface ThreatLandscapePageProps {
  session: SessionInfo;
}

const RISK_LEVELS: RiskLevel[] = ["Critical", "High", "Medium", "Low", "None"];
const EXPOSURES: ExposureClass[] = [
  "Internet (direct)",
  "Internet (IP restricted)",
  "Internet via gateway",
  "Private",
  "Unknown",
];

const ALL = "all";

export function ThreatLandscapePage({ session }: ThreatLandscapePageProps) {
  const [data, setData] = useState<ThreatLandscapeResponse | null>(null);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const [filters, setFilters] = useState<CatalogFilters>({
    team: ALL,
    risk: ALL,
    exposure: ALL,
    stack: ALL,
  });

  const load = useCallback(async () => {
    setLoading(true);
    setError(null);
    try {
      setData(await api.getThreatLandscape());
    } catch (err) {
      if (err instanceof ApiError && err.isUnauthorized) {
        notifyUnauthorized();
      }
      setError(err instanceof ApiError ? err.message : "Failed to load threat landscape");
    } finally {
      setLoading(false);
    }
  }, []);

  useEffect(() => {
    void load();
  }, [load, session.actor]);

  const stacks = useMemo(() => {
    const labels = new Map<string, string>();
    for (const g of data?.runtimes ?? []) labels.set(g.stack, g.label);
    return Array.from(labels.entries()).sort((a, b) => a[1].localeCompare(b[1]));
  }, [data]);

  const filtered = useMemo(
    () => (data ? filterCatalog(data.resources, filters) : []),
    [data, filters]
  );

  function teamName(key: string | null): string {
    return key && session.config.teams[key] ? session.config.teams[key].name : "Unassigned";
  }

  function exportFile(kind: "csv" | "json") {
    const stamp = new Date().toISOString().slice(0, 10);
    if (kind === "csv") {
      downloadTextFile(
        catalogToCsv(filtered, session.config),
        `canopy-threat-landscape-${stamp}.csv`,
        "text/csv;charset=utf-8"
      );
    } else {
      downloadTextFile(
        catalogToJson(filtered, session.config),
        `canopy-threat-landscape-${stamp}.json`,
        "application/json;charset=utf-8"
      );
    }
  }

  if (loading && !data) {
    return <p>Loading threat landscape...</p>;
  }

  const s = data?.summary;
  const maxExposure = Math.max(1, ...EXPOSURES.map((e) => s?.exposure[e] ?? 0));

  return (
    <>
      <div className="page-header">
        <div>
          <h1>Threat landscape</h1>
          <p className="meta-note">
            {session.isOperator ? "All workloads" : "Workloads assigned to your teams"}
            {data?.lastScan ? ` · Last inventory scan (UTC): ${data.lastScan}` : ""}
          </p>
        </div>
        <button type="button" className="secondary" onClick={() => void load()} disabled={loading}>
          {loading ? "Refreshing..." : "Refresh"}
        </button>
      </div>

      <ErrorBanner message={error} onDismiss={() => setError(null)} />

      {data && s && (
        <>
          <div className="stat-tiles" role="list" aria-label="Threat summary">
            <StatTile label="Compute resources" value={s.computeResources} />
            <StatTile label="Internet-reachable" value={s.internetExposed} tone={s.internetExposed > 0 ? "warn" : undefined} />
            <StatTile label="End-of-life runtimes" value={s.endOfLifeRuntimes} tone={s.endOfLifeRuntimes > 0 ? "bad" : undefined} />
            <StatTile label="Known-exploited CVEs" value={s.knownExploited} tone={s.knownExploited > 0 ? "bad" : undefined} />
            <StatTile label="Critical/high CVEs" value={s.criticalOrHigh} tone={s.criticalOrHigh > 0 ? "warn" : undefined} />
          </div>

          <section aria-labelledby="exposure-heading">
            <h2 id="exposure-heading">Network exposure</h2>
            <p className="meta-note">
              Derived from public network access, access restrictions, ingress settings, gateways and public IPs.
              NSG and firewall rules are not evaluated.
            </p>
            <dl className="exposure-bars">
              {EXPOSURES.map((e) => {
                const count = s.exposure[e] ?? 0;
                return (
                  <div key={e} className="exposure-row">
                    <dt>
                      <ExposureBadge exposure={e} />
                    </dt>
                    <dd>
                      <span
                        className={`meter meter-${e === "Private" ? "ok" : e === "Unknown" ? "muted" : e === "Internet (direct)" ? "bad" : "warn"}`}
                        style={{ width: `${(count / maxExposure) * 100}%` }}
                        aria-hidden="true"
                      />
                      <b>{count}</b>
                    </dd>
                  </div>
                );
              })}
            </dl>
          </section>

          <section aria-labelledby="runtime-heading">
            <h2 id="runtime-heading">Runtime versions</h2>
            <p className="meta-note">
              App Service and Functions apps report only major.minor versions. The platform patches them, so CVEs
              are checked against the newest patch of that version line. Anything listed is still unfixed on that
              line. Lifecycle data: {data.sources.lifecycle ?? "unavailable"}. CVEs:{" "}
              {data.sources.vulnerabilities ?? "disabled"}.
            </p>
            <div className="table-wrap">
              <table>
                <thead>
                  <tr>
                    <th>Runtime</th>
                    <th>Support</th>
                    <th>Known vulnerabilities</th>
                    <th>Resources</th>
                    <th>Internet-reachable</th>
                    <th>Workloads</th>
                  </tr>
                </thead>
                <tbody>
                  {data.runtimes.length === 0 ? (
                    <tr>
                      <td colSpan={6}>No runtimes discovered.</td>
                    </tr>
                  ) : (
                    data.runtimes.map((g) => (
                      <tr key={`${g.stack}@${g.version}`}>
                        <td>
                          <strong>
                            {g.label} {g.version}
                          </strong>
                          {g.lifecycle?.latestPatch && <small>Latest patch {g.lifecycle.latestPatch}</small>}
                        </td>
                        <td>
                          <LifecycleBadge lifecycle={g.lifecycle} />
                        </td>
                        <td>
                          <VulnerabilityCell v={g.vulnerabilities} />
                        </td>
                        <td>{g.resourceCount}</td>
                        <td>{g.internetExposedCount}</td>
                        <td>{g.workloads.join(", ")}</td>
                      </tr>
                    ))
                  )}
                </tbody>
              </table>
            </div>
          </section>

          <section aria-labelledby="cve-heading">
            <h2 id="cve-heading">Top vulnerabilities</h2>
            <p className="meta-note">
              Ranked with CISA Known Exploited first, then internet-reachable resources, then CVSS score. No match
              doesn't prove a runtime is safe.
            </p>
            <div className="table-wrap">
              <table>
                <thead>
                  <tr>
                    <th>Vulnerability</th>
                    <th>Severity</th>
                    <th>Affected runtimes</th>
                    <th>Resources</th>
                    <th>Fixed in</th>
                  </tr>
                </thead>
                <tbody>
                  {data.topVulnerabilities.length === 0 ? (
                    <tr>
                      <td colSpan={5}>No known vulnerabilities matched.</td>
                    </tr>
                  ) : (
                    data.topVulnerabilities.map((t) => (
                      <tr key={t.vulnerability.id}>
                        <td>
                          {t.vulnerability.url ? (
                            <a href={t.vulnerability.url} target="_blank" rel="noopener noreferrer">
                              {t.vulnerability.id} <span aria-hidden="true">↗</span>
                            </a>
                          ) : (
                            t.vulnerability.id
                          )}
                          <small>{t.vulnerability.title}</small>
                        </td>
                        <td>
                          {t.vulnerability.kev && <span className="badge badge-critical">KEV</span>}{" "}
                          {t.vulnerability.severity}
                          {t.vulnerability.cvss != null ? ` · ${t.vulnerability.cvss}` : ""}
                          {t.vulnerability.exploit && !t.vulnerability.kev && <small>Public exploit</small>}
                        </td>
                        <td>{t.runtimes.join(", ")}</td>
                        <td>
                          {t.resourceCount}
                          {t.internetExposedCount > 0 && <small>{t.internetExposedCount} internet-reachable</small>}
                        </td>
                        <td>{t.vulnerability.fixedIn.length > 0 ? t.vulnerability.fixedIn.join(", ") : "—"}</td>
                      </tr>
                    ))
                  )}
                </tbody>
              </table>
            </div>
          </section>

          <section aria-labelledby="catalog-heading">
            <h2 id="catalog-heading">Workload catalogue</h2>
            <div className="facet-controls">
              <div className="facet-field">
                <label htmlFor="tl-risk">Risk</label>
                <select
                  id="tl-risk"
                  value={filters.risk}
                  onChange={(e) => setFilters((f) => ({ ...f, risk: e.target.value }))}
                >
                  <option value={ALL}>All risk levels</option>
                  {RISK_LEVELS.map((l) => (
                    <option key={l} value={l}>
                      {l} ({s.riskCounts[l] ?? 0})
                    </option>
                  ))}
                </select>
              </div>
              <div className="facet-field">
                <label htmlFor="tl-exposure">Exposure</label>
                <select
                  id="tl-exposure"
                  value={filters.exposure}
                  onChange={(e) => setFilters((f) => ({ ...f, exposure: e.target.value }))}
                >
                  <option value={ALL}>All exposure</option>
                  {EXPOSURES.map((e) => (
                    <option key={e} value={e}>
                      {e}
                    </option>
                  ))}
                </select>
              </div>
              <div className="facet-field">
                <label htmlFor="tl-stack">Runtime</label>
                <select
                  id="tl-stack"
                  value={filters.stack}
                  onChange={(e) => setFilters((f) => ({ ...f, stack: e.target.value }))}
                >
                  <option value={ALL}>All runtimes</option>
                  {stacks.map(([key, label]) => (
                    <option key={key} value={key}>
                      {label}
                    </option>
                  ))}
                </select>
              </div>
              {session.isOperator && (
                <div className="facet-field">
                  <label htmlFor="tl-team">Support team</label>
                  <select
                    id="tl-team"
                    value={filters.team}
                    onChange={(e) => setFilters((f) => ({ ...f, team: e.target.value }))}
                  >
                    <option value={ALL}>All teams</option>
                    <option value="unassigned">Unassigned</option>
                    {Object.entries(session.config.teams).map(([key, t]) => (
                      <option key={key} value={key}>
                        {t.name}
                      </option>
                    ))}
                  </select>
                </div>
              )}
              <div className="export-actions">
                <button type="button" className="secondary" disabled={filtered.length === 0} onClick={() => exportFile("csv")}>
                  Export CSV
                </button>
                <button type="button" className="secondary" disabled={filtered.length === 0} onClick={() => exportFile("json")}>
                  Export JSON
                </button>
              </div>
            </div>
            <p className="meta-note filter-summary" role="status">
              Showing {filtered.length} of {data.resources.length} compute resource(s)
            </p>
            <div className="table-wrap">
              <table>
                <thead>
                  <tr>
                    <th>Resource</th>
                    <th>Workload</th>
                    <th>Runtime</th>
                    <th>Exposure</th>
                    <th>Risk</th>
                  </tr>
                </thead>
                <tbody>
                  {filtered.length === 0 ? (
                    <tr>
                      <td colSpan={5}>No matching compute resources.</td>
                    </tr>
                  ) : (
                    filtered.map((e) => (
                      <tr key={e.resourceId}>
                        <td>
                          <div className="resource-name">{e.name}</div>
                          <small>
                            {e.compute.hostingKind}
                            {e.compute.os ? ` · ${e.compute.os}` : ""}
                            {e.compute.plan ? ` · ${e.compute.plan}` : ""}
                          </small>
                        </td>
                        <td>
                          <Link to={`/w/${e.workloadId}`}>{e.workloadName}</Link>
                          <small>{teamName(e.team)}</small>
                        </td>
                        <td>
                          {e.compute.runtimes.length === 0
                            ? e.compute.images.length > 0
                              ? <small>Custom image</small>
                              : "Unknown"
                            : e.compute.runtimes.map((rt) => (
                                <div key={`${rt.stack}@${rt.version}`}>
                                  {runtimeLabel(rt)} <LifecycleBadge lifecycle={rt.lifecycle} />
                                </div>
                              ))}
                        </td>
                        <td>
                          <ExposureBadge exposure={e.compute.network.exposure} />
                        </td>
                        <td>
                          <RiskBadge level={e.risk.level} />
                          {e.risk.reasons.slice(0, 2).map((r) => (
                            <small key={r}>{r}</small>
                          ))}
                        </td>
                      </tr>
                    ))
                  )}
                </tbody>
              </table>
            </div>
          </section>
        </>
      )}
    </>
  );
}

function StatTile({ label, value, tone }: { label: string; value: number; tone?: "warn" | "bad" }) {
  return (
    <div className={`stat-tile${tone ? ` stat-${tone}` : ""}`} role="listitem">
      <span className="stat-value">{value}</span>
      <span className="stat-label">{label}</span>
    </div>
  );
}
