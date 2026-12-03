import type { CatalogEntry, ClientConfig } from "../types/canopy";
import { describeVulnerabilities, runtimeLabel } from "../components/RiskBadges";
import { downloadTextFile, escapeCsvCell } from "./export";

export { downloadTextFile };

export interface CatalogFilters {
  team: string;
  risk: string;
  exposure: string;
  stack: string;
}

export function filterCatalog(entries: CatalogEntry[], f: CatalogFilters): CatalogEntry[] {
  return entries.filter((e) => {
    if (f.risk !== "all" && e.risk.level !== f.risk) return false;
    if (f.exposure !== "all" && e.compute.network.exposure !== f.exposure) return false;
    if (f.stack !== "all" && !e.compute.runtimes.some((r) => r.stack === f.stack)) return false;
    if (f.team !== "all") {
      if (f.team === "unassigned" ? e.team !== null : e.team !== f.team) return false;
    }
    return true;
  });
}

export interface CatalogExportRow {
  resource: string;
  resourceId: string;
  hosting: string;
  os: string;
  workload: string;
  supportTeam: string;
  runtimes: string;
  lifecycle: string;
  vulnerabilities: string;
  knownExploited: number;
  exposure: string;
  networkPaths: string;
  images: string;
  risk: string;
  riskReasons: string;
}

export function buildCatalogRows(entries: CatalogEntry[], config: ClientConfig): CatalogExportRow[] {
  return entries.map((e) => ({
    resource: e.name,
    resourceId: e.resourceId,
    hosting: e.compute.hostingKind,
    os: e.compute.os ?? "",
    workload: e.workloadName,
    supportTeam: e.team && config.teams[e.team] ? config.teams[e.team].name : "Unassigned",
    runtimes: e.compute.runtimes.map(runtimeLabel).join("; "),
    lifecycle: e.compute.runtimes
      .map((r) => `${runtimeLabel(r)}: ${r.lifecycle?.status ?? "Unknown"}${r.lifecycle?.eolDate ? ` (${r.lifecycle.eolDate})` : ""}`)
      .join("; "),
    vulnerabilities: e.compute.runtimes
      .map((r) => `${runtimeLabel(r)}: ${describeVulnerabilities(r.vulnerabilities)}`)
      .join("; "),
    knownExploited: e.compute.runtimes.reduce((sum, r) => sum + (r.vulnerabilities?.kev ?? 0), 0),
    exposure: e.compute.network.exposure,
    networkPaths: e.compute.network.paths.join("; "),
    images: e.compute.images.join("; "),
    risk: e.risk.level,
    riskReasons: e.risk.reasons.join("; "),
  }));
}

const HEADERS: Array<[keyof CatalogExportRow, string]> = [
  ["resource", "Resource"],
  ["resourceId", "Resource ID"],
  ["hosting", "Hosting"],
  ["os", "OS"],
  ["workload", "Workload"],
  ["supportTeam", "Support team"],
  ["runtimes", "Runtimes"],
  ["lifecycle", "Support lifecycle"],
  ["vulnerabilities", "Known vulnerabilities"],
  ["knownExploited", "Known exploited (KEV)"],
  ["exposure", "Network exposure"],
  ["networkPaths", "Network paths"],
  ["images", "Container images"],
  ["risk", "Risk"],
  ["riskReasons", "Risk reasons"],
];

export function catalogToCsv(entries: CatalogEntry[], config: ClientConfig): string {
  const rows = buildCatalogRows(entries, config);
  return [
    HEADERS.map(([, h]) => escapeCsvCell(h)).join(","),
    ...rows.map((row) => HEADERS.map(([k]) => escapeCsvCell(row[k])).join(",")),
  ].join("\r\n");
}

export function catalogToJson(entries: CatalogEntry[], config: ClientConfig): string {
  return JSON.stringify(buildCatalogRows(entries, config), null, 2);
}
