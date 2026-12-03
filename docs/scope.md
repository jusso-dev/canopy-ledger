# Canopy Ledger architecture & release scope

An on-call engineer can search by Azure resource and find a recently confirmed team to contact. Teams answer at workload level. Operations decides when confirmed answers become Azure tags.

**Pilot measures.** Time a resource-to-owner lookup against a one-minute target. Count successfully delivered requests per workload revision and review cycle. Report unknown owners, conflicting evidence and overdue reviews separately.

Full documentation: https://jusso-dev.github.io/canopy-ledger/ (source in `site/content/`).

**Architecture.** Containerized two-tier application with Bicep IaC:
- **React + TypeScript SPA** served by unprivileged Nginx (`frontend/`), providing debounced search, subscription/team/queue faceted filtering, CSV/JSON governance exports, Portal deep links, copyable resource IDs, Easy Auth sign-in/sign-out UX, operator preflight diagnostics, scoped team reviews, tag change previews/applies, and audit history.
- **C# (.NET 10) Azure Functions isolated worker** (`backend/Canopy.Functions/` + `backend/Canopy.Core/`), providing the authenticated REST API, `TimerTrigger` scheduled sync, Resource Graph + Defender for Cloud posture discovery, ARM merge-only tag writer, Teams Adaptive Card delivery with reminders and escalations, Entra security group resolution, OpenTelemetry / Application Insights observability, and SQLite / PostgreSQL persistence.
- **Documentation site** (`site/`): Markdown built to static HTML with the app's Cobalt design tokens and deployed to GitHub Pages by `.github/workflows/docs.yml`.
- **Infrastructure & CI/CD** (`infra/`, `.github/workflows/`, `docker-compose.yml`), providing modular Azure Container Apps Bicep templates, hardened container images with Trivy scanning, and automated release image publishing with build provenance.

## Delivered capabilities

- **v0.1 Pilot foundation (#1–#10)**: Core discovery, ownership confirmation, tag preview/apply, Teams cards, and audit history — ported with full parity to React + C# Azure Functions.
- **Epic #12 (#16, #17, #18)**: Modular Azure Container Apps Bicep IaC, GHCR release CI/CD with provenance attestations, unprivileged hardened containers, and Trivy vulnerability scanning.
- **Epic #13 (#19, #20, #21)**: React Entra Easy Auth sign-in/sign-out & 401/403 UX, Microsoft Graph security group membership sync with TTL caching & fail-closed fallback, and `/api/ops/preflight` tenant diagnostics.
- **Epic #14 (#22, #23, #24)**: `ILedgerRepository` with SQLite + PostgreSQL (including Entra Managed Identity) providers, `TimerTrigger` scheduled sync with Azurite compose profile, OpenTelemetry tracing/metrics + Application Insights, and live DB `/api/health` readiness probes.
- **Epic #15 (#25, #26, #27)**: Faceted React register filters, Portal links, CSV/JSON exports, enriched security posture (Private Endpoints, Network ACLs, Defender for Cloud recommendations with provenance and signature invalidation), and bounded Teams review reminders & overdue escalations.

- **Threat landscape**: Compute catalogue (Functions, App Service, Logic Apps Standard, Container Apps, AKS, VMs/VMSS), runtime version detection, network path / exposure classification, endoflife.date lifecycle snapshot, cve.now CVE + CISA KEV matching with ledger caching, explainable per-workload risk, `/api/threats`, Threat landscape page with CSV/JSON export, and Threat risk on Teams review cards.
- **Design system**: The Cobalt UI system (`design.md`) is shared by the app and the docs: Space Grotesk / Inter / JetBrains Mono self-hosted, hairline surfaces, one cobalt signal accent, and semantic status colours.

## Remaining tenant validation

- **[#11 Validate the pilot in an authorised Azure tenant and Teams channel](https://github.com/jusso-dev/canopy-ledger/issues/11)**: Live customer-tenant acceptance checklist.
