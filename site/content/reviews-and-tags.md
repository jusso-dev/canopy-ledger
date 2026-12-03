---
title: Reviews and tags
nav: Reviews & tags
description: Team confirmation, Teams cards, reminders, escalations and controlled tag writes.
---

# Reviews and tags

Teams answer three questions once per review cycle. Operations decides when those answers become Azure tags.

## Confirming a workload

A member of the assigned team opens the workload and answers:

1. **What data does this workload handle?** Picked from the `classification` taxonomy.
2. **What happens if it goes offline?** Picked from the `criticality` taxonomy.
3. **Which resources belong?** Shared resources can be excluded. At least one resource must stay included.

Unknown answers are allowed and stored as `unknown`. They are never written as tags.

Confirmation is rejected when:

- The workload changed since the page loaded (stale revision → `409`).
- The actor isn't a member of the assigned team, either by `members` or `entra_group_id`.
- The selected values aren't in the configured taxonomy.

## Routing

Anyone on the assigned team, or an operator, can **Route to another team**. The workload gets a new revision and the new team receives a card.

## Teams cards

**Send review cards** (or the scheduled sync) posts an Adaptive Card to each team's Teams workflow URL for every workload that isn't confirmed. Each card shows:

- Team, resource count and owner evidence
- Suggested data classification and outage impact
- **Threat risk**, for example `High · .NET 6.0 is end of life since 2024-11-12 (+2 more)`
- A **Review workload** link to `/w/<id>`

Delivery is de-duplicated per revision, team and status, so re-running the job doesn't spam the team.

### Reminders and escalations

| Setting | Behaviour |
|---|---|
| `reminder_days` | Up to two reminders, each at least this many days after the previous delivery |
| `escalation_days` | After the last reminder, wait this many days, then post once to `escalation_workflow_env` |

A failed delivery is recorded in the audit history with the exception type only, never the URL.

## Tag changes

Once a workload is **Confirmed**, an operator can preview tag changes.

1. **Preview** reads live tags from ARM for every included resource and lists `before → after` for the governed keys (`tag_keys.owner`, `.classification`, `.criticality`).
2. **Apply** re-reads each resource and patches only when the live values still match what the preview saw.

| Result | Meaning |
|---|---|
| `applied` | Patched and verified |
| `already applied` | Live tags already matched |
| `drift: preview again` | Someone changed a governed tag since the preview |
| `skipped: preview unavailable` | The resource couldn't be read at preview time |
| `failed: <ExceptionType>` | The ARM call failed; safe to retry |
| `unverified` | Patch succeeded but the read-back didn't match |

Writes use the ARM `Merge` operation, so unrelated tags are preserved. Previews expire after **15 minutes** and are invalidated by any new revision.

## Audit history

Operators can page through every scan, invalidation, confirmation, redirect, card delivery and tag write at **Audit history** (`GET /api/audit`).
