import { describe, expect, it } from "vitest";
import type { ClientConfig, WorkloadView } from "../types/canopy";
import {
  escapeCsvCell,
  summarizePublicNetworkExposure,
  workloadsToCsv,
  workloadsToJson,
} from "./export";

const testConfig: ClientConfig = {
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

const sampleWorkloads: WorkloadView[] = [
  {
    id: "payroll-id",
    name: "Payroll, Core",
    sub: "11111111-1111-4111-8111-111111111111",
    revision: 12,
    signature: "sig-1",
    team: "finance",
    classification: "confidential",
    criticality: "high",
    confirmed: "2026-12-01T10:00:00+00:00",
    reviewer: "alice@example.org",
    exclusions: [],
    members: [
      {
        id: "/subscriptions/11111111-1111-4111-8111-111111111111/resourcegroups/payroll/providers/microsoft.web/sites/payroll-web",
        workload: "payroll-id",
        name: "payroll-web",
        kind: "Microsoft.Web/sites",
        tags: {},
        posture: "Enabled",
      },
      {
        id: "/subscriptions/11111111-1111-4111-8111-111111111111/resourcegroups/payroll/providers/microsoft.sql/servers/payroll-sql",
        workload: "payroll-id",
        name: "payroll-sql",
        kind: "Microsoft.Sql/servers",
        tags: {},
        posture: "Disabled",
      },
      {
        id: "/subscriptions/11111111-1111-4111-8111-111111111111/resourcegroups/payroll/providers/microsoft.storage/storageaccounts/payrollst",
        workload: "payroll-id",
        name: "payrollst",
        kind: "Microsoft.Storage/storageAccounts",
        tags: {},
        posture: "Unknown",
      },
    ],
    matches: [],
    evidence: {},
    conflicts: [],
    suggestedOwner: "finance",
    suggestedClassification: "confidential",
    suggestedCriticality: "high",
    assigned: "finance",
    status: "Confirmed",
  },
  {
    id: "formula-id",
    name: "=CMD|' /C calc'!A0",
    sub: "22222222-2222-4222-8222-222222222222",
    revision: 1,
    signature: "sig-2",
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
];

describe("export utilities", () => {
  it("escapes CSV cells and mitigates spreadsheet formula injection", () => {
    expect(escapeCsvCell("plain text")).toBe("plain text");
    expect(escapeCsvCell(null)).toBe("");
    expect(escapeCsvCell(undefined)).toBe("");
    expect(escapeCsvCell('a, "b"')).toBe('"a, ""b"""');
    expect(escapeCsvCell("line1\nline2")).toBe('"line1\nline2"');
    expect(escapeCsvCell("=SUM(A1:A2)")).toBe("'=SUM(A1:A2)");
    expect(escapeCsvCell("+1+1")).toBe("'+1+1");
    expect(escapeCsvCell("-cmd")).toBe("'-cmd");
    expect(escapeCsvCell("@HYPERLINK")).toBe("'@HYPERLINK");
    expect(escapeCsvCell("\t=1+1")).toBe("'\t=1+1");
    expect(escapeCsvCell("\n=1+1")).toBe('"\'\n=1+1"');
    expect(escapeCsvCell("=1,2")).toBe('"\'=1,2"');
  });

  it("property: neutralizes every formula-trigger leading char and preserves valid RFC 4180 quoting across 500 inputs", () => {
    let seed = 424242;
    const next = () => { seed = (seed * 1664525 + 1013904223) >>> 0; return seed; };
    const triggers = ["=", "+", "-", "@", "\t", "\r", "\n"];
    const alphabet = 'abcXYZ0123,"=+-@\t\r\n ';

    for (let i = 0; i < 500; i++) {
      const trig = triggers[next() % triggers.length];
      let tail = "";
      const len = next() % 20;
      for (let j = 0; j < len; j++) tail += alphabet[next() % alphabet.length];
      const raw = trig + tail;
      const escaped = escapeCsvCell(raw);

      // Must start with apostrophe (raw or immediately inside opening quote)
      const inner = escaped.startsWith('"') && escaped.endsWith('"')
        ? escaped.slice(1, -1).replace(/""/g, '"')
        : escaped;
      expect(inner.startsWith("'")).toBe(true);
      expect(inner.slice(1)).toBe(raw);
      // If unquoted, must contain no delimiter/quote/newline
      if (!escaped.startsWith('"')) {
        expect(/[",\r\n]/.test(escaped)).toBe(false);
      }
    }
  });

  it("summarizes public network exposure deterministically", () => {
    expect(summarizePublicNetworkExposure([])).toBe("None");
    expect(summarizePublicNetworkExposure(sampleWorkloads[0].members)).toBe(
      "1 Enabled, 1 Disabled, 1 Unknown"
    );
  });

  it("generates CSV with all required columns and safe values", () => {
    const csv = workloadsToCsv(sampleWorkloads, testConfig);
    const lines = csv.split("\r\n");
    expect(lines).toHaveLength(3);
    expect(lines[0]).toBe(
      "Workload name,Subscription,Support team,Contact,Review status,Confirmed at (UTC),Data classification,Business impact,Resource count,Public network exposure"
    );
    expect(lines[1]).toBe(
      '"Payroll, Core",11111111-1111-4111-8111-111111111111,Finance Systems,finance@example.org,Confirmed,2026-12-01T10:00:00+00:00,Personal or confidential information,A critical business service stops,3,"1 Enabled, 1 Disabled, 1 Unknown"'
    );
    expect(lines[2]).toBe(
      "'=CMD|' /C calc'!A0,22222222-2222-4222-8222-222222222222,Unassigned,Unknown,No confirmed owner,,Unknown,Unknown,0,None"
    );
  });

  it("generates structured JSON export rows", () => {
    const parsed = JSON.parse(workloadsToJson(sampleWorkloads, testConfig)) as Array<
      Record<string, unknown>
    >;
    expect(parsed).toHaveLength(2);
    expect(parsed[0]).toEqual({
      workloadName: "Payroll, Core",
      subscription: "11111111-1111-4111-8111-111111111111",
      supportTeam: "Finance Systems",
      contact: "finance@example.org",
      reviewStatus: "Confirmed",
      confirmedAt: "2026-12-01T10:00:00+00:00",
      classification: "Personal or confidential information",
      criticality: "A critical business service stops",
      resourceCount: 3,
      publicNetworkExposure: "1 Enabled, 1 Disabled, 1 Unknown",
    });
    expect(parsed[1]).toMatchObject({
      workloadName: "=CMD|' /C calc'!A0",
      supportTeam: "Unassigned",
      contact: "Unknown",
      resourceCount: 0,
      publicNetworkExposure: "None",
    });
  });
});
