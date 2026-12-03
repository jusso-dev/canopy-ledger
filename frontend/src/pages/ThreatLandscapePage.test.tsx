import { fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { MemoryRouter } from "react-router-dom";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { api } from "../api/client";
import type { CatalogEntry, SessionInfo, ThreatLandscapeResponse } from "../types/canopy";
import { catalogToCsv, filterCatalog } from "../utils/threatExport";
import { ThreatLandscapePage } from "./ThreatLandscapePage";

const config: SessionInfo["config"] = {
  reviewDays: 90,
  tagKeys: { owner: "ownerTeam", classification: "dataClassification", criticality: "businessCriticality" },
  teams: {
    finance: { name: "Finance Systems", contact: "finance@example.org" },
    platform: { name: "Platform Operations", contact: "platform@example.org" },
  },
  classification: {},
  criticality: {},
};

const operator: SessionInfo = {
  mode: "demo",
  actor: "demo-ops",
  isOperator: true,
  teams: [],
  csrfToken: "c",
  config,
  demoActors: [],
};

const reviewer: SessionInfo = { ...operator, actor: "demo-reviewer", isOperator: false, teams: ["finance"] };

const eolDotnet: CatalogEntry = {
  resourceId: "/subscriptions/s/resourcegroups/payroll/providers/microsoft.web/sites/payroll-web",
  name: "payroll-web",
  kind: "Microsoft.Web/sites",
  workloadId: "w-payroll",
  workloadName: "Payroll",
  subscription: "s",
  team: "finance",
  criticality: "high",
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
        lifecycle: { label: ".NET", status: "End of life", cycle: "6", eolDate: "2024-11-12", latestPatch: "6.0.36" },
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
          top: [],
        },
      },
    ],
    images: [],
    network: {
      exposure: "Internet (direct)",
      httpsOnly: true,
      ingressGateways: [],
      paths: ["Internet → payroll-web (App Service) · all source IPs allowed"],
    },
    provenance: ["Resource Graph (compute)"],
  },
  risk: { level: "High", reasons: [".NET 6.0 is end of life since 2024-11-12"] },
};

const kevNode: CatalogEntry = {
  ...eolDotnet,
  resourceId: "/subscriptions/s/resourcegroups/reporting/providers/microsoft.web/sites/report-api",
  name: "report-api",
  workloadId: "w-reporting",
  workloadName: "Reporting",
  team: null,
  compute: {
    ...eolDotnet.compute,
    hostingKind: "Function App",
    runtimes: [
      {
        stack: "nodejs",
        version: "20",
        raw: "node|20",
        lifecycle: { label: "Node.js", status: "End of life", eolDate: "2026-04-30" },
        vulnerabilities: {
          source: "cve.now",
          status: "checked",
          checkedVersion: "20.20.2",
          assumedPatch: true,
          total: 1,
          critical: 1,
          high: 0,
          kev: 1,
          exploited: 1,
          top: [],
        },
      },
    ],
    network: { exposure: "Internet via gateway", ingressGateways: ["agw"], paths: ["Internet → agw (Application Gateway, WAF) → report-api (Function App)"] },
  },
  risk: { level: "Critical", reasons: ["Node.js 20: 1 known-exploited CVE (CISA KEV)"] },
};

const landscape: ThreatLandscapeResponse = {
  summary: {
    computeResources: 2,
    internetExposed: 2,
    endOfLifeRuntimes: 2,
    endingSoonRuntimes: 0,
    knownExploited: 1,
    criticalOrHigh: 2,
    riskCounts: { Critical: 1, High: 1, Medium: 0, Low: 0, None: 0 },
    exposure: {
      "Internet (direct)": 1,
      "Internet (IP restricted)": 0,
      "Internet via gateway": 1,
      Private: 0,
      Unknown: 0,
    },
  },
  runtimes: [
    {
      stack: "nodejs",
      label: "Node.js",
      version: "20",
      lifecycle: kevNode.compute.runtimes[0].lifecycle,
      vulnerabilities: kevNode.compute.runtimes[0].vulnerabilities,
      resourceCount: 1,
      internetExposedCount: 1,
      workloads: ["Reporting"],
    },
    {
      stack: "dotnet",
      label: ".NET",
      version: "6.0",
      lifecycle: eolDotnet.compute.runtimes[0].lifecycle,
      vulnerabilities: eolDotnet.compute.runtimes[0].vulnerabilities,
      resourceCount: 1,
      internetExposedCount: 1,
      workloads: ["Payroll"],
    },
  ],
  topVulnerabilities: [
    {
      vulnerability: {
        id: "CVE-2026-111497",
        title: "Out-of-Bounds Write in Google Brotli Decoder",
        severity: "critical",
        cvss: 9.2,
        kev: true,
        exploit: true,
        fixedIn: [],
        url: "https://cve.now/CVE-2026-111497",
      },
      runtimes: ["Node.js 20"],
      resourceCount: 1,
      internetExposedCount: 1,
    },
  ],
  resources: [kevNode, eolDotnet],
  sources: { inventory: "Azure Resource Graph", lifecycle: "https://endoflife.date (snapshot 2026-12-03)", vulnerabilities: "cve.now" },
  lastScan: "2026-12-03T00:00:00+00:00",
};

