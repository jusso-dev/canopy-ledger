import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { MemoryRouter, Route, Routes } from "react-router-dom";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { api } from "../api/client";
import type {
  ApplyPlanResponse,
  PlanPreviewResponse,
  SessionInfo,
  WorkloadView,
} from "../types/canopy";
import { TagPlanPage } from "./TagPlanPage";

const operatorSession: SessionInfo = {
  mode: "demo",
  actor: "demo-ops",
  isOperator: true,
  teams: [],
  csrfToken: "csrf-ops",
  config: {
    reviewDays: 90,
    tagKeys: {
      owner: "ownerTeam",
      classification: "dataClassification",
      criticality: "businessCriticality",
    },
    teams: {
      finance: { name: "Finance Systems", contact: "finance@example.org" },
    },
    classification: { confidential: "Personal or confidential information" },
    criticality: { high: "A critical business service stops" },
  },
  demoActors: [],
};

const sampleWorkload: WorkloadView = {
  id: "payroll-id",
  name: "Payroll",
  sub: "11111111-1111-4111-8111-111111111111",
  revision: 10,
  signature: "sig",
  team: "finance",
  classification: "confidential",
  criticality: "high",
  confirmed: "2026-12-01T00:00:00+00:00",
  reviewer: "alice@example.org",
  exclusions: [],
  members: [],
  matches: [],
  evidence: {},
  conflicts: [],
  suggestedOwner: "finance",
  suggestedClassification: "confidential",
  suggestedCriticality: "high",
  assigned: "finance",
  status: "Confirmed",
};

const writableResourceId =
  "/subscriptions/11111111-1111-4111-8111-111111111111/resourcegroups/payroll/providers/microsoft.web/sites/payroll-web";
const unavailableResourceId =
  "/subscriptions/11111111-1111-4111-8111-111111111111/resourcegroups/payroll/providers/microsoft.sql/servers/payroll-sql";

function renderTagPlan() {
  return render(
    <MemoryRouter initialEntries={["/w/payroll-id/plan"]}>
      <Routes>
        <Route path="/w/:wid/plan" element={<TagPlanPage session={operatorSession} />} />
        <Route path="/audit" element={<div>Audit Page</div>} />
      </Routes>
    </MemoryRouter>
  );
}

describe("TagPlanPage", () => {
  beforeEach(() => {
    vi.restoreAllMocks();
  });

  it("renders preview diff table, unavailable resource handling, and apply outcomes", async () => {
    const previewResponse: PlanPreviewResponse = {
      planId: "plan-123",
      workload: sampleWorkload,
      entries: [
        {
          id: writableResourceId,
          changes: {
            ownerTeam: [null, "finance"],
            dataClassification: ["internal", "confidential"],
          },
        },
        {
          id: unavailableResourceId,
          unavailable: "AuthorizationFailed",
        },
      ],
    };

    const applyResponse: ApplyPlanResponse = {
      planId: "plan-123",
      workload: sampleWorkload,
      results: [
        { resourceId: writableResourceId, state: "Applied" },
        { resourceId: unavailableResourceId, state: "Skipped" },
      ],
    };

    vi.spyOn(api, "previewPlan").mockResolvedValue(previewResponse);
    const applySpy = vi.spyOn(api, "applyPlan").mockResolvedValue(applyResponse);

    renderTagPlan();

    await waitFor(() => {
      expect(screen.getByRole("heading", { name: "Tag change preview" })).toBeInTheDocument();
    });

    expect(screen.getByText("ownerTeam")).toBeInTheDocument();
    expect(screen.getByText("Absent")).toBeInTheDocument();
    expect(screen.getByText("finance")).toBeInTheDocument();
    expect(screen.getByText("dataClassification")).toBeInTheDocument();
    expect(screen.getByText("internal")).toBeInTheDocument();
    expect(screen.getByText("confidential")).toBeInTheDocument();

    expect(
      screen.getByText(/Tag values unavailable \(AuthorizationFailed\)\. This resource will be skipped\./)
    ).toBeInTheDocument();

    const applyButton = screen.getByRole("button", { name: "Apply to 1 resource(s)" });
    fireEvent.click(applyButton);

    await waitFor(() => {
      expect(applySpy).toHaveBeenCalledWith("plan-123");
      expect(screen.getByRole("heading", { name: "Tag change results" })).toBeInTheDocument();
    });

    expect(screen.getByText("Applied")).toBeInTheDocument();
    expect(screen.getByText("Skipped")).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "View audit history" })).toHaveAttribute(
      "href",
      "/audit"
    );
  });

  it("renders empty-state message when all resources already match", async () => {
    vi.spyOn(api, "previewPlan").mockResolvedValue({
      planId: "plan-empty",
      workload: sampleWorkload,
      entries: [],
    });

    renderTagPlan();

    await waitFor(() => {
      expect(
        screen.getByText("All included resources already match the confirmed answers.")
      ).toBeInTheDocument();
    });

    expect(screen.queryByRole("button", { name: /Apply to/ })).not.toBeInTheDocument();
  });
});
