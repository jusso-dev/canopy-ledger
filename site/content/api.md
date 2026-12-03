---
title: API reference
nav: API
description: HTTP endpoints, roles and response shapes.
---

# API reference

All endpoints live under `/api`. They return JSON with security headers, and errors use `{ "error": "<message>" }`.

| Status | Meaning |
|---|---|
| `400` | Validation failed |
| `401` | Not signed in, or session expired |
| `403` | Signed in but not allowed |
| `404` | Not found, or not visible to you |
| `409` | Stale revision, expired preview, or concurrent scan |
| `502` | Azure upstream failure |

Non-GET requests need the `X-CSRF-Token` header from `GET /api/session`.

## Endpoints

| Method | Path | Role | Purpose |
|---|---|---|---|
| `GET` | `/api/health` | Public | Liveness plus database readiness (`200 ok` / `503 degraded`) |
| `GET` | `/api/session` | Any | Actor, roles, teams, CSRF token, client config |
| `POST` | `/api/demo/actor` | Demo only | Switch demo actor |
| `GET` | `/api/workloads?q=&queue=` | Any | List visible workloads with queue counts |
| `GET` | `/api/workloads/{wid}` | Any | One workload (`404` if not visible) |
| `POST` | `/api/workloads/{wid}/review` | Team / operator | Confirm or redirect |
| `POST` | `/api/workloads/{wid}/preview` | Operator | Create a tag change plan |
| `POST` | `/api/plans/{pid}/apply` | Operator | Apply a plan |
| `GET` | `/api/threats` | Any | Threat landscape, scoped to visible workloads |
| `GET` | `/api/audit?before=` | Operator | Audit history, 100 rows per page |
| `POST` | `/api/ops/scan` | Operator | Run an inventory scan |
| `POST` | `/api/ops/notify` | Operator | Send review cards, reminders and escalations |
| `GET` | `/api/ops/preflight` | Operator | Deployment diagnostics |

## Review a workload

```http
POST /api/workloads/{wid}/review
X-CSRF-Token: <token>
Content-Type: application/json

{
  "action": "confirm",
  "revision": 4119340282717,
  "classification": "confidential",
  "criticality": "high",
  "exclude": ["/subscriptions/…/providers/microsoft.sql/servers/shared-sql"]
}
```

For a redirect, send `"action": "redirect"` and `"team": "<team key>"`. `revision` must match the workload's current revision.

## Workload object

```json
{
  "id": "3f1c…",
  "name": "Payroll",
  "sub": "11111111-1111-4111-8111-111111111111",
  "revision": 4119340282717,
  "status": "No confirmed owner",
  "assigned": "finance",
  "risk": {
    "level": "High",
    "reasons": [".NET 6.0 is end of life since 2024-11-12", "Reachable from any internet address"]
  },
  "members": [
    {
      "id": "/subscriptions/…/microsoft.web/sites/payroll-web",
      "name": "payroll-web",
      "kind": "Microsoft.Web/sites",
      "posture": "Enabled",
      "postureDetails": { "publicNetworkAccess": "Enabled", "privateEndpointCount": 0, "networkAclDefaultAction": "Not applicable", "defenderRecommendations": 1, "provenance": ["Resource Graph", "Defender for Cloud"] },
      "compute": {
        "hostingKind": "App Service",
        "os": "Linux",
        "runtimes": [
          {
            "stack": "dotnet",
            "version": "6.0",
            "raw": "DOTNETCORE|6.0",
            "lifecycle": { "label": ".NET", "status": "End of life", "cycle": "6", "eolDate": "2024-11-12", "latestPatch": "6.0.36" },
            "vulnerabilities": { "source": "cve.now", "status": "checked", "checkedVersion": "6.0.36", "assumedPatch": true, "total": 1, "critical": 0, "high": 1, "kev": 0, "exploited": 0, "top": [] }
          }
        ],
        "images": [],
        "network": { "exposure": "Internet (direct)", "httpsOnly": true, "minTlsVersion": "1.2", "allowsAllIps": true, "ingressGateways": [], "paths": ["Internet → payroll-web (App Service) · all source IPs allowed"] }
      }
    }
  ]
}
```

`risk` is omitted for workloads with no compute members. `compute` is omitted for non-compute resources.

## Threat landscape

```http
GET /api/threats
```

```json
{
  "summary": {
    "computeResources": 2,
    "internetExposed": 2,
    "endOfLifeRuntimes": 2,
    "endingSoonRuntimes": 0,
    "knownExploited": 1,
    "criticalOrHigh": 2,
    "riskCounts": { "Critical": 1, "High": 1, "Medium": 0, "Low": 0, "None": 0 },
    "exposure": { "Internet (direct)": 1, "Internet (IP restricted)": 0, "Internet via gateway": 1, "Private": 0, "Unknown": 0 }
  },
  "runtimes": [ { "stack": "nodejs", "label": "Node.js", "version": "20", "lifecycle": {}, "vulnerabilities": {}, "resourceCount": 1, "internetExposedCount": 1, "workloads": ["Reporting"] } ],
  "topVulnerabilities": [ { "vulnerability": { "id": "CVE-2026-111497", "severity": "critical", "cvss": 9.2, "kev": true, "exploit": true, "fixedIn": [], "url": "https://cve.now/CVE-2026-111497" }, "runtimes": ["Node.js 20"], "resourceCount": 1, "internetExposedCount": 1 } ],
  "resources": [ { "resourceId": "…", "name": "report-api", "workloadId": "…", "workloadName": "Reporting", "team": null, "compute": {}, "risk": { "level": "Critical", "reasons": [] } } ],
  "sources": { "inventory": "Azure Resource Graph", "lifecycle": "https://endoflife.date (snapshot 2026-12-03)", "vulnerabilities": "cve.now" },
  "lastScan": "2026-12-03T00:00:00+00:00"
}
```

`vulnerabilities.status` is one of `checked`, `not covered`, `unavailable` or `disabled`. Treat anything other than `checked` as "unknown", not "clean".

## Preflight

`GET /api/ops/preflight` returns `{ status, mode, checkedAt, checks[] }`. The checks are `config`, `database`, `teams_workflows`, `subscriptions`, `entra_groups` and `threat_intel`, each with `status` (`ok` / `warning` / `error`), a `message` and non-secret `details`.
