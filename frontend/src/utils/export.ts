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

// INV-E2 fix: include leading '\n' alongside =, +, -, @, \t, \r so spreadsheet formula injection cannot bypass escaping.
const FORMULA_TRIGGER = /^[=+\-@\t\r\n]/;

export function escapeCsvCell(value: string | number | null | undefined): string {
  if (value === null || value === undefined) return "";
  let text = String(value);
  if (FORMULA_TRIGGER.test(text)) text = `'${text}`;
  return /[",\r\n]/.test(text) ? `"${text.replace(/"/g, '""')}"` : text;
}

export function rowsToCsv<T>(rows: T[], columns: ReadonlyArray<readonly [keyof T, string]>): string {
  return [
    columns.map(([, h]) => escapeCsvCell(h)).join(","),
    ...rows.map((row) => columns.map(([k]) => escapeCsvCell(row[k] as string | number | null | undefined)).join(",")),
  ].join("\r\n");
}

const POSTURE_ORDER = ["Enabled", "Disabled", "Unknown"];

export function summarizePublicNetworkExposure(members: ResourceRecord[]): string {
  if (members.length === 0) return "None";
  const counts = new Map<string, number>();
  for (const m of members) {
    const label = m.posture?.trim() || "Unknown";
    counts.set(label, (counts.get(label) ?? 0) + 1);
  }
  return Array.from(counts.keys())
    .sort((a, b) => {
      const ia = POSTURE_ORDER.indexOf(a), ib = POSTURE_ORDER.indexOf(b);
      if (ia !== -1 && ib !== -1) return ia - ib;
      if (ia !== -1) return -1;
      if (ib !== -1) return 1;
      return a.localeCompare(b);
    })
    .map((k) => `${counts.get(k)} ${k}`)
    .join(", ");
}

export function buildExportRows(workloads: WorkloadView[], config: ClientConfig): ExportWorkloadRow[] {
  return workloads.map((w) => {
    const team = w.assigned ? config.teams[w.assigned] : null;
    return {
      workloadName: w.name,
      subscription: w.sub,
      supportTeam: team ? team.name : "Unassigned",
      contact: team ? team.contact : "Unknown",
      reviewStatus: w.status,
      confirmedAt: w.confirmed ?? "",
      classification: (w.classification && config.classification[w.classification]) || "Unknown",
      criticality: (w.criticality && config.criticality[w.criticality]) || "Unknown",
      resourceCount: w.members.length,
      publicNetworkExposure: summarizePublicNetworkExposure(w.members),
    };
  });
}

const WORKLOAD_COLUMNS: ReadonlyArray<readonly [keyof ExportWorkloadRow, string]> = [
  ["workloadName", "Workload name"], ["subscription", "Subscription"], ["supportTeam", "Support team"],
  ["contact", "Contact"], ["reviewStatus", "Review status"], ["confirmedAt", "Confirmed at (UTC)"],
  ["classification", "Data classification"], ["criticality", "Business impact"],
  ["resourceCount", "Resource count"], ["publicNetworkExposure", "Public network exposure"],
];

export const workloadsToCsv = (workloads: WorkloadView[], config: ClientConfig): string =>
  rowsToCsv(buildExportRows(workloads, config), WORKLOAD_COLUMNS);

export const workloadsToJson = (workloads: WorkloadView[], config: ClientConfig): string =>
  JSON.stringify(buildExportRows(workloads, config), null, 2);

export function downloadTextFile(content: string, filename: string, mimeType: string): void {
  const url = URL.createObjectURL(new Blob([content], { type: mimeType }));
  const link = document.createElement("a");
  link.href = url;
  link.download = filename;
  document.body.appendChild(link);
  link.click();
  document.body.removeChild(link);
  URL.revokeObjectURL(url);
}
