---
title: Concepts
description: Workloads, reviews, signatures, posture, compute profiles and risk.
---

# Concepts

These terms are used throughout the UI, the API and the rest of the docs.

## Workload

A workload is a group of Azure resources that one team supports. Canopy Ledger groups resources by the `workload` tag, falling back to the resource group. Within a subscription, a workload's ID is derived from the subscription and the workload name, so it stays stable across scans.

## Review and status

Each workload has one of four statuses:

| Status | Meaning |
|---|---|
| **No confirmed owner** | Nobody has confirmed the workload in this revision. |
| **Conflicting answers** | Resource tags disagree, for example two different owner teams, or a value outside the configured taxonomy. |
| **Review overdue** | It was confirmed, but longer ago than `review_days`. |
| **Confirmed** | A member of the assigned team confirmed it in the current revision. |

The *assigned* team is the confirmed team if there is one. Otherwise it's the owner suggested by the tags, when exactly one valid owner tag exists.

## Revision and signature

Every scan computes a **signature** for each workload. The signature covers member IDs, governed tag values, network posture, and, for compute resources, runtime versions, end-of-life state, container images and network exposure.

When the signature changes, the workload gets a new **revision** and any confirmation is cleared. The team has to look at it again, because what they confirmed is no longer what's deployed.

> [!NOTE]
> Daily CVE feed churn is deliberately **excluded** from the signature. New advisories show up immediately on the threat landscape, but they don't reset a team's confirmation. Runtime upgrades, end-of-life transitions and exposure changes do.

## Posture

Network posture is observed per resource from Resource Graph:

- **Public network access**: `Enabled`, `Disabled` or `Unknown`
- **Private endpoints**: the number of attached connections
- **Network ACL default action**: `Allow`, `Deny` or `Not applicable`
- **Defender findings**: the count of unhealthy Defender for Cloud assessments, when the identity can read them

Every value carries **provenance**, so you can tell "Defender says zero" apart from "Defender couldn't be read".

## Compute profile

Compute resources (Function Apps, Web Apps, Logic Apps Standard, Container Apps, AKS, VMs and scale sets) carry a **compute profile**:

- Hosting kind, OS, plan and managed identity type
- **Runtimes**, each with a lifecycle status and a vulnerability summary
- Container images
- A **network profile** with an exposure class and human-readable paths

See [Threat landscape](threat-landscape.md) for how each field is derived.

## Exposure class

| Class | Meaning |
|---|---|
| **Internet (direct)** | Reachable from any source address. |
| **Internet (IP restricted)** | Internet-facing, but limited by access restriction rules or authorised IP ranges. |
| **Internet via gateway** | Traffic arrives through Application Gateway or Front Door: a backend pool match, or rules allowing only the Front Door service tag. |
| **Private** | Public access disabled, internal ingress, deny-all, or no public IP. |
| **Unknown** | Not enough configuration was visible to decide. |

## Risk

Each compute resource gets an explainable **risk level** (`Critical`, `High`, `Medium`, `Low` or `None`) together with the reasons that produced it. A workload's risk is the highest risk among its non-excluded members.

| Signal | Internet-reachable | Private |
|---|---|---|
| Known-exploited CVE (CISA KEV) | Critical | High |
| Runtime past end of life | High | Medium |
| Critical/high CVE open on the runtime | High | Medium |
| HTTP allowed, or TLS 1.0/1.1 | Medium | (not raised) |
| Runtime ends support within 180 days | Low | Low |
| Any source IP allowed | Low | (not applicable) |
| Plain FTP deployment enabled | Low | Low |
