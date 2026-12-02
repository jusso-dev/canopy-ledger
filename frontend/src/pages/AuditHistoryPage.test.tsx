import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { api } from "../api/client";
import type { SessionInfo } from "../types/canopy";
import { AuditHistoryPage } from "./AuditHistoryPage";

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
    teams: {},
    classification: {},
    criticality: {},
  },
  demoActors: [],
};

describe("AuditHistoryPage", () => {
  beforeEach(() => {
    vi.restoreAllMocks();
  });

  it("renders audit entries and paginates with Older events", async () => {
    const getAuditSpy = vi
      .spyOn(api, "getAudit")
      .mockResolvedValueOnce({
        rows: [
          {
            seq: 20,
            at: "2026-12-02T06:00:00+00:00",
            actor: "alice@example.org",
            event: "review.confirm",
            workload: "payroll-id",
            detail: "Confirmed owner=finance classification=confidential",
          },
          {
            seq: 19,
            at: "2026-12-02T05:00:00+00:00",
            actor: "system",
            event: "inventory.scan",
            workload: null,
            detail: "Discovered 12 resources",
          },
        ],
        hasMore: true,
        nextBefore: 19,
      })
      .mockResolvedValueOnce({
        rows: [
          {
            seq: 18,
            at: "2026-12-01T12:00:00+00:00",
            actor: "bob@example.org",
            event: "plan.apply",
            workload: "billing-id",
            detail: "Applied 2 resources",
          },
        ],
        hasMore: false,
        nextBefore: null,
      });

    render(<AuditHistoryPage session={operatorSession} />);

    await waitFor(() => {
      expect(screen.getByText("review.confirm")).toBeInTheDocument();
    });

    expect(screen.getByText("payroll-id")).toBeInTheDocument();
    expect(screen.getByText("Inventory")).toBeInTheDocument();
    expect(screen.getByText("Discovered 12 resources")).toBeInTheDocument();

    const olderButton = screen.getByRole("button", { name: "Older events" });
    fireEvent.click(olderButton);

    await waitFor(() => {
      expect(getAuditSpy).toHaveBeenNthCalledWith(2, 19);
      expect(screen.getByText("plan.apply")).toBeInTheDocument();
      expect(screen.getByText("billing-id")).toBeInTheDocument();
    });

    expect(screen.queryByRole("button", { name: "Older events" })).not.toBeInTheDocument();
  });
});
