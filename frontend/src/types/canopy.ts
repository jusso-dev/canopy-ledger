export interface TeamInfo {
  name: string;
  contact: string;
}

export interface TagKeys {
  owner: string;
  classification: string;
  criticality: string;
}

export interface ClientConfig {
  reviewDays: number;
  tagKeys: TagKeys;
  teams: Record<string, TeamInfo>;
  classification: Record<string, string>;
  criticality: Record<string, string>;
}

export interface DemoActorOption {
  id: string;
  label: string;
  role: "operator" | "reviewer";
  team?: string;
}

export interface SessionInfo {
  mode: "demo" | "azure";
  actor: string;
  displayName?: string | null;
  userPrincipalName?: string | null;
  isOperator: boolean;
  teams: string[];
  csrfToken: string;
  config: ClientConfig;
  demoActors: DemoActorOption[];
}

export interface PostureDetails {
  publicNetworkAccess: string;
  privateEndpointCount: number | null;
  networkAclDefaultAction: string;
  defenderRecommendations: number | null;
  provenance: string[];
}

export type LifecycleState = "Supported" | "Ending soon" | "End of life" | "Unknown";

export interface LifecycleStatus {
  label: string;
  status: LifecycleState;
  cycle?: string | null;
  eolDate?: string | null;
  latestPatch?: string | null;
}

export interface VulnerabilityRef {
  id: string;
  title: string;
  severity: "critical" | "high" | "medium" | "low" | "unknown";
  cvss?: number | null;
  kev: boolean;
  exploit: boolean;
  fixedIn: string[];
  url?: string | null;
}

export interface VulnerabilitySummary {
  source: string;
  status: "checked" | "not covered" | "unavailable" | "disabled";
  checkedVersion?: string | null;
  assumedPatch: boolean;
  asOf?: string | null;
  total: number;
  critical: number;
  high: number;
  kev: number;
  exploited: number;
  top: VulnerabilityRef[];
}

export interface RuntimeRef {
  stack: string;
  version: string;
  raw: string;
  lifecycle?: LifecycleStatus | null;
  vulnerabilities?: VulnerabilitySummary | null;
}

export type ExposureClass =
  | "Internet (direct)"
  | "Internet (IP restricted)"
  | "Internet via gateway"
  | "Private"
  | "Unknown";

export interface NetworkProfile {
  exposure: ExposureClass;
  httpsOnly?: boolean | null;
  minTlsVersion?: string | null;
  ftpsState?: string | null;
  ipRestrictionCount?: number | null;
  allowsAllIps?: boolean | null;
  vnetSubnetId?: string | null;
  publicIp?: boolean | null;
  ingressGateways: string[];
  paths: string[];
}

export interface ComputeProfile {
  hostingKind: string;
  os?: string | null;
  plan?: string | null;
  identity?: string | null;
  runtimes: RuntimeRef[];
  images: string[];
  network: NetworkProfile;
  provenance: string[];
}

export type RiskLevel = "Critical" | "High" | "Medium" | "Low" | "None";

export interface WorkloadRisk {
  level: RiskLevel;
  reasons: string[];
}

export interface ResourceRecord {
  id: string;
  workload: string;
  name: string;
  kind: string;
  tags: Record<string, string>;
  posture: string;
  postureDetails?: PostureDetails | null;
  compute?: ComputeProfile | null;
}

export interface WorkloadView {
  id: string;
  name: string;
  sub: string;
  revision: number;
  signature: string;
  team: string | null;
  classification: string | null;
  criticality: string | null;
  confirmed: string | null;
  reviewer: string | null;
  exclusions: string[];
  members: ResourceRecord[];
  matches: ResourceRecord[];
  evidence: Record<string, Record<string, number>>;
  conflicts: string[];
  suggestedOwner: string | null;
  suggestedClassification: string | null;
  suggestedCriticality: string | null;
  assigned: string | null;
  status: string;
  risk?: WorkloadRisk | null;
}

export interface WorkloadsListResponse {
  items: WorkloadView[];
  query: string;
  queue: string;
  counts: Record<string, number>;
  lastScan: string | null;
}

export interface PlanEntry {
  id: string;
  unavailable?: string;
  changes?: Record<string, [string | null, string]>;
  expected?: Record<string, string | null>;
}

export interface PlanPreviewResponse {
  planId: string;
  workload: WorkloadView;
  entries: PlanEntry[];
}

export interface ApplyOutcome {
  resourceId: string;
  state: string;
}

export interface ApplyPlanResponse {
  planId: string;
  workload: WorkloadView;
  results: ApplyOutcome[];
}

export interface AuditEntry {
  seq: number;
  at: string;
  actor: string;
  event: string;
  workload: string | null;
  detail: string;
}

export interface AuditResponse {
  rows: AuditEntry[];
  hasMore: boolean;
  nextBefore: number | null;
}

export interface ReviewPayload {
  action: "confirm" | "redirect";
  revision: number;
  team?: string;
  classification?: string;
  criticality?: string;
  exclude?: string[];
}

export interface ScanResponse {
  resourcesDiscovered: number;
  scannedAt: string;
}

export interface NotifyResponse {
  results: Array<{ workloadId: string; state: string }>;
  notifiedAt: string;
}

export interface PreflightCheck {
  name: string;
  status: "ok" | "warning" | "error";
  message: string;
  details?: unknown;
}

export interface PreflightReport {
  status: "ok" | "warning" | "error";
  mode: string;
  checkedAt: string;
  checks: PreflightCheck[];
}

export interface CatalogEntry {
  resourceId: string;
  name: string;
  kind: string;
  workloadId: string;
  workloadName: string;
  subscription: string;
  team: string | null;
  criticality: string | null;
  compute: ComputeProfile;
  risk: WorkloadRisk;
}

export interface RuntimeGroup {
  stack: string;
  label: string;
  version: string;
  lifecycle?: LifecycleStatus | null;
  vulnerabilities?: VulnerabilitySummary | null;
  resourceCount: number;
  internetExposedCount: number;
  workloads: string[];
}

export interface TopVulnerability {
  vulnerability: VulnerabilityRef;
  runtimes: string[];
  resourceCount: number;
  internetExposedCount: number;
}

export interface ThreatLandscapeSummary {
  computeResources: number;
  internetExposed: number;
  endOfLifeRuntimes: number;
  endingSoonRuntimes: number;
  knownExploited: number;
  criticalOrHigh: number;
  riskCounts: Record<RiskLevel, number>;
  exposure: Record<ExposureClass, number>;
}

export interface ThreatLandscapeResponse {
  summary: ThreatLandscapeSummary;
  runtimes: RuntimeGroup[];
  topVulnerabilities: TopVulnerability[];
  resources: CatalogEntry[];
  sources: Record<string, string | null>;
  lastScan: string | null;
}
