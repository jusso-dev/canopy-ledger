# Canopy Ledger

Find the team responsible for an Azure workload, see what an outage would mean, and turn confirmed answers into resource tags. Teams review a workload once. Operations sees the evidence and decides which tag changes to apply.

## Try the local pilot

Requires Python 3.11 or newer. The demo uses six synthetic resources and a local SQLite database.

```sh
python3 -m venv .venv
. .venv/bin/activate
python -m pip install .
canopy scan
canopy notify
canopy serve
```

Open **http://127.0.0.1:8000**. Search for **payroll-web**. Payroll has two resources tagged for Finance Systems and one with no owner tag. Reporting has conflicting evidence. Archive has no owner suggestion.

1. Open Payroll and inspect the owner tag counts and observed public network access for each resource.
2. Switch the demo role in the footer to **Finance Systems reviewer**. Open Payroll, choose the data classification and outage impact, then **Confirm workload**. Optionally exclude shared resources. Leave shared-sql included to see a tag change in this example.
3. Switch to **Operations**, open Payroll and select **Preview tag changes**. Inspect the before and after values. Apply the preview to the fixture, then open **Audit history**.
4. Run `canopy scan` and `canopy notify` again. An unchanged, confirmed workload stays confirmed. Demo notifications record simulated delivery locally.

## How governance works

- **Discovery.** Resource Graph queries the configured subscriptions. The workload tag groups resources within a subscription. The resource group supplies the fallback name. Tag counts explain suggestions. A unique, recognised owner becomes the proposed team. Ops routes ambiguous or unassigned workloads.
- **Team review.** Each team receives a Teams Workflow card linking to its authenticated review. A team member can confirm, correct, exclude resources or redirect the request. Unknown classifications remain visible. A team contact can be a shared mailbox or on-call alias.
- **Security and importance.** Reviewers describe the data and outage impact through the organisation's taxonomy. A separate read-only column shows Azure's reported `publicNetworkAccess` property, including Unknown. It reports configuration only. Firewall rules, private endpoints and actual internet reachability require separate evidence.
- **Writing tags.** An operator previews current ARM values. Apply rechecks the confirmation and each resource before merging governed keys. Excluded resources and unknown answer fields receive no writes for those decisions. Unrelated tags are retained. A preview expires after 15 minutes.
- **Freshness.** Membership, governed evidence or observed public network access changes invalidate confirmation on the next scan. Time-based expiry sends a workload to the overdue queue. The scheduler suppresses repeat cards for the same review cycle after Teams accepts delivery.

## Run in your tenant

Follow the [Azure pilot runbook](docs/azure-pilot.md) and edit the [tenant configuration](examples/tenant.json). The pilot uses Azure App Service Authentication, managed identity, Resource Graph and ARM. Teams delivery uses a workflow per team. The dashboard does not require Dynamics, Dataverse or Power Pages.

## Development

```sh
python -m pip install -e .
python -m unittest discover -s tests -v
```

[Scope and issue acceptance criteria](docs/scope.md) · [Discovery epic](https://github.com/yumaitau/canopy-ledger/issues/1) · [Team reviews epic](https://github.com/yumaitau/canopy-ledger/issues/2) · [Governance epic](https://github.com/yumaitau/canopy-ledger/issues/3)

Apache-2.0.
