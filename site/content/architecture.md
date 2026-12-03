---
title: Architecture
description: Components, data flow, persistence and the scan pipeline.
---

# Architecture

Canopy Ledger is a two-tier app: a React SPA served by Nginx, and a C# Azure Functions isolated worker. Both run as containers.

## Components

| Component | Path | Responsibility |
|---|---|---|
| Frontend | `frontend/` | React 19 + TypeScript + Vite; Nginx serves the bundle and proxies `/api/*` |
| Functions host | `backend/Canopy.Functions/` | HTTP triggers, the timer trigger, DI wiring, OpenTelemetry |
| Core | `backend/Canopy.Core/` | Domain logic, cloud adapters, identity, persistence, threat intel |
| Tests | `backend/Canopy.Tests/` | xUnit; fake ARM and feed handlers, no network |
| Infra | `infra/` | Bicep for Container Apps, Key Vault, ACR, Log Analytics |
| Docs | `site/` | This site: Markdown built to static HTML |

## Core namespaces

| Namespace | Contents |
|---|---|
| `Cloud` | `ICloudAdapter`, `AzureCloudAdapter` (Resource Graph paging, Defender enrichment, compute discovery, tag ARM calls), `DemoCloudAdapter` |
| `Inventory` | `ComputeProfile`, `RuntimeParser`, `ComputeDiscovery` (queries + builders), `WorkloadRisk`, `ThreatLandscapeBuilder` |
| `ThreatIntel` | `LifecycleCatalog` (bundled snapshot), `IVulnerabilityFeed`, `CveNowFeed`, `StaticVulnerabilityFeed`, `ThreatIntelService` (cache + degradation) |
| `Domain` | `LedgerService` (scan, review, plan, apply), `NotificationService`, `PreflightService`, `ScheduledSyncRunner` |
| `Data` | `ILedgerRepository` with SQLite and PostgreSQL implementations |
| `Auth` | `IdentityService`, Microsoft Graph group resolver |

## Scan pipeline

1. **Inventory.** Page through `Resources` in Resource Graph with `$skipToken`. A repeated token or truncated result aborts the scan.
2. **Enrichment.** In Azure mode, read Defender assessments and run the seven compute discovery queries. A failure in either only affects the data it was adding.
3. **Validate and group.** Check every resource ID against the configured subscriptions, reject duplicates, and group into workloads.
4. **Threat intel.** Evaluate lifecycle for each runtime, then resolve vulnerabilities once per `stack@version` using cache → feed → stale cache.
5. **Commit.** In one transaction, confirm the audit sequence hasn't moved (otherwise `409`, retry), replace the resource snapshot, carry forward compute profiles that couldn't be refreshed, compare signatures, invalidate changed workloads, and write the audit row.

Nothing is replaced until every page and every record has been read and validated. A partial scan leaves the previous snapshot intact.

## Persistence

| Table | Contents |
|---|---|
| `workloads` | ID, name, subscription, revision, signature, confirmed team / classification / criticality / exclusions |
| `resources` | ID, workload, name, kind, tags (JSON), posture (JSON), compute (JSON) |
| `audit` | Append-only event log |
| `plans` | Tag change previews |
| `deliveries` | Card de-duplication keys |
| `meta` | Realm, session key, last scan, CVE cache entries (`intel:v1:…`) |

SQLite uses `BEGIN IMMEDIATE`. Postgres uses `SERIALIZABLE` plus an advisory lock so writers serialise the same way.

## Observability

OpenTelemetry traces cover `canopy.scan`, `canopy.notify` and `canopy.scheduled_sync`. Metrics include resources scanned, scan duration, notification outcomes and apply outcomes. Tags are normalised so URLs and tokens never reach telemetry.
