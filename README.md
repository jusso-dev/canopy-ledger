# Canopy Ledger

Find the team responsible for an Azure workload, see what an outage would mean, and turn confirmed answers into resource tags. Teams review a workload once. Operations sees the evidence and decides which tag changes to apply.

## Architecture

Canopy Ledger runs as a containerized two-tier application:

- **Frontend (`frontend/`)**: React + TypeScript + Vite SPA served by Nginx, reverse-proxying `/api/*` to the backend container.
- **Backend (`backend/Canopy.Functions/` & `backend/Canopy.Core/`)**: C# (.NET 10) Azure Functions isolated worker container exposing the governance REST API, inventory scan, Teams notification delivery, and SQLite ledger persistence.

## Run locally with Docker Compose

Requires Docker Desktop / Docker Engine with Compose v2. The local demo automatically seeds six synthetic Azure resources into a persistent SQLite volume.

```sh
docker compose up --build
```

Open **http://localhost:8080** (the C# Azure Functions host is also reachable directly at **http://localhost:7071/api/health**).

1. Search for **payroll-web**. Payroll has two resources tagged for Finance Systems and one (`shared-sql`) with no owner tag. Reporting has conflicting evidence. Archive has no owner suggestion.
2. Open **Payroll** and inspect the owner tag counts and observed public network access for each resource.
3. Switch the demo role in the footer to **Finance Systems reviewer**. Open **Payroll**, choose the data classification and outage impact, then click **Confirm workload**. Optionally exclude shared resources; leave `shared-sql` included to see a tag change in this example.
4. Switch back to **Operations**, open **Payroll**, and click **Preview tag changes**. Inspect the before and after values, click **Apply**, and then open **Audit history**.
5. Click **Run scan** and **Send review cards** from the workload register. An unchanged, confirmed workload stays confirmed, and demo notifications record simulated delivery locally.

To tear down containers and reset the local demo database:

```sh
docker compose down -v
```

## How governance works

- **Discovery.** Resource Graph queries the configured subscriptions with `$skipToken` paging and truncation checks. The `workload` tag groups resources within a subscription; the resource group supplies the fallback name. Tag counts explain suggestions. A unique, recognised owner becomes the proposed team. Ops routes ambiguous or unassigned workloads.
- **Team review.** Each team receives a Teams Workflow Adaptive Card linking to its authenticated review. A team member can confirm, correct, exclude resources, or redirect the request. Unknown classifications remain visible.
- **Security and importance.** Reviewers describe data classification and outage impact through the organisation's taxonomy. A separate read-only column shows Azure's reported `publicNetworkAccess` property, including `Unknown`. It reports configuration only; firewall rules, private endpoints, and actual internet reachability require separate evidence.
- **Writing tags.** An operator previews live ARM tag values. Apply rechecks the confirmation, revision, and live resource tags before issuing a merge-only ARM PATCH. Excluded resources and `unknown` fields receive no writes. Unrelated tags are retained. Previews expire after 15 minutes.
- **Freshness.** Membership, governed evidence, or observed public network access changes invalidate confirmation on the next scan. Time-based expiry sends a workload to the overdue queue. Delivery deduplication suppresses repeat cards for the same review cycle after Teams accepts delivery.

## Local development & tests

### C# backend (.NET 10)

```sh
dotnet test CanopyLedger.sln
```

### React frontend (Node 22+)

```sh
cd frontend
npm install
npm test
npm run build
```

## Run in your tenant

Follow the [Azure deployment guide](docs/azure-pilot.md) and edit the [tenant configuration](examples/tenant.json).

[Scope and acceptance criteria](docs/scope.md) · [Open backlog issues](https://github.com/jusso-dev/canopy-ledger/issues)

Apache-2.0.
