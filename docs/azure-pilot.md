# Single-tenant Azure deployment

The deployment guide with every parameter lives at https://jusso-dev.github.io/canopy-ledger/deploy/. This page is the pilot runbook.

Use a dedicated pilot resource group with representative workloads and a nominated reviewer. Azure hosting, Teams workflows, and identity configuration are tenant-operated. Local verification uses synthetic data. Record live tenant acceptance results in [issue #11](https://github.com/jusso-dev/canopy-ledger/issues/11).

## Infrastructure-as-Code (`infra/`)

Deploy the containerized stack using the modular Bicep templates in [infra/main.bicep](../infra/main.bicep):

- **Azure Container Registry** (`infra/modules/registry.bicep`) with admin user disabled and `AcrPull` granted to the user-assigned Managed Identity.
- **Azure Key Vault** (`infra/modules/keyvault.bicep`) with RBAC authorization for Teams workflow URLs, `tenant.json`, and Entra Easy Auth secret references.
- **Azure Container Apps** (`infra/modules/container-apps.bicep`):
  - **Backend container** (`backend/Dockerfile`): C# (.NET 10) Azure Functions isolated worker on **internal-only** ingress (port `80`), health probes on `/api/health`, Key Vault secret bindings, and Managed Identity.
  - **Frontend container** (`frontend/Dockerfile`): non-root Nginx serving the React SPA (port `8080`) on **external HTTPS** ingress with Microsoft Entra ID Easy Auth (`authConfigs`) forwarding `/api/*` to the backend's internal FQDN.

See [infra/README.md](../infra/README.md) for `az deployment group what-if`, secret population, and RBAC commands (`Reader` on subscriptions, `Tag Contributor` on approved pilot resource groups).

## Configuration & persistence

1. Copy [examples/tenant.json](../examples/tenant.json) and replace all placeholder GUIDs.
   - `operators` / `operator_group_id` control Operations access.
   - Team `members` / `entra_group_id` control scoped reviewer access. When using Entra security groups, grant the backend Managed Identity least-privilege Microsoft Graph read permission (`GroupMember.Read.All`) so `checkMemberGroups` succeeds.
   - Optionally configure `reminder_days`, `escalation_days`, and `escalation_workflow_env` for bounded Teams review reminders and overdue escalations.
2. **Persistence**:
   - Single-replica pilot: `CANOPY_DB_PROVIDER=sqlite` with `CANOPY_DB=/data/canopy.sqlite` on persistent storage.
   - Multi-replica / production: `CANOPY_DB_PROVIDER=postgres` with `CANOPY_DB_CONNECTION_STRING` (and `CANOPY_DB_USE_MANAGED_IDENTITY=true` for passwordless Entra auth against Azure Database for PostgreSQL).
3. **Observability**:
   - Set `APPLICATIONINSIGHTS_CONNECTION_STRING` for Azure Monitor export and/or `OTEL_EXPORTER_OTLP_ENDPOINT` for OTLP telemetry.
   - Monitor `/api/health` (`200 ok` / `503 degraded`) and run `GET /api/ops/preflight` (or click **Preflight check** in the React UI) before onboarding teams.
4. **Scheduled operation**:
   - Enable the built-in `ScheduledGovernanceSync` `TimerTrigger` by setting `AzureWebJobsStorage`, `CANOPY_SYNC_CRON` (default `0 0 * * * *`), and `AzureWebJobs.ScheduledGovernanceSync.Disabled=false`.
   - Operators can also trigger on-demand runs via `POST /api/ops/scan` and `POST /api/ops/notify`.

## Threat landscape prerequisites

- **RBAC:** no new roles. The compute catalogue uses the existing subscription `Reader` assignment: `Resources` and `AppServiceResources` (site config) in Resource Graph. It never calls `config/appsettings` or `listKeys`.
- **Egress:** with `CANOPY_CVE_FEED=cvenow` (default in Azure mode) the backend needs outbound HTTPS to `https://cve.now`. The feed is anonymous and rate limited (30 searches/min, 120 reads/min). Lookups are deduplicated per `stack@version` and cached for `CANOPY_CVE_CACHE_HOURS`. On a 429 the scan stops calling the feed and falls back to cached results. If egress is blocked, set `CANOPY_CVE_FEED=off` (Bicep `cveFeed = 'off'`): lifecycle and exposure still work, and CVE cells show "CVE lookup disabled".
- **Limits:** App Service and Functions expose only major.minor runtimes, so CVEs are evaluated on the latest patch of that line. Exposure does not evaluate NSGs, Azure Firewall, or private DNS. Java, PowerShell, Kubernetes and OS images get lifecycle status only (cve.now has no matching runtime ecosystem yet). For image-level CVEs, use Defender for Containers (already counted under Defender findings).

## Controlled roll-out checklist

- Open `/w/<id>` in a fresh browser session; verify Entra sign-in (`/.auth/login/aad`) is required, unlisted users see the Access not granted screen (`403`), and signed-in users see their name/UPN, team badges, and `/.auth/logout`.
- Run **Preflight check** and verify `config`, `database`, `teams_workflows`, `subscriptions`, and `entra_groups` report healthy without exposing any secret values.
- Confirm a pilot workload, inspect enriched posture signals (`Public network access`, `Private endpoints`, `Network ACLs`, `Defender findings`), exclude a shared resource, preview and apply tags, and verify audit history and unrelated tags remain intact.
- Open **Threat landscape**. Check that runtime versions match the Portal (Configuration → Stack settings) for a sample of Function Apps and Web Apps, and that a known internet-facing app is classified `Internet (direct)` or `Internet via gateway`. Check that a team reviewer only sees their own workloads.
- Trigger a governed tag change between preview and apply to confirm `drift: preview again` detection and retryable partial-failure handling.
