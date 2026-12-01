# Canopy Ledger release scope

An on-call engineer can search by Azure resource and find a recently confirmed team to contact. Teams answer at workload level. Operations decides when confirmed answers become Azure tags.

**Pilot measures.** Time a resource-to-owner lookup against a one-minute target. Count successfully delivered requests per workload revision and review cycle. Report unknown owners, conflicting evidence and overdue reviews separately.

**Architecture.** One single-tenant web application, persistent SQLite ledger and CLI. The same inventory and review code runs with a synthetic local adapter or Azure Resource Graph and ARM. Azure App Service Authentication protects the hosted site. Entra object IDs and configured team membership separate reviewer and operator actions. Teams Workflows deliver cards linking to the authenticated review. Existing Azure governance can consume the resulting tags.

**Release boundary.** Public Azure resource inventory and object metadata only. One configurable taxonomy and one support team per workload. Optional services can be added later for deeper Defender findings, cost attribution and automatic directory synchronisation. The pilot does not enforce Azure Policy or manage Azure RBAC.

## 1. Epic · Discover workloads and answer ownership questions

IT operations needs to start with an Azure resource and find the team responsible, with evidence and a last-confirmed date. Deliver a read-only inventory, explainable grouping, configurable classification and resource search.

**Acceptance.** #4 and #5. A clean installation can ingest paginated inventory, group resources within subscription boundaries, find a resource by name or ID, and show unknown ownership explicitly.

**Verification.** Run the offline payroll fixture, then verify search, ambiguous owners, and evidence provenance.

[GitHub issue #1](https://github.com/yumaitau/canopy-ledger/issues/1)

## 2. Epic · Collect decisions from workload teams

A team should answer once per workload with minimal interruption. Deliver a Teams request, authenticated team review, redirection, exclusions and expiry.

**Acceptance.** #6 and #7. A designated reviewer can inspect membership, confirm or correct answers, redirect the request and recognise when the decision is out of date.

**Verification.** Verify a team cannot review another team's workload. Exercise a stale request and repeated notifications.

[GitHub issue #2](https://github.com/yumaitau/canopy-ledger/issues/2)

## 3. Epic · Govern tags and operate the release

Ops needs an exact preview before confirmed answers change Azure metadata. Deliver a restricted tag writer, audit, documented installation and an offline pilot.

**Acceptance.** #8, #9 and #10. Writes require an operator and a fresh, confirmed plan. Partial failures can be retried. A new user can run the pilot from the README.

**Verification.** Prove merge-only writes against a mock ARM endpoint and replay the documented demo with a clean database.

[GitHub issue #3](https://github.com/yumaitau/canopy-ledger/issues/3)

## 4. Discover resources and explain workload membership

Query Azure Resource Graph for explicitly selected subscriptions. Page through results before replacing inventory. Use workload tag or resource group within a subscription. Capture suggested owner tag counts and surface conflicting evidence.

**Acceptance.** An interrupted scan preserves the previous snapshot. A resource moving workloads or joining one invalidates the old review. Subscription boundaries remain visible. Tests cover paging, duplicate names and empty scopes.

**Verification.** Parent #1. Test with two subscriptions, a shared component and conflicting owner tags.

[GitHub issue #4](https://github.com/yumaitau/canopy-ledger/issues/4)

## 5. Find owners, business impact and observed security posture

Provide a searchable ops view across workloads and member resources. Show owner, confirmation time, business criticality, classification and independent security evidence. Show unconfirmed, conflicting and overdue queues.

**Acceptance.** Search by resource ID or name reaches its workload and team. Unknown security posture is explicit. At least one observed control or exposure reports its source and limits. Fresh and overdue states use the review interval.

**Verification.** Parent #1. Depends on #4. Test unknowns, conflicts, stale evidence and search.

[GitHub issue #5](https://github.com/yumaitau/canopy-ledger/issues/5)

## 6. Capture scoped team confirmations and redirects

Authenticate reviewers with Entra-backed hosting and authorise against configured teams. Let the proposed team confirm or edit business answers, exclude shared resources and redirect to another configured team.

**Acceptance.** Only authorised team members can decide. Confirmation binds to inventory revision and membership. Redirects remove the prior team's authority. Unknown answers stay unknown. Retrying a stale form cannot change state.

**Verification.** Parent #2. Depends on #4. Exercise wrong-team access, corrected answers and exclusions.

[GitHub issue #6](https://github.com/yumaitau/canopy-ledger/issues/6)

## 7. Deliver actionable Teams review requests without duplicates

Send an Adaptive Card through a configured Teams Workflow for each team. Link to the authenticated review with the proposed values and an explanation. Support scheduled reruns and a bounded review interval.

**Acceptance.** A current confirmation suppresses prompts. Identical successful requests are suppressed. Material changes, expiry and redirection make a new review eligible. Failed sends can be retried.

**Verification.** Parent #2. Depends on #6. Use a fake delivery endpoint to check audience, payload and deduplication.

[GitHub issue #7](https://github.com/yumaitau/canopy-ledger/issues/7)

## 8. Preview and apply controlled Azure tag merges

Generate a per-resource before/after diff for governed keys from fresh confirmations. Apply only the displayed plan through Azure Resource Manager. Preserve unrelated tags. Recheck current values before each write.

**Acceptance.** Unconfirmed, excluded or stale resources cannot be changed. Wrong-role writes fail. Drift requires a new preview. Partial failures retain per-resource outcomes and successful changes are safe to retry.

**Verification.** Parent #3. Depends on #4 and #6. Test independent tags, changes since preview, replay and partial failure.

[GitHub issue #8](https://github.com/yumaitau/canopy-ledger/issues/8)

## 9. Record review, notification and write history

Persist attributable review decisions and per-resource outcomes. Expose the history to ops and keep webhook credentials, access tokens and unrelated tag values out of audit payloads.

**Acceptance.** A reviewer, operator or scheduled process is identifiable by stable identity. Write failures are visible without losing prior successes. Restart preserves evidence and queue state.

**Verification.** Parent #3. Depends on #6 and #8. Inspect persisted audit after a process restart.

[GitHub issue #9](https://github.com/yumaitau/canopy-ledger/issues/9)

## 10. Package installation, pilot configuration and release checks

Ship a local fixture, configuration example, install/run commands, hosted identity and permission setup, and tests for a complete pilot. Document a customer-tenant acceptance checklist.

**Acceptance.** Run from a clean environment without Azure credentials. Verify discovery through review, preview and apply locally. Document scoped read/write roles, persisted storage, Teams setup and limitations of offline verification.

**Verification.** Parent #3. Depends on #4–#9. Keep hosted tenant acceptance separate from local test results.

[GitHub issue #10](https://github.com/yumaitau/canopy-ledger/issues/10)
