import type { ExposureClass, LifecycleStatus, RiskLevel, RuntimeRef, VulnerabilitySummary } from "../types/canopy";

const RISK_VARIANT: Record<RiskLevel, string> = {
  Critical: "badge-critical", High: "badge-conflict", Medium: "badge-overdue", Low: "badge-unconfirmed", None: "badge-confirmed",
};
const LIFECYCLE_VARIANT: Record<string, string> = {
  "End of life": "badge-conflict", "Ending soon": "badge-overdue", Supported: "badge-confirmed",
};
const EXPOSURE_VARIANT: Record<ExposureClass, string> = {
  "Internet (direct)": "badge-conflict", "Internet (IP restricted)": "badge-overdue",
  "Internet via gateway": "badge-overdue", Private: "badge-confirmed", Unknown: "badge-unconfirmed",
};

export const RiskBadge = ({ level, title }: { level: RiskLevel; title?: string }) => (
  <span className={`badge ${RISK_VARIANT[level] ?? "badge-unconfirmed"}`} title={title}>
    {level === "None" ? "No issues" : `${level} risk`}
  </span>
);

export function LifecycleBadge({ lifecycle }: { lifecycle?: LifecycleStatus | null }) {
  const status = lifecycle?.status ?? "Unknown";
  return (
    <span className={`badge ${LIFECYCLE_VARIANT[status] ?? "badge-unconfirmed"}`} title={lifecycle?.eolDate ? `End of support: ${lifecycle.eolDate}` : undefined}>
      {status}{lifecycle?.eolDate && status !== "Supported" ? ` · ${lifecycle.eolDate}` : ""}
    </span>
  );
}

export const ExposureBadge = ({ exposure }: { exposure: ExposureClass }) => (
  <span className={`badge ${EXPOSURE_VARIANT[exposure] ?? "badge-unconfirmed"}`}>{exposure}</span>
);

export function describeVulnerabilities(v?: VulnerabilitySummary | null): string {
  if (!v) return "Unknown";
  if (v.status === "disabled") return "CVE lookup disabled";
  if (v.status === "not covered") return "Not covered by feed";
  if (v.status === "unavailable") return "Feed unavailable";
  if (v.total === 0) return v.assumedPatch ? "None open on latest patch" : "None known";
  const parts = [`${v.total} CVE${v.total === 1 ? "" : "s"}`];
  if (v.kev > 0) parts.push(`${v.kev} known exploited`);
  if (v.critical + v.high > 0) parts.push(`${v.critical + v.high} critical/high`);
  return parts.join(" · ");
}

export const runtimeLabel = (rt: RuntimeRef): string => `${rt.lifecycle?.label ?? rt.stack} ${rt.version}`;

export function VulnerabilityCell({ v }: { v?: VulnerabilitySummary | null }) {
  const title = v?.status === "checked"
    ? `Checked ${v.checkedVersion ?? "?"} via ${v.source}${v.assumedPatch ? " (platform-managed: latest patch of this line assumed)" : ""}${v.asOf ? ` · ${v.asOf}` : ""}`
    : undefined;
  return <span title={title}>{v && v.kev > 0 ? <span className="badge badge-critical">KEV</span> : null} {describeVulnerabilities(v)}</span>;
}
