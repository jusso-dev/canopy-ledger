---
title: Security model
nav: Security
description: Authentication, authorisation, data handling and hardening.
---

# Security model

## Authentication

In Azure mode the frontend Container App runs **Entra ID Easy Auth**. The backend trusts the `X-MS-CLIENT-PRINCIPAL` header, which is only reachable through the frontend, because the backend has internal-only ingress.

The API then issues a `canopy_session` cookie (`HttpOnly`, `SameSite=Lax`, and `Secure` in Azure mode) and a CSRF token. Every non-GET request must send `X-CSRF-Token`.

In demo mode the actor is chosen from the footer and only loopback hosts are accepted.

## Authorisation

| Role | Granted by | Can |
|---|---|---|
| Operator | `operators` or `operator_group_id` | See every workload, run scans and notifications, preview and apply tags, read audit and preflight |
| Team reviewer | `teams.<key>.members` or `entra_group_id` | See and act on workloads assigned to their team; see the threat landscape for those workloads only |
| Anyone else | | `403` |

Group membership is resolved through Microsoft Graph `checkMemberGroups`, cached with a TTL, and **fails closed** when Graph is unavailable.

Workloads a reviewer can't see return `404`, not `403`, so their existence isn't revealed.

## Azure permissions

- **Read**: `Reader` on configured subscriptions. Every query is Resource Graph; app settings and keys are never requested.
- **Write**: `Tag Contributor`, merge-only, and only for resources in the confirmed workload. Every resource ID is validated against the configured subscriptions and checked for traversal before it's used.

## Outbound calls

| Destination | When | Data sent |
|---|---|---|
| `management.azure.com` | Scans, tag preview and apply, preflight | Resource Graph queries, tag reads and patches |
| `graph.microsoft.com` | Group membership checks | Object IDs |
| Teams workflow URLs | Card delivery | Workload name, team, counts, risk summary, review link |
| `cve.now` | Scans with `CANOPY_CVE_FEED=cvenow` | Runtime stack and version only, for example `affects:node@20.20.2`; never resource names, IDs or tenant data |

## Data handling

- Secrets (Teams URLs, client secret, `tenant.json`) live in Key Vault and are injected as environment variables or mounted files.
- Audit entries and failure states record exception **types**, not messages, because messages can contain signed URLs.
- CSV exports neutralise formula-leading cells.
- Feed-supplied links are rendered only when they are absolute `https://` URLs.

## Hardening

- Both containers run as non-root. The frontend uses `nginx-unprivileged` on port `8080`.
- Nginx sends a strict CSP (`default-src 'self'`, no inline scripts, self-hosted fonts), `X-Frame-Options: DENY`, `nosniff` and `no-referrer`.
- Release images are scanned with Trivy and published with build provenance attestations.
