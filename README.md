# Canopy Ledger

Know who owns every Azure workload, and what it's exposed to.

Canopy Ledger catalogues the workloads in your Azure subscriptions, asks the owning team to confirm them, and turns confirmed answers into resource tags. Alongside ownership it shows what each workload runs (.NET, Node.js, Python, PHP, Java and more), whether those runtimes are still supported, which known CVEs apply, and how traffic reaches them.

**Documentation: [jusso-dev.github.io/canopy-ledger](https://jusso-dev.github.io/canopy-ledger/)**

![Threat landscape page with summary tiles and network exposure breakdown](site/assets/img/threat-landscape.webp)

## Quickstart

```sh
docker compose up --build
```

Open **http://localhost:8080**. Demo mode seeds six synthetic Azure resources and uses an offline CVE snapshot, so nothing leaves your machine. Reset with `docker compose down -v`.

The [quickstart guide](https://jusso-dev.github.io/canopy-ledger/quickstart/) walks through the demo, from the threat landscape to confirming a workload and applying tags.

## What it does

| | |
|---|---|
| **Ownership** | Groups resources into workloads; teams confirm owner, data classification and outage impact; Teams cards with reminders and escalations |
| **Tag writes** | Operators preview live ARM tags and apply merge-only changes, with drift detection and audit history |
| **Posture** | Public network access, private endpoints, network ACLs and Defender for Cloud findings, each with provenance |
| **Threat landscape** | Compute catalogue, runtime versions, end-of-life status (endoflife.date), known CVEs and CISA KEV (cve.now), network paths and exposure, explainable risk |

Everything from Azure is read with `Reader` through Resource Graph. Tag writes need `Tag Contributor`.

## Repository

| Path | Contents |
|---|---|
| `frontend/` | React 19 + TypeScript + Vite SPA served by unprivileged Nginx |
| `backend/` | C# (.NET 10) Azure Functions isolated worker: API, timer sync, discovery, threat intel, SQLite/Postgres |
| `infra/` | Bicep for Azure Container Apps, Key Vault, ACR and Log Analytics |
| `site/` | Documentation site (Markdown → static HTML, deployed to GitHub Pages) |
| `scripts/` | `refresh-lifecycle.py` regenerates the bundled runtime lifecycle snapshot |
| `design.md` | The locked UI design system shared by the app and the docs |

## Develop

```sh
# backend
dotnet build CanopyLedger.sln --configuration Release -warnaserror
dotnet test CanopyLedger.sln --configuration Release

# frontend
cd frontend && npm ci && npm test && npm run build

# docs (http://localhost:4321)
cd site && npm ci && DOCS_BASE=/ npm run serve

# infrastructure
az bicep build --file infra/main.bicep --stdout >/dev/null
```

## Docs

- [Concepts](https://jusso-dev.github.io/canopy-ledger/concepts/)
- [Threat landscape](https://jusso-dev.github.io/canopy-ledger/threat-landscape/)
- [Deploy to Azure](https://jusso-dev.github.io/canopy-ledger/deploy/) and [Configuration](https://jusso-dev.github.io/canopy-ledger/configuration/)
- [API reference](https://jusso-dev.github.io/canopy-ledger/api/)
- [Security model](https://jusso-dev.github.io/canopy-ledger/security/)
- Pilot runbook: [docs/azure-pilot.md](docs/azure-pilot.md) · Scope: [docs/scope.md](docs/scope.md) · Tenant acceptance: [#11](https://github.com/jusso-dev/canopy-ledger/issues/11)

Apache-2.0.
