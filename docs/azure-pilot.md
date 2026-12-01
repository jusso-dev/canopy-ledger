# Single-tenant Azure pilot

Use a dedicated pilot resource group with representative workloads and a nominated reviewer. Azure hosting, Teams workflows and identity configuration are tenant-operated. Local verification uses synthetic data. Record live results in [tenant acceptance issue #11](https://github.com/yumaitau/canopy-ledger/issues/11).

## Host and identity

1. Use one Linux Azure App Service instance with Python 3.11 or newer. Install this package into the runtime. For App Service source deployment this repository includes a root requirements file for Oryx. Configure the startup command as `gunicorn --workers 1 --threads 4 --timeout 180 --bind 0.0.0.0:8000 'canopy.web:create_app()'`.
2. Turn on **App Service Authentication**. Add the Microsoft identity provider with a single-tenant app registration, a tenant-specific issuer and this app's audience. Require authentication for all routes, enable HTTPS Only, and redirect unauthenticated browser users to sign-in. All traffic must pass through App Service Authentication. The worker consumes its injected principal header; running the worker on a directly reachable port would let a caller supply headers. Keep the app inaccessible until this boundary is verified. [Microsoft setup](https://learn.microsoft.com/en-us/azure/app-service/configure-authentication-provider-aad)
3. Enable the app's managed identity. Grant **Reader** at each inventory subscription. Grant **Tag Contributor** only on approved pilot resource groups or resources. Resources outside write scope can still be discovered. The preview uses tag reads; apply uses ARM tag merge. Grant no user account these roles on the application's behalf. User-assigned identity is supported via `managed_identity_client_id` in the tenant configuration.
4. Copy `examples/tenant.json` to a path outside the public web root. Replace every example identifier. `operators` and team `members` take **user object IDs** from this tenant. The pilot uses explicit membership. A reviewer must belong to the selected support team to confirm. Operators can route a workload and apply tags. Give each team a contact suitable for on-call use.
5. Set `CANOPY_MODE=azure`, `CANOPY_CONFIG` to the absolute JSON path and `CANOPY_DB` to a writable persistent SQLite file outside the web root. Run a single app instance and all ledger commands against that same file. Verify filesystem locking, restart persistence and backup/restore on the chosen storage before onboarding teams. Use a quiesced copy or the SQLite backup API. A restored ledger includes review, delivery and session state. Restrict access to it.
6. Set `public_url` to the authenticated HTTPS origin. Choose three distinct `tag_keys` matching your tagging convention and define plain-language answers for `classification` and `criticality`. The config keys become tag values. Use a separate pilot database or deliberately re-review existing decisions when changing the taxonomy or the meaning of a label.

## Teams and scheduled operation

Create a Teams Workflow using **When a Teams webhook request is received** with a subsequent action to post the Adaptive Card into the intended team's channel. Configure the trigger for a secret URL callable by this app. The sender supports the URL-based trigger without an OAuth bearer grant. If the tenant disables that trigger mode, use the authenticated review URL directly for the pilot. Assign workflow co-owners for continuity.

Store each workflow URL in a protected app setting or Key Vault reference. The team configuration names that setting in `workflow_env`. Never put the URL in source control. Confirm the destination channel using synthetic data first. The card contains the workload name, proposed business metadata and tag counts. [Microsoft Teams webhook workflow](https://support.microsoft.com/en-us/office/create-incoming-webhooks-with-workflows-for-microsoft-teams-8ae491c7-0394-4861-ba59-055e33f75498)

From the deployed runtime, with the same managed identity, configuration and database as the web process, run:

```sh
canopy scan
canopy notify
```

Schedule these commands in sequence at the required cadence (for example, an hourly job invoking the installed commands). Run notifications after a successful scan. A failed or truncated scan preserves the previous inventory. Overlapping scans that see intervening ledger changes must be retried. Set an alert on a nonzero exit. Teams acceptance suppresses duplicates for that revision; a delivery accepted immediately before a process crash or network timeout can be repeated. An accepted workflow still needs its Teams posting action to succeed. Unassigned workloads await an operator in the dashboard.

## Controlled roll-out

- With a fresh browser session, open a workload URL. Confirm Entra sign-in is required. An unlisted user must be denied. Confirm reviewers see only workloads routed to their team and cannot access the audit or apply actions.
- Discover two pilot workloads. Check names and resource IDs against Azure. Route one to the correct team, confirm it from the card, and exclude a shared component. Record the time from a resource name to its team contact.
- Preview a workload with an unrelated existing tag. Apply, inspect ARM, rerun discovery, and check audit history. Confirm the unrelated tag and excluded resource stayed intact. Use this small pilot to validate which resource types support tagging.
- Change a governed tag between preview and apply. Check the per-resource drift result. Verify that a resource outside the write scope records failure and that retrying a partial batch retains successful changes.
- ARM merge has no app-level compare-and-swap. An external writer may race the final read and PATCH. The app checks again after writing and reports unverified outcomes. Coordinate tag ownership with Azure Policy and infrastructure-as-code to prevent competing writers.
- Review the three queues and successful workflow deliveries periodically. The database contains inventory metadata, support contacts, decisions and resource IDs. Apply the tenant's access, retention and backup policies.

## Pilot limits

Public Azure only. Queries cover resources visible to the managed identity. Read permission loss can reduce returned inventory on a successful scan. Grouping uses a subscription and tag or resource-group name. A shared resource can be excluded, and its independent owner can be represented by moving it to a separately tagged workload. The first release does not automatically reassign it. Records with a stale confirmation carry their previous answers for review. A permitted new confirmation is required before any new tag plan.
