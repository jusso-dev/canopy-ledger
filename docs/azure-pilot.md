# Single-tenant Azure deployment

Use a dedicated pilot resource group with representative workloads and a nominated reviewer. Azure hosting, Teams workflows, and identity configuration are tenant-operated. Local verification uses synthetic data. Record live results in [tenant acceptance issue #11](https://github.com/jusso-dev/canopy-ledger/issues/11).

## Container architecture and hosting

Canopy Ledger ships as two containers:

1. **Backend (`backend/Dockerfile`)**: C# (.NET 10) Azure Functions isolated worker (`mcr.microsoft.com/azure-functions/dotnet-isolated:4-dotnet-isolated10.0`) exposing `/api/*`.
2. **Frontend (`frontend/Dockerfile`)**: React + TypeScript SPA served by Nginx, forwarding `/api/*` to the backend container.

### Host and identity

1. Deploy the containers to **Azure Container Apps** (recommended: external HTTPS ingress on the React/Nginx frontend, internal ingress on the C# Functions backend) or an **Azure Functions Linux container** fronted by an authenticated static host.
2. Turn on **Authentication (Easy Auth)** with the Microsoft Entra identity provider using a single-tenant app registration, tenant-specific issuer, and this app's audience. Require authentication for all routes, enable HTTPS Only, and redirect unauthenticated browser users to sign-in. Ensure the backend container is only reachable through the authenticated boundary because it trusts the injected `X-MS-CLIENT-PRINCIPAL` header.
3. Enable a managed identity on the backend container. Grant **Reader** at each inventory subscription. Grant **Tag Contributor** only on approved pilot resource groups or resources. User-assigned identity is supported via `managed_identity_client_id` in the tenant configuration.
4. Copy `examples/tenant.json` to a mounted secret volume or private storage path. Replace every example identifier. `operators` and team `members` take **user object IDs** from this tenant.
5. Set:
   - `CANOPY_MODE=azure`
   - `CANOPY_CONFIG` to the mounted JSON config path (e.g. `/config/tenant.json`)
   - `CANOPY_DB` to a persistent writable volume path (e.g. `/data/canopy.sqlite`)
   - Keep `CANOPY_ALLOW_CONTAINER_DEMO` unset or `false` in production.
   - Run a single backend replica against the SQLite file until migrating to Azure SQL / PostgreSQL (tracked in backlog issues).
6. Set `public_url` to the authenticated HTTPS origin. Choose three distinct `tag_keys` matching your tagging convention and define plain-language answers for `classification` and `criticality`.

## Teams and scheduled operation

Create a Teams Workflow using **When a Teams webhook request is received** with a subsequent action to post the Adaptive Card into the intended team's channel. Store each workflow URL in Key Vault and bind it to the environment variable named in each team's `workflow_env`. Never put webhook URLs in source control.

Trigger discovery and notifications in sequence via authenticated operator requests to:

- `POST /api/ops/scan`
- `POST /api/ops/notify`

(Automated `TimerTrigger` scheduling with Azure Storage / Azurite is tracked in the GitHub backlog.)

## Controlled roll-out

- With a fresh browser session, open a workload URL (`/w/<id>`). Confirm Entra sign-in is required. An unlisted user must receive `403`. Confirm reviewers see only workloads routed to their team and cannot access `/api/audit` or `/api/workloads/<id>/preview`.
- Discover two pilot workloads. Check names and resource IDs against Azure. Route one to the correct team, confirm it from the Teams card link, and exclude a shared component.
- Preview a workload with an unrelated existing tag. Apply, inspect ARM, rerun discovery, and check audit history. Confirm the unrelated tag and excluded resource stayed intact.
- Change a governed tag between preview and apply. Check the per-resource `drift: preview again` result. Verify that a resource outside write scope records failure without reverting successful writes and that retrying the plan retains already-applied changes.