function renderPage(session: SessionInfo) {
  return render(
    <MemoryRouter>
      <ThreatLandscapePage session={session} />
    </MemoryRouter>
  );
}

describe("ThreatLandscapePage", () => {
  beforeEach(() => {
    vi.restoreAllMocks();
  });

  it("renders summary tiles, runtime matrix, KEV-first vulnerabilities and catalogue", async () => {
    vi.spyOn(api, "getThreatLandscape").mockResolvedValue(landscape);
    renderPage(operator);

    await screen.findByRole("heading", { name: "Threat landscape" });
    const tiles = screen.getByRole("list", { name: "Threat summary" });
    expect(within(tiles).getByText("End-of-life runtimes").previousSibling?.textContent).toBe("2");
    expect(within(tiles).getByText("Known-exploited CVEs").previousSibling?.textContent).toBe("1");

    const cveLink = screen.getByRole("link", { name: /CVE-2026-111497/ });
    expect(cveLink).toHaveAttribute("href", "https://cve.now/CVE-2026-111497");
    expect(cveLink).toHaveAttribute("rel", "noopener noreferrer");

    expect(screen.getAllByText(/End of life/).length).toBeGreaterThan(0);
    expect(screen.getByText(/All workloads/)).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Payroll" })).toHaveAttribute("href", "/w/w-payroll");
    expect(screen.getByText("Showing 2 of 2 compute resource(s)")).toBeInTheDocument();
  });

  it("filters the catalogue by risk and hides the team filter for reviewers", async () => {
    vi.spyOn(api, "getThreatLandscape").mockResolvedValue(landscape);
    renderPage(reviewer);

    await screen.findByText("Showing 2 of 2 compute resource(s)");
    expect(screen.queryByLabelText("Support team")).not.toBeInTheDocument();
    expect(screen.getByText(/Workloads assigned to your teams/)).toBeInTheDocument();

    fireEvent.change(screen.getByLabelText("Risk"), { target: { value: "Critical" } });
    await waitFor(() => expect(screen.getByText("Showing 1 of 2 compute resource(s)")).toBeInTheDocument());
    expect(screen.getByText("report-api")).toBeInTheDocument();
    expect(screen.queryByText("payroll-web")).not.toBeInTheDocument();
  });

  it("shows API errors", async () => {
    const { ApiError } = await import("../api/client");
    vi.spyOn(api, "getThreatLandscape").mockRejectedValue(new ApiError(500, "boom"));
    renderPage(operator);
    expect(await screen.findByText("boom")).toBeInTheDocument();
  });
});

describe("threat catalogue export", () => {
  it("filters by team, exposure and stack", () => {
    const base = { team: "all", risk: "all", exposure: "all", stack: "all" };
    expect(filterCatalog([eolDotnet, kevNode], { ...base, team: "unassigned" })).toEqual([kevNode]);
    expect(filterCatalog([eolDotnet, kevNode], { ...base, team: "finance" })).toEqual([eolDotnet]);
    expect(filterCatalog([eolDotnet, kevNode], { ...base, exposure: "Internet (direct)" })).toEqual([eolDotnet]);
    expect(filterCatalog([eolDotnet, kevNode], { ...base, stack: "nodejs" })).toEqual([kevNode]);
  });

  it("writes CSV with lifecycle, KEV counts and formula-safe cells", () => {
    const evil: CatalogEntry = { ...eolDotnet, name: "=HYPERLINK(\"x\")" };
    const csv = catalogToCsv([kevNode, evil], config);
    const lines = csv.split("\r\n");
    expect(lines[0]).toContain("Known exploited (KEV)");
    expect(lines[1]).toContain("Node.js 20: End of life (2026-04-30)");
    expect(lines[1]).toContain("Unassigned");
    expect(lines[1]).toMatch(/,1,Internet via gateway,/);
    expect(lines[2].startsWith("\"'=HYPERLINK")).toBe(true);
    expect(lines[2]).toContain("Finance Systems");
  });
});
