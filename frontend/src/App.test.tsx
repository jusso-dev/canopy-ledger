import { act, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { MemoryRouter, useLocation } from "react-router-dom";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { App, AppRoutes } from "./App";
import { api, ApiError } from "./api/client";
import type { SessionInfo, WorkloadsListResponse } from "./types/canopy";
import * as exportUtils from "./utils/export";

const sharedConfig: SessionInfo["config"] = {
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
};

const mockDemoOperatorSession: SessionInfo = {
  mode: "demo",
  actor: "demo-ops",
  isOperator: true,
  teams: [],
  csrfToken: "csrf-test",
  config: sharedConfig,
  demoActors: [
    { id: "demo-ops", label: "Operations", role: "operator" },
    {
      id: "demo-reviewer",
      label: "Finance Systems reviewer",
      role: "reviewer",
      team: "finance",
    },
  ],
};

const mockDemoReviewerSession: SessionInfo = {
  ...mockDemoOperatorSession,
  actor: "demo-reviewer",
  isOperator: false,
  teams: ["finance"],
};

const mockAzureReviewerSession: SessionInfo = {
  mode: "azure",
  actor: "oid-1234",
  displayName: "Jane Doe",
  userPrincipalName: "jane.doe@contoso.com",
  isOperator: false,
  teams: ["finance", "platform"],
  csrfToken: "csrf-azure",
  config: sharedConfig,
  demoActors: [],
};

const mockWorkloads: WorkloadsListResponse = {
  items: [
    {
      id: "payroll-id",
      name: "Payroll",
      sub: "11111111-1111-4111-8111-111111111111",
      revision: 123,
      signature: "sig-1",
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
    {
      id: "dns-id",
      name: "Core DNS",
      sub: "22222222-2222-4222-8222-222222222222",
      revision: 45,
      signature: "sig-2",
      team: "platform",
      classification: "internal",
      criticality: "high",
      confirmed: "2026-12-01T00:00:00+00:00",
      reviewer: "ops@example.org",
      exclusions: [],
      members: [
        {
          id: "/subscriptions/22222222-2222-4222-8222-222222222222/resourcegroups/dns/providers/microsoft.network/dnszones/core-zone",
          workload: "dns-id",
          name: "core-zone",
          kind: "Microsoft.Network/dnsZones",
          tags: { ownerTeam: "platform" },
          posture: "Disabled",
        },
      ],
      matches: [],
      evidence: { owner: { platform: 1 } },
      conflicts: [],
      suggestedOwner: "platform",
      suggestedClassification: "internal",
      suggestedCriticality: "high",
      assigned: "platform",
      status: "Confirmed",
    },
    {
      id: "sandbox-id",
      name: "Legacy Sandbox",
      sub: "22222222-2222-4222-8222-222222222222",
      revision: 12,
      signature: "sig-3",
      team: null,
      classification: null,
      criticality: null,
      confirmed: null,
      reviewer: null,
      exclusions: [],
      members: [],
      matches: [],
      evidence: {},
      conflicts: [],
      suggestedOwner: null,
      suggestedClassification: null,
      suggestedCriticality: null,
      assigned: null,
      status: "No confirmed owner",
    },
  ],
  query: "",
  queue: "",
  counts: {
    "No confirmed owner": 2,
    "Conflicting answers": 0,
    "Review overdue": 0,
    Confirmed: 1,
  },
  lastScan: "2026-12-02T06:00:00+00:00",
};

function LocationDisplay() {
  const location = useLocation();
  return <div data-testid="location-search">{location.search}</div>;
}

describe("Canopy Ledger React UI", () => {
  beforeEach(() => {
    vi.restoreAllMocks();
    vi.useRealTimers();
  });

  afterEach(() => {
    vi.useRealTimers();
  });

  it("renders workload register, queues, and demo role switcher for operators without Entra links", async () => {
    vi.spyOn(api, "listWorkloads").mockResolvedValue(mockWorkloads);

    render(
      <MemoryRouter initialEntries={["/"]}>
        <AppRoutes session={mockDemoOperatorSession} onSwitchActor={vi.fn()} />
      </MemoryRouter>
    );

    await waitFor(() => {
      expect(screen.getByRole("link", { name: "Payroll" })).toBeInTheDocument();
    });

    expect(screen.getByRole("link", { name: "Audit history" })).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Run scan" })).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Export CSV" })).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Export JSON" })).toBeInTheDocument();
    expect(screen.getByLabelText("Local demo role")).toBeInTheDocument();
    expect(screen.queryByRole("link", { name: "Sign out" })).not.toBeInTheDocument();
  });

  it("supports debounced search, instant submit, Clear, and queue filtering", async () => {
    const listSpy = vi.spyOn(api, "listWorkloads").mockResolvedValue(mockWorkloads);

    render(
      <MemoryRouter initialEntries={["/"]}>
        <AppRoutes session={mockDemoOperatorSession} onSwitchActor={vi.fn()} />
        <LocationDisplay />
      </MemoryRouter>
    );

    await waitFor(() => {
      expect(listSpy).toHaveBeenCalledWith("", "");
    });

    vi.useFakeTimers();
    const searchInput = screen.getByLabelText("Find a workload, resource or team");
    fireEvent.change(searchInput, { target: { value: "payroll" } });

    expect(screen.getByTestId("location-search")).toHaveTextContent("");

    await act(async () => {
      vi.advanceTimersByTime(260);
    });

    vi.useRealTimers();

    await waitFor(() => {
      expect(screen.getByTestId("location-search")).toHaveTextContent("?q=payroll");
      expect(listSpy).toHaveBeenCalledWith("payroll", "");
    });

    fireEvent.click(screen.getByRole("button", { name: /Confirmed 1/ }));
    await waitFor(() => {
      expect(screen.getByTestId("location-search")).toHaveTextContent(
        "?q=payroll&queue=Confirmed"
      );
      expect(listSpy).toHaveBeenCalledWith("payroll", "Confirmed");
    });

    fireEvent.click(screen.getByRole("button", { name: "Clear" }));
    await waitFor(() => {
      expect(screen.getByTestId("location-search")).toHaveTextContent("?queue=Confirmed");
      expect(listSpy).toHaveBeenCalledWith("", "Confirmed");
    });
  });

  it("filters workloads by subscription and support team facets synced to URL params and exports filtered rows", async () => {
    vi.spyOn(api, "listWorkloads").mockResolvedValue(mockWorkloads);
    const downloadSpy = vi
      .spyOn(exportUtils, "downloadTextFile")
      .mockImplementation(() => undefined);

    render(
      <MemoryRouter initialEntries={["/"]}>
        <AppRoutes session={mockDemoOperatorSession} onSwitchActor={vi.fn()} />
        <LocationDisplay />
      </MemoryRouter>
    );

    await waitFor(() => {
      expect(screen.getByRole("link", { name: "Payroll" })).toBeInTheDocument();
      expect(screen.getByRole("link", { name: "Core DNS" })).toBeInTheDocument();
      expect(screen.getByRole("link", { name: "Legacy Sandbox" })).toBeInTheDocument();
    });

    fireEvent.change(screen.getByLabelText("Subscription"), {
      target: { value: "22222222-2222-4222-8222-222222222222" },
    });

    expect(screen.getByTestId("location-search")).toHaveTextContent(
      "?sub=22222222-2222-4222-8222-222222222222"
    );
    expect(screen.queryByRole("link", { name: "Payroll" })).not.toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Core DNS" })).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Legacy Sandbox" })).toBeInTheDocument();

    fireEvent.change(screen.getByLabelText("Support team"), {
      target: { value: "unassigned" },
    });

    expect(screen.getByTestId("location-search")).toHaveTextContent(
      "?sub=22222222-2222-4222-8222-222222222222&team=unassigned"
    );
    expect(screen.queryByRole("link", { name: "Core DNS" })).not.toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Legacy Sandbox" })).toBeInTheDocument();

    fireEvent.click(screen.getByRole("button", { name: "Export CSV" }));
    expect(downloadSpy).toHaveBeenCalledTimes(1);
    const [csvContent, csvFilename, csvMime] = downloadSpy.mock.calls[0];
    expect(csvFilename).toMatch(/^canopy-workloads-\d{4}-\d{2}-\d{2}\.csv$/);
    expect(csvMime).toContain("text/csv");
    expect(csvContent).toContain("Legacy Sandbox");
    expect(csvContent).not.toContain("Payroll");
    expect(csvContent).not.toContain("Core DNS");

    fireEvent.click(screen.getByRole("button", { name: "Export JSON" }));
    expect(downloadSpy).toHaveBeenCalledTimes(2);
    const [jsonContent, jsonFilename, jsonMime] = downloadSpy.mock.calls[1];
    expect(jsonFilename).toMatch(/^canopy-workloads-\d{4}-\d{2}-\d{2}\.json$/);
    expect(jsonMime).toContain("application/json");
    const exportedJson = JSON.parse(jsonContent) as Array<{ workloadName: string }>;
    expect(exportedJson).toHaveLength(1);
    expect(exportedJson[0].workloadName).toBe("Legacy Sandbox");
  });

  it("hides operator export buttons for non-operator reviewers", async () => {
    vi.spyOn(api, "listWorkloads").mockResolvedValue(mockWorkloads);

    render(
      <MemoryRouter initialEntries={["/"]}>
        <AppRoutes session={mockDemoReviewerSession} onSwitchActor={vi.fn()} />
      </MemoryRouter>
    );

    await waitFor(() => {
      expect(screen.getByRole("link", { name: "Payroll" })).toBeInTheDocument();
    });

    expect(screen.queryByRole("button", { name: "Export CSV" })).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Export JSON" })).not.toBeInTheDocument();
  });

  it("distinguishes 401 and 403 on ApiError and renders Entra sign-in prompt on 401", async () => {
    const unauthorized = new ApiError(401, "Sign in required");
    const forbidden = new ApiError(403, "Not in tenant role list");
    expect(unauthorized.isUnauthorized).toBe(true);
    expect(unauthorized.isForbidden).toBe(false);
    expect(forbidden.isUnauthorized).toBe(false);
    expect(forbidden.isForbidden).toBe(true);

    vi.spyOn(api, "getSession").mockRejectedValue(unauthorized);

    render(<App />);

    await waitFor(() => {
      expect(screen.getByRole("heading", { name: "Sign in required" })).toBeInTheDocument();
    });

    const signInLink = screen.getByRole("link", {
      name: "Sign in with Microsoft Entra ID",
    });
    expect(signInLink.getAttribute("href")).toMatch(
      /^\/\.auth\/login\/aad\?post_login_redirect_uri=/
    );
  });

  it("renders actionable Access not granted view with Sign out link on 403", async () => {
    vi.spyOn(api, "getSession").mockRejectedValue(
      new ApiError(403, "User is not configured in Canopy Ledger")
    );

    render(<App />);

    await waitFor(() => {
      expect(screen.getByRole("heading", { name: "Access not granted" })).toBeInTheDocument();
    });

    expect(screen.getByText(/Contact IT Operations/i)).toBeInTheDocument();
    const signOutLink = screen.getByRole("link", { name: "Sign out" });
    expect(signOutLink).toHaveAttribute("href", "/.auth/logout");
  });

  it("renders azure header with display name, team badges, sign-out link, and session-expiry banner on 401", async () => {
    vi.spyOn(api, "listWorkloads").mockRejectedValueOnce(
      new ApiError(401, "Session expired")
    );

    render(
      <MemoryRouter initialEntries={["/"]}>
        <AppRoutes session={mockAzureReviewerSession} onSwitchActor={vi.fn()} />
      </MemoryRouter>
    );

    expect(screen.getByText("Jane Doe")).toBeInTheDocument();
    const teamsGroup = screen.getByLabelText("Assigned teams");
    expect(teamsGroup).toHaveTextContent("Finance Systems");
    expect(teamsGroup).toHaveTextContent("Platform Operations");
    expect(screen.getByRole("link", { name: "Sign out" })).toHaveAttribute(
      "href",
      "/.auth/logout"
    );
    expect(screen.queryByLabelText("Local demo role")).not.toBeInTheDocument();

    await waitFor(() => {
      expect(screen.getByText(/Session expired\./)).toBeInTheDocument();
    });

    const reauthLink = screen.getByRole("link", { name: "Sign in again" });
    expect(reauthLink.getAttribute("href")).toMatch(
      /^\/\.auth\/login\/aad\?post_login_redirect_uri=/
    );
  });

  it("falls back to userPrincipalName or actor when displayName is absent in azure mode", async () => {
    vi.spyOn(api, "listWorkloads").mockResolvedValue(mockWorkloads);

    const upnOnlySession: SessionInfo = {
      ...mockAzureReviewerSession,
      displayName: null,
      userPrincipalName: "fallback.user@contoso.com",
      teams: [],
    };

    const { rerender } = render(
      <MemoryRouter initialEntries={["/"]}>
        <AppRoutes session={upnOnlySession} onSwitchActor={vi.fn()} />
      </MemoryRouter>
    );

    await waitFor(() => {
      expect(screen.getByRole("link", { name: "Payroll" })).toBeInTheDocument();
    });
    expect(screen.getByText("fallback.user@contoso.com")).toBeInTheDocument();

    const actorOnlySession: SessionInfo = {
      ...upnOnlySession,
      userPrincipalName: null,
      actor: "oid-9999",
    };

    rerender(
      <MemoryRouter initialEntries={["/"]}>
        <AppRoutes session={actorOnlySession} onSwitchActor={vi.fn()} />
      </MemoryRouter>
    );

    await waitFor(() => {
      expect(screen.getByText("oid-9999")).toBeInTheDocument();
    });
  });

  it("supports instant search form submit without waiting for debounce", async () => {
    const listSpy = vi.spyOn(api, "listWorkloads").mockResolvedValue(mockWorkloads);

    render(
      <MemoryRouter initialEntries={["/"]}>
        <AppRoutes session={mockDemoOperatorSession} onSwitchActor={vi.fn()} />
        <LocationDisplay />
      </MemoryRouter>
    );

    await waitFor(() => {
      expect(listSpy).toHaveBeenCalledWith("", "");
    });

    const searchInput = screen.getByLabelText("Find a workload, resource or team");
    fireEvent.change(searchInput, { target: { value: "dns" } });
    fireEvent.click(screen.getByRole("button", { name: "Search" }));

    await waitFor(() => {
      expect(screen.getByTestId("location-search")).toHaveTextContent("?q=dns");
      expect(listSpy).toHaveBeenCalledWith("dns", "");
    });
  });

  it("lets operators run preflight diagnostics from the workload register", async () => {
    vi.spyOn(api, "listWorkloads").mockResolvedValue(mockWorkloads);
    vi.spyOn(api, "getPreflight").mockResolvedValue({
      status: "ok",
      mode: "demo",
      checkedAt: "2026-12-02T07:00:00+00:00",
      checks: [
        { name: "config", status: "ok", message: "Configuration is valid." },
        { name: "database", status: "ok", message: "Connected to sqlite ledger." },
      ],
    });

    render(
      <MemoryRouter initialEntries={["/"]}>
        <AppRoutes session={mockDemoOperatorSession} onSwitchActor={vi.fn()} />
      </MemoryRouter>
    );

    await waitFor(() => {
      expect(screen.getByRole("button", { name: "Preflight check" })).toBeInTheDocument();
    });

    fireEvent.click(screen.getByRole("button", { name: "Preflight check" }));

    await waitFor(() => {
      expect(screen.getByRole("heading", { name: "Preflight diagnostics" })).toBeInTheDocument();
      expect(screen.getByText("Connected to sqlite ledger.")).toBeInTheDocument();
    });
  });
});
