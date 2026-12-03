import type {
  ExposureClass,
  LifecycleStatus,
  RiskLevel,
  RuntimeRef,
  VulnerabilitySummary,
} from "../types/canopy";

const RISK_VARIANT: Record<RiskLevel, string> = {
  Critical: "badge-critical",
  High: "badge-conflict",
  Medium: "badge-overdue",
  Low: "badge-unconfirmed",
  None: "badge-confirmed",
};

export function RiskBadge({ level, title }: { level: RiskLevel; title?: string }) {
  return (
    <span className={`badge ${RISK_VARIANT[level] ?? "badge-unconfirmed"}`} title={title}>
      {level === "None" ? "No issues" : `${level} risk`}
    </span>
  );
}

export function LifecycleBadge({ lifecycle }: { lifecycle?: LifecycleStatus | null }) {
  const status = lifecycle?.status ?? "Unknown";
  const variant =
    status === "End of life"
      ? "badge-conflict"
      : status === "Ending soon"
        ? "badge-overdue"
        : status === "Supported"
          ? "badge-confirmed"
          : "badge-unconfirmed";
  const title = lifecycle?.eolDate ? `End of support: ${lifecycle.eolDate}` : undefined;
  return (
    <span className={`badge ${variant}`} title={title}>
      {status}
      {lifecycle?.eolDate && status !== "Supported" ? ` · ${lifecycle.eolDate}` : ""}
    </span>
  );
}

export function ExposureBadge({ exposure }: { exposure: ExposureClass }) {
  const variant =
    exposure === "Internet (direct)"
      ? "badge-conflict"
      : exposure === "Internet (IP restricted)" || exposure === "Internet via gateway"
        ? "badge-overdue"
        : exposure === "Private"
          ? "badge-confirmed"
          : "badge-unconfirmed";
  return <span className={`badge ${variant}`}>{exposure}</span>;
}

export function describeVulnerabilities(v?: VulnerabilitySummary | null): string {
  if (!v) return "Unknown";
  switch (v.status) {
    case "disabled":
      return "CVE lookup disabled";
    case "not covered":
      return "Not covered by feed";
    case "unavailable":
      return "Feed unavailable";
    default:
      break;
  }
  if (v.total === 0) {
    return v.assumedPatch ? "None open on latest patch" : "None known";
  }
  const parts = [`${v.total} CVE${v.total === 1 ? "" : "s"}`];
  if (v.kev > 0) parts.push(`${v.kev} known exploited`);
  if (v.critical + v.high > 0) parts.push(`${v.critical + v.high} critical/high`);
  return parts.join(" · ");
}

export function runtimeLabel(rt: RuntimeRef): string {
  return `${rt.lifecycle?.label ?? rt.stack} ${rt.version}`;
}

export function VulnerabilityCell({ v }: { v?: VulnerabilitySummary | null }) {
  const text = describeVulnerabilities(v);
  const title =
    v?.status === "checked"
      ? `Checked ${v.checkedVersion ?? "?"} via ${v.source}${
          v.assumedPatch ? " (platform-managed: latest patch of this line assumed)" : ""
        }${v.asOf ? ` · ${v.asOf}` : ""}`
      : undefined;
  return (
    <span title={title}>
      {v && v.kev > 0 ? <span className="badge badge-critical">KEV</span> : null} {text}
    </span>
  );
}
