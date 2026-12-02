import { render, screen, waitFor } from "@testing-library/react";
import { MemoryRouter } from "react-router-dom";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { AppRoutes } from "./App";
import { api } from "./api/client";
import type { SessionInfo, WorkloadsListResponse } from "./types/canopy";

const mockSession: SessionInfo = {
  mode: "demo",
  actor: "demo-ops",
  isOperator: true,
  teams: [],
  csrfToken: "csrf-test",
  config: {
    reviewDays: 90,
    tagKeys: {
      owner: "ownerTeam",
      classification: "dataClassification",
      criticality: "businessCriticality",
    },
    teams: {
      finance: { name: "Finance Systems", contact: "finance@example.org" },
      platform: { name: "Platform Operations", contact: "platform@example.org" },
    },
    classification: {
      public: "Public information",
      internal: "Internal information",
      confidential: "Personal or confidential information",
    },
    criticality: {
      low: "Work can wait",
      medium: "A team is disrupted",
      high: "A critical business service stops",
    },
  },
  demoActors: [
    { id: "demo-ops", label: "Operations", role: "operator" },
    { id: "demo-reviewer", label: "Finance Systems reviewer", role: "reviewer", team: "finance" },
  ],
};

const mockWorkloads: WorkloadsListResponse = {
  items: [
    {
      id: "payroll-id",
      name: "Payroll",
      sub: "11111111-1111-4111-8111-111111111111",
      revision: 123,
      signature: "sig",
      team: null,
      classification: null,
      criticality: null,
      confirmed: null,
      reviewer: null,
      exclusions: [],
      members: [
        {
          id: "/subscriptions/11111111-1111-4111-8111-111111111111/resourcegroups/payroll/providers/microsoft.web/sites/payroll-web",
          workload: "payroll-id",
          name: "payroll-web",
          kind: "Microsoft.Web/sites",
          tags: { ownerTeam: "finance" },
          posture: "Enabled",
        },
      ],
      matches: [],
      evidence: { owner: { finance: 2 } },
      conflicts: [],
      suggestedOwner: "finance",
      suggestedClassification: "confidential",
      suggestedCriticality: "high",
      assigned: "finance",
      status: "No confirmed owner",
    },
  ],
  query: "",
  queue: "",
  counts: {
    "No confirmed owner": 1,
    "Conflicting answers": 0,
    "Review overdue": 0,
    Confirmed: 0,
  },
  lastScan: "2026-12-02T06:00:00+00:00",
};

describe("Canopy Ledger React UI", () => {
  beforeEach(() => {
    vi.restoreAllMocks();
  });

  it("renders workload register, queues, and demo role switcher for operators", async () => {
    vi.spyOn(api, "listWorkloads").mockResolvedValue(mockWorkloads);

    render(
      <MemoryRouter initialEntries={["/"]}>
        <AppRoutes session={mockSession} onSwitchActor={vi.fn()} />
      </MemoryRouter>
    );

    await waitFor(() => {
      expect(screen.getByRole("link", { name: "Payroll" })).toBeInTheDocument();
    });

    expect(screen.getByRole("link", { name: "Audit history" })).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Run scan" })).toBeInTheDocument();
    expect(screen.getByLabelText("Local demo role")).toBeInTheDocument();
  });
});
