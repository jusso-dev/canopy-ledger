import type { ClientConfig, ResourceRecord, WorkloadView } from "../types/canopy";

export interface ExportWorkloadRow {
  workloadName: string;
  subscription: string;
  supportTeam: string;
  contact: string;
  reviewStatus: string;
  confirmedAt: string;
  classification: string;
  criticality: string;
  resourceCount: number;
  publicNetworkExposure: string;
}

const FORMULA_TRIGGER = /^[=+\-@\t\r]/;

export function escapeCsvCell(value: string | number | null | undefined): string {
  if (value === null || value === undefined) {
    return "";
  }
  let text = String(value);
  if (FORMULA_TRIGGER.test(text)) {
    text = `'${text}`;
  }
  if (/[",\r\n]/.test(text)) {
    return `"${text.replace(/"/g, '""')}"`;
  }
  return text;
}

const POSTURE_ORDER = ["Enabled", "Disabled", "Unknown"];

export function summarizePublicNetworkExposure(members: ResourceRecord[]): string {
  if (members.length === 0) {
    return "None";
  }

  const counts = new Map<string, number>();
  for (const member of members) {
    const label = member.posture?.trim() || "Unknown";
    counts.set(label, (counts.get(label) ?? 0) + 1);
  }

  const orderedKeys = Array.from(counts.keys()).sort((a, b) => {
    const idxA = POSTURE_ORDER.indexOf(a);
    const idxB = POSTURE_ORDER.indexOf(b);
    if (idxA !== -1 && idxB !== -1) return idxA - idxB;
    if (idxA !== -1) return -1;
    if (idxB !== -1) return 1;
    return a.localeCompare(b);
  });

  return orderedKeys.map((key) => `${counts.get(key)} ${key}`).join(", ");
}

export function buildExportRows(
  workloads: WorkloadView[],
  config: ClientConfig
): ExportWorkloadRow[] {
  return workloads.map((w) => {
    const team = w.assigned ? config.teams[w.assigned] : null;
    return {
      workloadName: w.name,
      subscription: w.sub,
      supportTeam: team ? team.name : "Unassigned",
      contact: team ? team.contact : "Unknown",
      reviewStatus: w.status,
      confirmedAt: w.confirmed ?? "",
      classification:
        (w.classification && config.classification[w.classification]) ||
        "Unknown",
      criticality:
        (w.criticality && config.criticality[w.criticality]) || "Unknown",
      resourceCount: w.members.length,
      publicNetworkExposure: summarizePublicNetworkExposure(w.members),
    };
  });
}

const CSV_HEADERS = [
  "Workload name",
  "Subscription",
  "Support team",
  "Contact",
  "Review status",
  "Confirmed at (UTC)",
  "Data classification",
  "Business impact",
  "Resource count",
  "Public network exposure",
] as const;

export function workloadsToCsv(
  workloads: WorkloadView[],
  config: ClientConfig
): string {
  const rows = buildExportRows(workloads, config);
  const lines = [
    CSV_HEADERS.map((h) => escapeCsvCell(h)).join(","),
    ...rows.map((row) =>
      [
        row.workloadName,
        row.subscription,
        row.supportTeam,
        row.contact,
        row.reviewStatus,
        row.confirmedAt,
        row.classification,
        row.criticality,
        row.resourceCount,
        row.publicNetworkExposure,
      ]
        .map((cell) => escapeCsvCell(cell))
        .join(",")
    ),
  ];
  return lines.join("\r\n");
}

export function workloadsToJson(
  workloads: WorkloadView[],
  config: ClientConfig
): string {
  return JSON.stringify(buildExportRows(workloads, config), null, 2);
}

export function downloadTextFile(
  content: string,
  filename: string,
  mimeType: string
): void {
  const blob = new Blob([content], { type: mimeType });
  const url = URL.createObjectURL(blob);
  const link = document.createElement("a");
  link.href = url;
  link.download = filename;
  document.body.appendChild(link);
  link.click();
  document.body.removeChild(link);
  URL.revokeObjectURL(url);
}
