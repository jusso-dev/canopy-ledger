---
title: Configuration
description: tenant.json reference and every environment variable.
---

# Configuration

Configuration lives in two places: a **`tenant.json`** file for teams, access and taxonomy, and **environment variables** for runtime behaviour.

## tenant.json

Point `CANOPY_CONFIG` at the file. In Azure it is mounted from Key Vault.

```json
{
  "tenant_id": "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa",
  "public_url": "https://canopy.example.org",
  "subscriptions": ["11111111-1111-4111-8111-111111111111"],
  "operators": ["cccccccc-cccc-4ccc-8ccc-cccccccccccc"],
  "operator_group_id": "44444444-4444-4444-8444-444444444444",
  "teams": {
    "finance": {
      "name": "Finance Systems",
      "contact": "finance@example.org",
      "members": ["dddddddd-dddd-4ddd-8ddd-dddddddddddd"],
      "entra_group_id": "22222222-2222-4222-8222-222222222222",
      "workflow_env": "FINANCE_TEAMS_WORKFLOW"
    }
  },
  "review_days": 90,
  "reminder_days": 14,
  "escalation_days": 7,
  "escalation_workflow_env": "OPS_ESCALATION_WORKFLOW",
  "tag_keys": {
    "owner": "ownerTeam",
    "classification": "dataClassification",
    "criticality": "businessCriticality"
  },
  "classification": {
    "public": "Public information",
    "internal": "Internal information",
    "confidential": "Personal or confidential information"
  },
  "criticality": {
    "low": "Work can wait",
    "medium": "A team is disrupted",
    "high": "A critical business service stops"
  }
}
```

| Key | Required | Notes |
|---|---|---|
| `tenant_id` | Azure | Also part of the database realm check, so a database can't cross tenants |
| `public_url` | Azure | HTTPS base URL used in Teams card links |
| `subscriptions` | Yes | Subscription GUIDs to scan; resource IDs outside these are rejected |
| `operators` | One of | Entra object IDs with Operations access |
| `operator_group_id` | One of | Entra security group with Operations access |
| `teams.<key>.name` / `.contact` | Yes | Display name and contact shown to on-call |
| `teams.<key>.members` | One of | Entra object IDs |
| `teams.<key>.entra_group_id` | One of | Entra security group; membership resolved through Microsoft Graph with TTL caching, and fails closed |
| `teams.<key>.workflow_env` | Yes | Name of the env var holding that team's Teams workflow URL |
| `managed_identity_client_id` | No | User-assigned identity client ID for ARM and Postgres tokens |
| `review_days` | No | Default `90` |
| `reminder_days`, `escalation_days`, `escalation_workflow_env` | No | See [Reviews and tags](reviews-and-tags.md#reminders-and-escalations) |
| `tag_keys` | Yes | The three governed tag names |
| `classification`, `criticality` | Yes | Taxonomy key → label; keys must match `^[A-Za-z0-9_.-]{1,128}$` |

## Environment variables

### Core

| Variable | Default | Purpose |
|---|---|---|
| `CANOPY_MODE` | `demo` | `demo` uses synthetic inventory; `azure` uses Resource Graph and requires `CANOPY_CONFIG` |
| `CANOPY_CONFIG` | bundled demo config | Path to `tenant.json` |
| `CANOPY_DB` | `instance/<mode>.sqlite` | SQLite path |
| `CANOPY_DB_PROVIDER` | `sqlite` | `sqlite` or `postgres` |
| `CANOPY_DB_CONNECTION_STRING` | none | Postgres connection string |
| `CANOPY_DB_USE_MANAGED_IDENTITY` | `false` | Passwordless Entra auth to Azure Database for PostgreSQL |
| `CANOPY_ALLOW_CONTAINER_DEMO` | `false` | Allow demo mode inside a container (the local compose file sets it) |
| `CANOPY_AUTO_SEED_DEMO` | unset | `true` scans the demo inventory on first start |

### Threat intel

| Variable | Default | Purpose |
|---|---|---|
| `CANOPY_CVE_FEED` | `cvenow` in azure, `demo` in demo | `cvenow` queries cve.now; `demo` uses the bundled offline snapshot; `off` disables CVE lookups |
| `CANOPY_CVE_NOW_URL` | `https://cve.now` | Override, for example an egress proxy or mirror; must be HTTPS |
| `CANOPY_CVE_CACHE_HOURS` | `24` | Cache lifetime per runtime version |

### Scheduling

| Variable | Default | Purpose |
|---|---|---|
| `CANOPY_SYNC_CRON` | `0 0 * * * *` | NCRONTAB schedule for scan + notify |
| `AzureWebJobs.ScheduledGovernanceSync.Disabled` | `true` locally | Set `false` to enable the timer |
| `AzureWebJobsStorage` | none | Required for the timer (Azurite locally) |

### Observability

| Variable | Purpose |
|---|---|
| `APPLICATIONINSIGHTS_CONNECTION_STRING` | Azure Monitor export |
| `OTEL_EXPORTER_OTLP_ENDPOINT` | OTLP export of traces and metrics |

### Teams workflow URLs

Each name referenced by a team's `workflow_env` and by `escalation_workflow_env` must be set to an **HTTPS** Teams workflow URL. Preflight confirms that each one is present and HTTPS without printing it.
