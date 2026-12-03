---
title: Workload register
nav: Register
description: Search, filter, export and inspect workloads.
---

# Workload register

The register is the home page. It lists every workload you can see. Operators see all of them; team reviewers see only the workloads assigned to their teams.

## Find a workload

Search matches workload names, team keys and display names, and resource names and full Azure resource IDs. Paste an ID from an alert and the matching workload comes back with the resource highlighted underneath it.

Facets narrow the list further:

- **Subscription**
- **Support team**, including *Unassigned*
- **Review queue**: the tabs above the table, each with a count

Filters live in the URL, so a filtered view can be shared.

<figure class="shot"><img src="/assets/img/register.webp" alt="Workload register listing Archive, Payroll and Reporting with review status and threat risk" width="1600" height="1075" loading="lazy" /><figcaption>The register in demo mode. Threat risk sits beside review status.</figcaption></figure>

## Columns

| Column | What it shows |
|---|---|
| Workload | Name, subscription, and any resources matching the search |
| Support team | The assigned team's display name |
| Review | Current status |
| Threat risk | Highest risk across compute members, or *No compute* when there are none. Hover for the reasons. |
| Resources | Member count |

## Export

**Export CSV** and **Export JSON** download the current filtered view: workload, subscription, team and contact, status, confirmation time, classification, impact, resource count and a public-exposure summary.

CSV cells that start with `=`, `+`, `-`, `@`, tab or carriage return are prefixed with `'`, so a spreadsheet won't evaluate them as formulas.

## Workload detail

Opening a workload shows:

- **Ownership**: review status, team, contact, last confirmation, classification and impact, plus the tag evidence behind each suggestion.
- **Runtimes & threat exposure**: for compute members, the runtime, support status, matched CVEs with fixed versions, and the observed network paths. The workload's overall risk and its reasons are listed at the top.
- **Workload resources**: posture for every member, **Copy ID**, an **Azure Portal** link, and the *Exclude* checkbox used when confirming.
- **Team review** (reviewers on the assigned team) and **Route to another team**.
- **Preview tag changes** (operators, once confirmed).

<figure class="shot"><img src="/assets/img/workload-runtimes.webp" alt="Workload detail showing a .NET 6.0 App Service marked end of life and internet-reachable" width="1600" height="1075" loading="lazy" /><figcaption>Payroll's runtimes panel: .NET 6.0, end of life, reachable from any address.</figcaption></figure>

## Operator actions

| Button | Endpoint | Effect |
|---|---|---|
| Run scan | `POST /api/ops/scan` | Reads Resource Graph, enriches runtimes and replaces the snapshot atomically |
| Send review cards | `POST /api/ops/notify` | Sends Teams cards, reminders and escalations for unconfirmed workloads |
| Preflight check | `GET /api/ops/preflight` | Checks configuration, database, Teams workflows, subscription access, Entra groups and threat intel |
