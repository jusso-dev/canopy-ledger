import type {
  ApplyPlanResponse,
  AuditResponse,
  NotifyResponse,
  PlanPreviewResponse,
  PreflightReport,
  ReviewPayload,
  ScanResponse,
  SessionInfo,
  ThreatLandscapeResponse,
  WorkloadsListResponse,
  WorkloadView,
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

type UnauthorizedListener = () => void;
const unauthorizedListeners = new Set<UnauthorizedListener>();

export function subscribeUnauthorized(listener: UnauthorizedListener): () => void {
  unauthorizedListeners.add(listener);
  return () => {
    unauthorizedListeners.delete(listener);
  };
}

export function notifyUnauthorized(): void {
  for (const listener of unauthorizedListeners) {
    listener();
  }
}

let csrfToken = "";

export function setCsrfToken(token: string): void {
  csrfToken = token;
}

async function request<T>(path: string, init?: RequestInit): Promise<T> {
  const headers = new Headers(init?.headers);
  if (init?.method && init.method !== "GET" && init.method !== "HEAD") {
    headers.set("Content-Type", "application/json");
    if (csrfToken) {
      headers.set("X-CSRF-Token", csrfToken);
    }
  }

  const response = await fetch(path, {
    credentials: "same-origin",
    ...init,
    headers,
  });

  const text = await response.text();
  let parsed: unknown = null;
  if (text) {
    try {
      parsed = JSON.parse(text);
    } catch {
      parsed = null;
    }
  }

  if (!response.ok) {
    const message =
      parsed && typeof parsed === "object" && "error" in parsed && typeof (parsed as { error: unknown }).error === "string"
        ? (parsed as { error: string }).error
        : `Request failed with HTTP ${response.status}`;
    const error = new ApiError(response.status, message);
    if (error.isUnauthorized) {
      notifyUnauthorized();
    }
    throw error;
  }

  return parsed as T;
}

export const api = {
  async getSession(): Promise<SessionInfo> {
    const session = await request<SessionInfo>("/api/session");
    setCsrfToken(session.csrfToken);
    return session;
  },

  async switchDemoActor(actor: string): Promise<SessionInfo> {
    const session = await request<SessionInfo>("/api/demo/actor", {
      method: "POST",
      body: JSON.stringify({ actor }),
    });
    setCsrfToken(session.csrfToken);
    return session;
  },

  async listWorkloads(q?: string, queue?: string): Promise<WorkloadsListResponse> {
    const params = new URLSearchParams();
    if (q) params.set("q", q);
    if (queue) params.set("queue", queue);
    const qs = params.toString();
    return request<WorkloadsListResponse>(`/api/workloads${qs ? `?${qs}` : ""}`);
  },

  async getWorkload(wid: string): Promise<WorkloadView> {
    return request<WorkloadView>(`/api/workloads/${encodeURIComponent(wid)}`);
  },

  async submitReview(wid: string, payload: ReviewPayload): Promise<WorkloadView> {
    return request<WorkloadView>(`/api/workloads/${encodeURIComponent(wid)}/review`, {
      method: "POST",
      body: JSON.stringify(payload),
    });
  },

  async previewPlan(wid: string): Promise<PlanPreviewResponse> {
    return request<PlanPreviewResponse>(`/api/workloads/${encodeURIComponent(wid)}/preview`, {
      method: "POST",
      body: JSON.stringify({}),
    });
  },

  async applyPlan(pid: string): Promise<ApplyPlanResponse> {
    return request<ApplyPlanResponse>(`/api/plans/${encodeURIComponent(pid)}/apply`, {
      method: "POST",
      body: JSON.stringify({}),
    });
  },

  async getAudit(before?: number): Promise<AuditResponse> {
    const qs = before !== undefined ? `?before=${before}` : "";
    return request<AuditResponse>(`/api/audit${qs}`);
  },

  async runScan(): Promise<ScanResponse> {
    return request<ScanResponse>("/api/ops/scan", {
      method: "POST",
      body: JSON.stringify({}),
    });
  },

  async runNotify(): Promise<NotifyResponse> {
    return request<NotifyResponse>("/api/ops/notify", {
      method: "POST",
      body: JSON.stringify({}),
    });
  },

  async getPreflight(): Promise<PreflightReport> {
    return request<PreflightReport>("/api/ops/preflight");
  },

  async getThreatLandscape(): Promise<ThreatLandscapeResponse> {
    return request<ThreatLandscapeResponse>("/api/threats");
  },
};
