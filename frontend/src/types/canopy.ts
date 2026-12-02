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

export interface ResourceRecord {
  id: string;
  workload: string;
  name: string;
  kind: string;
  tags: Record<string, string>;
  posture: string;
  postureDetails?: PostureDetails | null;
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
