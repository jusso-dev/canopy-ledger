---
title: Threat landscape
description: Compute catalogue, runtime versions, end-of-life status, cve.now CVE matching and network exposure.
---

# Threat landscape

The threat landscape answers four questions across every workload you can see: **what runs where, is it still supported, which known CVEs apply, and how does traffic reach it.**

Open it from **Threat landscape** in the top bar, or call `GET /api/threats`.

<figure class="shot"><img src="/assets/img/threat-landscape.webp" alt="Threat landscape page showing summary tiles and a network exposure breakdown" width="1600" height="1075" loading="lazy" /><figcaption>The threat landscape with demo data: two end-of-life runtimes, one known-exploited CVE.</figcaption></figure>

## What's on the page

- **Summary**: compute resources, internet-reachable count, end-of-life runtimes, known-exploited CVEs and critical/high CVEs.
- **Network exposure**: resources per exposure class.
- **Runtime versions**: one row per `stack@version`, with support status, the latest patch on that line, CVE summary, resource and internet-reachable counts, and the workloads that use it. End-of-life rows sort first.
- **Top vulnerabilities**: up to 15 CVEs ranked KEV first, then by internet-reachable resource count, then CVSS. Each one shows affected runtimes and fixed versions, and links to cve.now.
- **Workload catalogue**: every compute resource with its hosting, runtime, exposure and risk. Filter by risk, exposure, runtime and (operators only) team, then export CSV or JSON.

## Compute discovery

Discovery runs as part of every scan. It uses seven read-only Resource Graph queries and needs no permissions beyond `Reader`.

| Resource | Fields used |
|---|---|
| `microsoft.web/sites` (Function Apps, Web Apps, Logic Apps Standard) | `kind`, `httpsOnly`, `publicNetworkAccess`, private endpoints, `serverFarmId`, `virtualNetworkSubnetId`, `defaultHostName`, identity, Flex `functionAppConfig.runtime` |
| `microsoft.web/sites/config` (in `AppServiceResources`) | `linuxFxVersion`, `windowsFxVersion`, `netFrameworkVersion`, `phpVersion`, `pythonVersion`, `nodeVersion`, `javaVersion`, `powerShellVersion`, `minTlsVersion`, `ftpsState`, `ipSecurityRestrictions`, `ipSecurityRestrictionsDefaultAction` |
| `microsoft.app/containerapps` | ingress (`external`, `fqdn`, `allowInsecure`, IP rules), container images |
| `microsoft.containerservice/managedclusters` | Kubernetes version, private cluster flag, authorised IP ranges |
| `microsoft.compute/virtualmachines`, `…/virtualmachinescalesets` | marketplace image reference, OS type |
| `microsoft.network/networkinterfaces` | which VMs have a public IP |
| `microsoft.network/applicationgateways`, Front Door origins | backend FQDNs, WAF policy |

> [!NOTE]
> App settings are **never** read. That call returns secrets and needs Contributor. Runtimes come from site configuration only.

If any discovery query fails, the scan keeps the previously stored compute profiles for those resources. A transient Resource Graph error never empties the catalogue or resets confirmations.

## Runtime detection

| Azure value | Parsed as |
|---|---|
| `DOTNETCORE\|8.0`, `DOTNET-ISOLATED\|9.0` | `.NET 8.0`, `.NET 9.0` |
| `NODE\|20-lts`, `nodeVersion=~18` | `Node.js 20`, `Node.js 18` |
| `PYTHON\|3.11` | `Python 3.11` |
| `JAVA\|17-java17`, `TOMCAT\|10.1-java21` | `Java 17`, `Java 21` |
| `netFrameworkVersion=v4.0` on a site with no other stack | `.NET Framework 4.8` |
| `DOCKER\|mcr.microsoft.com/dotnet/aspnet:8.0.11` | image recorded, `.NET 8.0.11` |
| Container App image `node:20.11.1-alpine` | `Node.js 20.11.1` |
| AKS `1.29.7` | `Kubernetes 1.29` |
| VM `Canonical:…jammy:22_04-lts-gen2` | `Ubuntu 22.04` |

Custom images such as `contoso.azurecr.io/api:2026.11` are recorded but don't produce a runtime. Their contents can't be known from configuration; use Defender for Containers for image-level CVEs.

## Support lifecycle

Lifecycle data comes from a snapshot of [endoflife.date](https://endoflife.date) bundled into the backend. It covers .NET, .NET Framework, Node.js, Python, PHP, Microsoft Build of OpenJDK, PowerShell, AKS Kubernetes, Ubuntu and Windows Server.

| Status | Rule |
|---|---|
| End of life | End-of-support date has passed |
| Ending soon | End of support within 180 days |
| Supported | Otherwise |
| Unknown | Version not in the snapshot |

The backend never calls endoflife.date at runtime. Refresh the snapshot as part of each release:

```sh
python3 -I scripts/refresh-lifecycle.py
```

Preflight's `threat_intel` check warns when the snapshot is more than 120 days old.

## Vulnerability matching with cve.now

[cve.now](https://cve.now) merges the CVE list, GitHub advisories, OSV, NVD, CISA KEV and EPSS into one entry per vulnerability. Canopy Ledger queries it anonymously.

| Stack | How it's matched |
|---|---|
| .NET | `POST /api/v1/check` against the NuGet shared-framework packages `Microsoft.NETCore.App.Runtime.linux-x64` and `Microsoft.AspNetCore.App.Runtime.linux-x64` at the version, de-duplicated by CVE ID |
| Node.js, Python, PHP | `GET /api/v1/search?q=affects:<product>@<version> type:cve`, up to 300 results |
| Java, PowerShell, Kubernetes, OS images | Not covered; lifecycle status only |

> [!LIMIT]
> App Service and Functions runtimes are **platform-patched** and only expose `major.minor`, for example `PYTHON|3.11`. The exact patch level can't be known, so Canopy Ledger checks the **latest patch of that line** from the lifecycle snapshot and marks the result `assumedPatch`. What it reports is the set of advisories that remain unfixed on that line. For end-of-life lines, that's the residual risk you're carrying. Exact versions from container image tags are checked as-is.

### Caching and failure handling

- Results are cached per `feed:stack@version` in the ledger's `meta` table for `CANOPY_CVE_CACHE_HOURS` (default 24).
- Each runtime version is looked up once per scan, however many resources use it.
- If cve.now returns `429`, the scan stops calling it and uses cached results for the rest of the run.
- If cve.now is unreachable, the last cached result is reused even when stale. With no cache, the runtime shows **Feed unavailable** and the scan still succeeds.
- Only absolute `https://` links from the feed are rendered.

An empty result means cve.now had no match. It doesn't prove the runtime is safe.

## Exposure rules

| Resource | Classified as |
|---|---|
| App Service with `publicNetworkAccess=Disabled` | Private |
| App Service with no access rules, an explicit `Any` allow rule, or default action `Allow` | Internet (direct) |
| App Service whose allow rules are all the `AzureFrontDoor.Backend` service tag or VNet subnets, or whose hostname is an Application Gateway / Front Door backend | Internet via gateway |
| App Service with explicit IP allow rules | Internet (IP restricted) |
| Container App without external ingress | Private |
| Container App with external ingress and no IP rules | Internet (direct) |
| AKS private cluster / authorised IP ranges / neither | Private / IP restricted / direct (API server) |
| VM with a NIC public IP / without | Internet (direct) / Private |
| VM scale set | Unknown |

> [!LIMIT]
> NSGs, Azure Firewall, UDRs and private DNS are **not evaluated**. "Internet (direct)" means the resource's own configuration allows it. A firewall in front may still block the traffic.
