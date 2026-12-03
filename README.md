# Canopy Ledger

Find the team responsible for an Azure workload, see what an outage would mean, inspect observed security posture and threat landscape (runtime versions, end-of-life, known CVEs, network paths), and turn confirmed answers into resource tags. Teams review a workload once. Operations sees the evidence and decides which tag changes to apply.

## Architecture

Canopy Ledger runs as a containerized two-tier platform with Bicep IaC for Azure Container Apps:

- **Frontend (`frontend/`)**: React 19 + TypeScript + Vite SPA served by non-root `nginxinc/nginx-unprivileged` on port `8080`, reverse-proxying `/api/*` to the backend container with gzip, CSP, and Entra Easy Auth sign-in/sign-out UX.
- **Backend (`backend/Canopy.Functions/` & `backend/Canopy.Core/`)**: C# (.NET 10) Azure Functions isolated worker container exposing the governance REST API, `TimerTrigger` scheduled sync, Resource Graph + Defender for Cloud posture discovery, Teams Adaptive Card delivery with reminders and escalations, Entra security group sync, preflight diagnostics, OpenTelemetry / Application Insights telemetry, and pluggable SQLite (`CANOPY_DB_PROVIDER=sqlite`) or PostgreSQL (`CANOPY_DB_PROVIDER=postgres`) persistence.
- **Infrastructure (`infra/`)**: Modular Bicep templates provisioning Azure Container Registry, Key Vault, Log Analytics, Container Apps Environment, Managed Identity, internal-only Functions backend, and external HTTPS Entra-authenticated React frontend.

## Run locally with Docker Compose

Requires Docker Desktop / Docker Engine with Compose v2. The local demo automatically seeds six synthetic Azure resources into a persistent SQLite volume.

```sh
docker compose up --build
```

Open **http://localhost:8080** (the C# Azure Functions host is also reachable directly at **http://localhost:7071/api/health**).

To enable the local `TimerTrigger` schedule with an Azurite storage sidecar:

```sh
CANOPY_DISABLE_TIMER=false \
AZURE_WEBJOBS_STORAGE="DefaultEndpointsProtocol=http;AccountName=devstoreaccount1;AccountKey=Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw==;BlobEndpoint=http://azurite:10000/devstoreaccount1;QueueEndpoint=http://azurite:10001/devstoreaccount1;TableEndpoint=http://azurite:10002/devstoreaccount1;" \
docker compose --profile timer up --build
```

### Demo walkthrough

1. Search for **payroll-web** or filter by **Subscription**, **Support team**, or **Review queue**. Payroll has two resources tagged for Finance Systems and one (`shared-sql`) with no owner tag. Reporting has conflicting evidence. Archive has no owner suggestion.
2. Click **Preflight check** (Operations) to inspect configuration, database, Teams workflow, subscription, and Entra group readiness. Use **Export CSV** / **Export JSON** to export filtered register views.
3. Open **Threat landscape** to see the runtime matrix (`.NET 6.0` and `Node.js 20` are both end of life), internet exposure, KEV-first CVEs from a bundled cve.now snapshot, and the filterable/exportable compute catalogue.
4. Open **Payroll** to inspect the **Runtimes & threat exposure** panel (runtime, support status, CVEs, network path), owner tag counts, enriched security posture (`Public network access`, `Private endpoints`, `Network ACLs`, `Defender findings`, and provenance), one-click **Copy ID**, and **Azure Portal** deep links.
5. Switch the demo role in the footer to **Finance Systems reviewer**. Open **Payroll**, choose data classification and outage impact, then click **Confirm workload**. Optionally exclude shared resources.
6. Switch back to **Operations**, open **Payroll**, click **Preview tag changes**, inspect before/after diffs, click **Apply**, and view **Audit history**.
7. Click **Run scan** and **Send review cards**. Review cards include a **Threat risk** fact. Unchanged confirmed workloads stay confirmed, and demo notifications record simulated delivery locally.

To tear down containers and reset the local demo database:

