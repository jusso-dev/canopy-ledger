import { fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { MemoryRouter, Route, Routes } from "react-router-dom";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { api } from "../api/client";
import type { SessionInfo, WorkloadView } from "../types/canopy";
import { WorkloadDetailPage } from "./WorkloadDetailPage";

const baseConfig: SessionInfo["config"] = {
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

const reviewerSession: SessionInfo = {
  mode: "demo",
  actor: "demo-reviewer",
  isOperator: false,
  teams: ["finance"],
  csrfToken: "csrf-rev",
  config: baseConfig,
  demoActors: [],
};

const operatorSession: SessionInfo = {
  mode: "demo",
  actor: "demo-ops",
  isOperator: true,
  teams: [],
  csrfToken: "csrf-ops",
  config: baseConfig,
  demoActors: [],
};

const resourceOneId =
  "/subscriptions/11111111-1111-4111-8111-111111111111/resourcegroups/payroll/providers/microsoft.web/sites/payroll-web";
const resourceTwoId =
  "/subscriptions/11111111-1111-4111-8111-111111111111/resourcegroups/payroll/providers/microsoft.sql/servers/payroll-sql";

const mockWorkload: WorkloadView = {
  id: "payroll-id",
  name: "Payroll",
  sub: "11111111-1111-4111-8111-111111111111",
  revision: 42,
  signature: "sig-payroll",
  team: "finance",
  classification: null,
  criticality: null,
  confirmed: null,
  reviewer: null,
  exclusions: [],
  members: [
    {
      id: resourceOneId,
      workload: "payroll-id",
      name: "payroll-web",
      kind: "Microsoft.Web/sites",
      tags: { ownerTeam: "finance" },
      posture: "Enabled",
    },
    {
      id: resourceTwoId,
      workload: "payroll-id",
      name: "payroll-sql",
      kind: "Microsoft.Sql/servers",
      tags: { ownerTeam: "finance" },
      posture: "Disabled",
    },
  ],
  matches: [],
  evidence: {
    owner: { finance: 2 },
    classification: { confidential: 1 },
    criticality: {},
  },
  conflicts: [],
  suggestedOwner: "finance",
  suggestedClassification: "confidential",
  suggestedCriticality: "high",
  assigned: "finance",
  status: "No confirmed owner",
};

function renderDetail(session: SessionInfo, initialPath = "/w/payroll-id") {
  return render(
    <MemoryRouter initialEntries={[initialPath]}>
      <Routes>
        <Route path="/" element={<div>Register Home</div>} />
        <Route path="/w/:wid" element={<WorkloadDetailPage session={session} />} />
        <Route path="/w/:wid/plan" element={<div>Tag Plan View</div>} />
      </Routes>
    </MemoryRouter>
  );
}

describe("WorkloadDetailPage", () => {
  beforeEach(() => {
    vi.restoreAllMocks();
  });

  it("renders ownership details, Copy ID button, and Azure Portal links", async () => {
    vi.spyOn(api, "getWorkload").mockResolvedValue(mockWorkload);
    const writeText = vi.fn().mockResolvedValue(undefined);
    Object.defineProperty(navigator, "clipboard", {
      value: { writeText },
      configurable: true,
    });

    renderDetail(reviewerSession);

    await waitFor(() => {
      expect(screen.getByRole("heading", { name: "Payroll" })).toBeInTheDocument();
    });

    expect(screen.getByText("Finance Systems")).toBeInTheDocument();
    expect(screen.getByText("finance@example.org")).toBeInTheDocument();
    expect(screen.getByText("Requires confirmation")).toBeInTheDocument();
    expect(screen.getByText(/finance \(2\)/)).toBeInTheDocument();

    const firstRow = screen.getByText("payroll-web").closest("tr");
    expect(firstRow).not.toBeNull();
    const copyButton = within(firstRow!).getByRole("button", { name: "Copy ID" });
    fireEvent.click(copyButton);

    await waitFor(() => {
      expect(writeText).toHaveBeenCalledWith(resourceOneId);
      expect(within(firstRow!).getByRole("button", { name: "Copied!" })).toBeInTheDocument();
    });

    const portalLink = within(firstRow!).getByRole("link", { name: /Azure Portal/i });
    expect(portalLink).toHaveAttribute(
      "href",
      `https://portal.azure.com/#resource${resourceOneId}`
    );
    expect(portalLink).toHaveAttribute("target", "_blank");
    expect(portalLink).toHaveAttribute("rel", "noopener noreferrer");
  });

  it("allows assigned reviewer to toggle exclusions and confirm workload", async () => {
    vi.spyOn(api, "getWorkload").mockResolvedValue(mockWorkload);
    const confirmedWorkload: WorkloadView = {
      ...mockWorkload,
      revision: 43,
      classification: "internal",
      criticality: "medium",
      confirmed: "2026-12-02T07:00:00+00:00",
      reviewer: "demo-reviewer",
      exclusions: [resourceTwoId],
      status: "Confirmed",
    };
    const submitSpy = vi.spyOn(api, "submitReview").mockResolvedValue(confirmedWorkload);

    renderDetail(reviewerSession);

    await waitFor(() => {
      expect(screen.getByRole("heading", { name: "Team review" })).toBeInTheDocument();
    });

    fireEvent.click(screen.getByLabelText("Exclude payroll-sql"));
    fireEvent.change(screen.getByLabelText("What data does this workload handle?"), {
      target: { value: "internal" },
    });
    fireEvent.change(screen.getByLabelText("What happens if it goes offline?"), {
      target: { value: "medium" },
    });
    fireEvent.click(screen.getByRole("button", { name: "Confirm workload" }));

    await waitFor(() => {
      expect(submitSpy).toHaveBeenCalledWith("payroll-id", {
        action: "confirm",
        revision: 42,
        classification: "internal",
        criticality: "medium",
        exclude: [resourceTwoId],
      });
    });

    expect(
      screen.getByText("Workload ownership and governance answers confirmed.")
    ).toBeInTheDocument();
  });

  it("validates and submits redirect form and returns to register", async () => {
    vi.spyOn(api, "getWorkload").mockResolvedValue(mockWorkload);
    const submitSpy = vi.spyOn(api, "submitReview").mockResolvedValue({
      ...mockWorkload,
      assigned: "platform",
    });

    renderDetail(reviewerSession);

    await waitFor(() => {
      expect(screen.getByRole("heading", { name: "Route to another team" })).toBeInTheDocument();
    });

    fireEvent.click(screen.getByRole("button", { name: "Send for review" }));
    expect(screen.getByRole("alert")).toHaveTextContent("Select a configured team");
    expect(submitSpy).not.toHaveBeenCalled();

    fireEvent.change(screen.getByLabelText("New support team"), {
      target: { value: "platform" },
    });
    fireEvent.click(screen.getByRole("button", { name: "Send for review" }));

    await waitFor(() => {
      expect(submitSpy).toHaveBeenCalledWith("payroll-id", {
        action: "redirect",
        revision: 42,
        team: "platform",
      });
      expect(screen.getByText("Register Home")).toBeInTheDocument();
    });
  });

  it("shows Preview tag changes button for operators on confirmed workloads", async () => {
    const confirmedWorkload: WorkloadView = {
      ...mockWorkload,
      classification: "confidential",
      criticality: "high",
      confirmed: "2026-12-02T07:00:00+00:00",
      reviewer: "alice@example.org",
      status: "Confirmed",
    };
    vi.spyOn(api, "getWorkload").mockResolvedValue(confirmedWorkload);

    renderDetail(operatorSession);

    await waitFor(() => {
      expect(screen.getByRole("button", { name: "Preview tag changes" })).toBeInTheDocument();
    });

    expect(screen.getByLabelText("Exclude payroll-web")).toBeDisabled();

    fireEvent.click(screen.getByRole("button", { name: "Preview tag changes" }));
    await waitFor(() => {
      expect(screen.getByText("Tag Plan View")).toBeInTheDocument();
    });
  });

  it("renders enriched posture details, provenance, and explicit Unknown fallbacks", async () => {
    const storageId =
      "/subscriptions/11111111-1111-4111-8111-111111111111/resourcegroups/payroll/providers/microsoft.storage/storageaccounts/payrolldocs";
    const enrichedWorkload: WorkloadView = {
      ...mockWorkload,
      members: [
        {
          id: resourceOneId,
          workload: "payroll-id",
          name: "payroll-web",
          kind: "Microsoft.Web/sites",
          tags: { ownerTeam: "finance" },
          posture: "Enabled",
          postureDetails: {
            publicNetworkAccess: "Enabled",
            privateEndpointCount: 0,
            networkAclDefaultAction: "Not applicable",
            defenderRecommendations: 1,
            provenance: ["Resource Graph", "Defender for Cloud"],
          },
        },
        {
          id: storageId,
          workload: "payroll-id",
          name: "payrolldocs",
          kind: "Microsoft.Storage/storageAccounts",
          tags: { ownerTeam: "finance" },
          posture: "Disabled",
          postureDetails: {
            publicNetworkAccess: "Disabled",
            privateEndpointCount: 1,
            networkAclDefaultAction: "Deny",
            defenderRecommendations: 0,
            provenance: ["Resource Graph", "Defender for Cloud"],
          },
        },
        {
          id: resourceTwoId,
          workload: "payroll-id",
          name: "shared-sql",
          kind: "Microsoft.Sql/servers",
          tags: {},
          posture: "Unknown",
          postureDetails: {
            publicNetworkAccess: "Unknown",
            privateEndpointCount: null,
            networkAclDefaultAction: "Unknown",
            defenderRecommendations: null,
            provenance: ["Resource Graph"],
          },
        },
      ],
    };
    vi.spyOn(api, "getWorkload").mockResolvedValue(enrichedWorkload);

    renderDetail(reviewerSession);

    await waitFor(() => {
      expect(screen.getByRole("heading", { name: "Workload resources" })).toBeInTheDocument();
    });

    // Existing Azure posture disclaimer remains visible
    expect(
      screen.getByText(/An enabled value alone does not establish internet reachability/i)
    ).toBeInTheDocument();

    // Table headers cover all enriched posture columns
    expect(screen.getByRole("columnheader", { name: "Public network access" })).toBeInTheDocument();
    expect(screen.getByRole("columnheader", { name: "Private endpoints" })).toBeInTheDocument();
    expect(screen.getByRole("columnheader", { name: "Network ACLs" })).toBeInTheDocument();
    expect(screen.getByRole("columnheader", { name: "Defender findings" })).toBeInTheDocument();
    expect(screen.getByRole("columnheader", { name: "Source" })).toBeInTheDocument();

    const webRow = screen.getByText("payroll-web").closest("tr")!;
    expect(within(webRow).getByText("Enabled")).toBeInTheDocument();
    expect(within(webRow).getByText("None")).toBeInTheDocument();
    expect(within(webRow).getByText("Not applicable")).toBeInTheDocument();
    expect(within(webRow).getByText("1 active")).toBeInTheDocument();
    expect(within(webRow).getByText("Resource Graph, Defender for Cloud")).toBeInTheDocument();

    const storageRow = screen.getByText("payrolldocs").closest("tr")!;
    expect(within(storageRow).getByText("Disabled")).toBeInTheDocument();
    expect(within(storageRow).getByText("1 attached")).toBeInTheDocument();
    expect(within(storageRow).getByText("Deny")).toBeInTheDocument();
    expect(within(storageRow).getByText("None")).toBeInTheDocument();
    expect(within(storageRow).getByText("Resource Graph, Defender for Cloud")).toBeInTheDocument();

    const sqlRow = screen.getByText("shared-sql").closest("tr")!;
    expect(within(sqlRow).getAllByText("Unknown")).toHaveLength(4);
    expect(within(sqlRow).getByText("Resource Graph")).toBeInTheDocument();
  });

  it("shows runtimes, end-of-life status, CVEs and network paths for compute members", async () => {
    vi.spyOn(api, "getWorkload").mockResolvedValue({
      ...mockWorkload,
      risk: { level: "High", reasons: [".NET 6.0 is end of life since 2024-11-12", "Reachable from any internet address"] },
      members: [
        {
          ...mockWorkload.members[0],
          compute: {
            hostingKind: "App Service",
            os: "Linux",
            plan: "asp-payroll",
            identity: "SystemAssigned",
            runtimes: [
              {
                stack: "dotnet",
                version: "6.0",
                raw: "DOTNETCORE|6.0",
                lifecycle: { label: ".NET", status: "End of life", eolDate: "2024-11-12", latestPatch: "6.0.36" },
                vulnerabilities: {
                  source: "cve.now",
                  status: "checked",
                  checkedVersion: "6.0.36",
                  assumedPatch: true,
                  total: 1,
                  critical: 0,
                  high: 1,
                  kev: 0,
                  exploited: 0,
                  top: [
                    {
                      id: "CVE-2025-24070",
                      title: "ASP.NET Core EoP",
                      severity: "high",
                      cvss: 7,
                      kev: false,
                      exploit: false,
                      fixedIn: ["8.0.14", "9.0.3"],
                      url: "https://cve.now/CVE-2025-24070",
                    },
                  ],
                },
              },
            ],
            images: [],
            network: {
              exposure: "Internet (direct)",
              httpsOnly: true,
              minTlsVersion: "1.2",
              ftpsState: "FtpsOnly",
              ingressGateways: [],
              paths: ["Internet → payroll-web (App Service) · all source IPs allowed"],
            },
            provenance: ["Resource Graph (compute)"],
          },
        },
        ...mockWorkload.members.slice(1),
      ],
    });

    renderDetail(reviewerSession);

    expect(await screen.findByRole("heading", { name: "Runtimes & threat exposure" })).toBeInTheDocument();
    expect(screen.getByText("High risk")).toBeInTheDocument();
    expect(screen.getByText(".NET 6.0 is end of life since 2024-11-12")).toBeInTheDocument();
    expect(screen.getByText(".NET 6.0")).toBeInTheDocument();
    expect(screen.getByText("DOTNETCORE|6.0")).toBeInTheDocument();
    expect(screen.getByText("End of life · 2024-11-12")).toBeInTheDocument();
    expect(screen.getByText(/1 CVE · 1 critical\/high/)).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "CVE-2025-24070" })).toHaveAttribute("href", "https://cve.now/CVE-2025-24070");
    expect(screen.getByText(/fixed in 8.0.14, 9.0.3/)).toBeInTheDocument();
    expect(screen.getByText("Internet (direct)")).toBeInTheDocument();
    expect(screen.getByText("Internet → payroll-web (App Service) · all source IPs allowed")).toBeInTheDocument();
    expect(screen.getByText("HTTPS only · TLS ≥ 1.2 · FTP: FtpsOnly")).toBeInTheDocument();
  });

  it("omits the runtime panel when a workload has no compute resources", async () => {
    vi.spyOn(api, "getWorkload").mockResolvedValue(mockWorkload);
    renderDetail(reviewerSession);
    await screen.findByRole("heading", { name: "Workload resources" });
    expect(screen.queryByRole("heading", { name: "Runtimes & threat exposure" })).not.toBeInTheDocument();
  });
});
