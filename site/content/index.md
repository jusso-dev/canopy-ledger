---
title: Canopy Ledger
nav: Overview
description: Find who owns an Azure workload, what it runs, how it's exposed, and which known CVEs apply.
---

# Know who owns every Azure workload, and what it's exposed to.

Canopy Ledger catalogues the workloads in your Azure subscriptions, asks the owning team to confirm them, and turns confirmed answers into resource tags. Alongside ownership it shows what each workload runs (.NET, Node.js, Python, PHP, Java and more), whether those runtimes are still supported, which known CVEs apply, and how traffic reaches them.

It is built for two groups:

- **Operations and security** need one place to answer "who owns this, and how exposed is it?" during an incident or a risk review.
- **Application teams** need to confirm ownership once per review cycle without filing a ticket.

## Where to go next

<ul class="index">
<li><a href="quickstart.md"><strong>Quickstart</strong><span>Run the full stack locally with synthetic data in one command.</span></a></li>
<li><a href="concepts.md"><strong>Concepts</strong><span>Workloads, reviews, signatures, posture and risk: the vocabulary the rest of the docs uses.</span></a></li>
<li><a href="threat-landscape.md"><strong>Threat landscape</strong><span>Runtime inventory, end-of-life status, cve.now CVE matching and network exposure.</span></a></li>
<li><a href="reviews-and-tags.md"><strong>Reviews &amp; tags</strong><span>How teams confirm workloads and how Operations previews and applies tag changes.</span></a></li>
<li><a href="deploy.md"><strong>Deploy to Azure</strong><span>Bicep templates for Container Apps, Key Vault, managed identity and Easy Auth.</span></a></li>
<li><a href="configuration.md"><strong>Configuration</strong><span>Every <code>tenant.json</code> key and environment variable.</span></a></li>
<li><a href="api.md"><strong>API reference</strong><span>Every HTTP endpoint, its role requirements and response shape.</span></a></li>
</ul>

## What it does

| Capability | Source of truth |
|---|---|
| Resource inventory and workload grouping | Azure Resource Graph, using the `workload` tag or the resource group |
| Ownership, data classification, outage impact | Team confirmation in the app, written back as tags |
| Network posture | Resource Graph (`publicNetworkAccess`, private endpoints, network ACLs), plus Defender for Cloud recommendation counts |
| Compute catalogue and runtimes | Resource Graph `Resources` and `AppServiceResources` (site config) |
| Support lifecycle | Bundled [endoflife.date](https://endoflife.date) snapshot |
| Known vulnerabilities | [cve.now](https://cve.now): CVE, GHSA, OSV, CISA KEV and EPSS merged |

Everything that comes from Azure is read with the `Reader` role, except tag writes. Tag writes need `Tag Contributor` and are merge-only: they never remove a tag they didn't set.
