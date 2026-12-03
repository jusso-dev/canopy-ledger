---
title: Changelog
description: What shipped, by epic.
---

# Changelog

## Threat landscape

- Compute catalogue for Function Apps, Web Apps, Logic Apps Standard, Container Apps, AKS, VMs and scale sets, from read-only Resource Graph queries.
- Runtime detection from App Service stack settings, Flex Consumption config, official container images and VM marketplace images.
- Network path and exposure classification: access restrictions, private endpoints, VNet integration, Application Gateway / Front Door backends and public IPs.
- Support lifecycle from a bundled endoflife.date snapshot, with `scripts/refresh-lifecycle.py`.
- CVE matching through cve.now, with CISA KEV flags, a ledger cache, stale fallback and rate-limit handling.
- Explainable per-workload risk. A *Threat risk* fact on Teams cards. `GET /api/threats`. Threat landscape page with CSV/JSON export.
- Runtime, end-of-life and exposure changes invalidate confirmations; CVE churn doesn't.
- Preflight `threat_intel` check and the `cveFeed` Bicep parameter.
- Redesigned UI (Cobalt system: Space Grotesk, Inter, JetBrains Mono, self-hosted) and this docs site.

## Epic 15: register and posture

Faceted register filters, Portal links, CSV/JSON export, enriched security posture with provenance, and bounded Teams reminders and escalations.

## Epic 14: data and operations

`ILedgerRepository` with SQLite and PostgreSQL (including managed identity), timer-triggered sync, OpenTelemetry, and database readiness in `/api/health`.

## Epic 13: identity

Entra Easy Auth UX, Microsoft Graph group membership with fail-closed caching, and `/api/ops/preflight`.

## Epic 12: delivery

Container Apps Bicep, GHCR release pipeline with provenance, unprivileged containers and Trivy scanning.

## v0.1: pilot foundation

Discovery, ownership confirmation, tag preview and apply, Teams cards and audit history.