```sh
docker compose down -v
```

## How governance works

- **Discovery & posture.** Resource Graph queries configured subscriptions with `$skipToken` paging, truncation protection, and optional read-only Defender for Cloud assessment enrichment. Observed posture (`publicNetworkAccess`, `privateEndpointCount`, `networkAclDefaultAction`, `defenderRecommendations`) is shown with explicit provenance and `Unknown` states; material changes invalidate prior confirmations.
- **Workload catalogue & threat landscape.** Read-only Resource Graph queries catalogue Function Apps, Web Apps, Logic Apps (Standard), Container Apps, AKS, VMs and scale sets: hosting kind, OS, plan, identity, runtime (`linuxFxVersion`, Windows stack versions, Flex `functionAppConfig.runtime`, official container images, VM marketplace images), and network path (access restrictions, private endpoints, VNet integration, Application Gateway / Front Door backends, public IPs). Runtimes get support status from a bundled [endoflife.date](https://endoflife.date) snapshot (`scripts/refresh-lifecycle.py`) and known CVEs from [cve.now](https://cve.now) (.NET via NuGet shared-framework packages; Node.js, Python, PHP via product-version search), cached in the ledger for 24 hours with stale-cache fallback. App Service runtimes are platform-patched and only expose major.minor, so CVEs are checked against the latest patch of that line (flagged `assumedPatch`). Each resource gets an explainable risk level (KEV, end-of-life, critical/high CVEs × internet exposure). EOL transitions, runtime/image changes and exposure changes invalidate team confirmations; daily CVE churn does not. App settings are never read.
- **Identity & authorisation.** Hosted deployments authenticate through Entra Easy Auth (`X-MS-CLIENT-PRINCIPAL`) and authorise via explicit OIDs and/or Microsoft Entra security groups (`entra_group_id` / `operator_group_id`) resolved via Microsoft Graph with TTL caching and fail-closed outage handling.
- **Team review & Teams workflows.** Teams receive deduplicated Adaptive Cards linking directly to their scoped workload review, with optional bounded reminders (`reminder_days`) and overdue escalations (`escalation_days` + `escalation_workflow_env`).
- **Controlled tag writes.** Operators preview live ARM tags before merge-only PATCH writes. Excluded resources and `unknown` fields are never written, unrelated tags are preserved, previews expire after 15 minutes, drift is caught per resource, and partial failures are safely retryable.

### Threat-intel configuration

| Variable | Default | Purpose |
|---|---|---|
| `CANOPY_CVE_FEED` | `cvenow` (azure) / `demo` (demo) | `cvenow` queries https://cve.now; `demo` uses the bundled offline snapshot; `off` disables CVE lookups (lifecycle still shown) |
| `CANOPY_CVE_NOW_URL` | `https://cve.now` | HTTPS override (e.g. an egress proxy / mirror) |
| `CANOPY_CVE_CACHE_HOURS` | `24` | Per-runtime cache TTL in the ledger `meta` table |

`GET /api/threats` returns the landscape (operators: all workloads; reviewers: their teams only). Preflight reports a `threat_intel` check that warns when the lifecycle snapshot is over 120 days old.

## Local development & tests

### C# backend (.NET 10)

```sh
dotnet build CanopyLedger.sln --configuration Release -warnaserror
dotnet test CanopyLedger.sln --configuration Release
```

### React frontend (Node 22+)

```sh
cd frontend
npm ci
npm test
npm run build
```

### Bicep validation

```sh
az bicep build --file infra/main.bicep --stdout >/dev/null
az bicep build-params --file infra/main.bicepparam --stdout >/dev/null
```

## Deploy to Azure

See [infra/README.md](infra/README.md), [docs/azure-pilot.md](docs/azure-pilot.md), and [examples/tenant.json](examples/tenant.json).

[Architecture & scope](docs/scope.md) · [Tenant acceptance checklist (#11)](https://github.com/jusso-dev/canopy-ledger/issues/11)

Apache-2.0.
