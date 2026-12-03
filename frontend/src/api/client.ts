import type {
  ApplyPlanResponse, AuditResponse, NotifyResponse, PlanPreviewResponse, PreflightReport,
  ReviewPayload, ScanResponse, SessionInfo, ThreatLandscapeResponse, WorkloadsListResponse, WorkloadView,
} from "../types/canopy";

export class ApiError extends Error {
  status: number;
  readonly isUnauthorized: boolean;
  readonly isForbidden: boolean;

  constructor(status: number, message: string) {
    super(message);
    this.name = "ApiError";
    this.status = status;
    this.isUnauthorized = status === 401;
    this.isForbidden = status === 403;
  }
}

const unauthorizedListeners = new Set<() => void>();
export function subscribeUnauthorized(listener: () => void): () => void {
  unauthorizedListeners.add(listener);
  return () => { unauthorizedListeners.delete(listener); };
}
export function notifyUnauthorized(): void { unauthorizedListeners.forEach((l) => l()); }
export function handleApiError(err: unknown, fallback: string): string {
  if (err instanceof ApiError) {
    if (err.isUnauthorized) notifyUnauthorized();
    return err.message;
  }
  return fallback;
}

let csrfToken = "";
export function setCsrfToken(token: string): void { csrfToken = token; }

async function request<T>(path: string, init?: RequestInit): Promise<T> {
  const headers = new Headers(init?.headers);
  if (init?.method && init.method !== "GET" && init.method !== "HEAD") {
    headers.set("Content-Type", "application/json");
    if (csrfToken) headers.set("X-CSRF-Token", csrfToken);
  }
  const response = await fetch(path, { credentials: "same-origin", ...init, headers });
  const text = await response.text();
  let parsed: unknown = null;
  if (text) { try { parsed = JSON.parse(text); } catch { parsed = null; } }

  if (!response.ok) {
    const msg = parsed && typeof parsed === "object" && "error" in parsed && typeof (parsed as { error: unknown }).error === "string"
      ? (parsed as { error: string }).error : `Request failed with HTTP ${response.status}`;
    const error = new ApiError(response.status, msg);
    if (error.isUnauthorized) notifyUnauthorized();
    throw error;
  }
  return parsed as T;
}

const post = <T>(path: string, body: unknown = {}) =>
  request<T>(path, { method: "POST", body: JSON.stringify(body) });

export const api = {
  async getSession(): Promise<SessionInfo> {
    const s = await request<SessionInfo>("/api/session");
    setCsrfToken(s.csrfToken);
    return s;
  },
  async switchDemoActor(actor: string): Promise<SessionInfo> {
    const s = await post<SessionInfo>("/api/demo/actor", { actor });
    setCsrfToken(s.csrfToken);
    return s;
  },
  listWorkloads(q?: string, queue?: string): Promise<WorkloadsListResponse> {
    const p = new URLSearchParams();
    if (q) p.set("q", q);
    if (queue) p.set("queue", queue);
    const qs = p.toString();
    return request<WorkloadsListResponse>(`/api/workloads${qs ? `?${qs}` : ""}`);
  },
  getWorkload: (wid: string) => request<WorkloadView>(`/api/workloads/${encodeURIComponent(wid)}`),
  submitReview: (wid: string, payload: ReviewPayload) => post<WorkloadView>(`/api/workloads/${encodeURIComponent(wid)}/review`, payload),
  previewPlan: (wid: string) => post<PlanPreviewResponse>(`/api/workloads/${encodeURIComponent(wid)}/preview`),
  applyPlan: (pid: string) => post<ApplyPlanResponse>(`/api/plans/${encodeURIComponent(pid)}/apply`),
  getAudit: (before?: number) => request<AuditResponse>(`/api/audit${before !== undefined ? `?before=${before}` : ""}`),
  runScan: () => post<ScanResponse>("/api/ops/scan"),
  runNotify: () => post<NotifyResponse>("/api/ops/notify"),
  getPreflight: () => request<PreflightReport>("/api/ops/preflight"),
  getThreatLandscape: () => request<ThreatLandscapeResponse>("/api/threats"),
};
