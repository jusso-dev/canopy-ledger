# Canopy Ledger architecture & release scope

An on-call engineer can search by Azure resource and find a recently confirmed team to contact. Teams answer at workload level. Operations decides when confirmed answers become Azure tags.

**Pilot measures.** Time a resource-to-owner lookup against a one-minute target. Count successfully delivered requests per workload revision and review cycle. Report unknown owners, conflicting evidence and overdue reviews separately.

**Architecture.** Containerized two-tier application:
- **React + TypeScript SPA** served by Nginx (`frontend/`), providing workload search, queue filtering, scoped team reviews, tag change previews/applies, and audit history.
- **C# (.NET 10) Azure Functions isolated worker** (`backend/Canopy.Functions/` + `backend/Canopy.Core/`), providing the authenticated REST API, Resource Graph discovery, ARM merge-only tag writer, Teams Adaptive Card workflow delivery, and SQLite ledger persistence.
- **Docker Compose** (`docker-compose.yml`) orchestrating both containers with a persistent SQLite volume and demo auto-seeding for immediate local testing.

## Completed pilot scope (v0.1 — Issues #1–#10)

The foundational governance capabilities delivered in the initial pilot have been ported with full parity to the containerized React + C# Azure Functions stack:

- Paginated Azure Resource Graph discovery with truncation protection and subscription-scoped grouping
- Searchable workload register with queue views (`No confirmed owner`, `Conflicting answers`, `Review overdue`, `Confirmed`)
- Entra `X-MS-CLIENT-PRINCIPAL` authentication, explicit operator/team authorization, and CSRF protection
- Scoped team confirmations, resource exclusions, and team redirects bound to inventory revisions
- Deduplicated Teams Workflow Adaptive Card delivery with retry and secret-safe auditing
- 15-minute expiring tag previews, live drift detection, merge-only ARM writes, and retryable partial failures
- Persistent attributable audit history

## Next-phase buildout backlog

Remaining production-readiness epics and stories are tracked in [GitHub Issues](https://github.com/jusso-dev/canopy-ledger/issues), covering:

1. **Production Azure hosting, containers and CI/CD** (Bicep IaC for Container Apps / Functions, CI/CD container publishing, image hardening)
2. **Entra ID authentication and team directory integration** (SPA Easy Auth / MSAL sign-in UX, Entra security group sync, tenant config preflight checks)
3. **Scalable persistence and scheduled governance operations** (Azure SQL / PostgreSQL provider, TimerTrigger + Azurite scheduling, OpenTelemetry & Application Insights)
4. **Deeper governance, Teams interactivity and security posture** (Enhanced React filtering & UX, Defender for Cloud / private endpoint signals, overdue escalation reminders)
