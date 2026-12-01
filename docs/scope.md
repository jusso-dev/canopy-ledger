# Canopy Ledger release scope

An on-call engineer can search by Azure resource and find a recently confirmed team to contact. Teams answer at workload level. Operations decides when confirmed answers become Azure tags.

**Pilot measures.** Time a resource-to-owner lookup against a one-minute target. Count successfully delivered requests per workload revision and review cycle. Report unknown owners, conflicting evidence and overdue reviews separately.

**Architecture.** One single-tenant web application, persistent SQLite ledger and CLI. The same inventory and review code runs with a synthetic local adapter or Azure Resource Graph and ARM. Azure App Service Authentication protects the hosted site. Entra object IDs and configured team membership separate reviewer and operator actions. Teams Workflows deliver cards linking to the authenticated review. Existing Azure governance can consume the resulting tags.

**Release boundary.** Public Azure resource inventory and object metadata only. One configurable taxonomy and one support team per workload. Optional services can be added later for deeper Defender findings, cost attribution and automatic directory synchronisation. The pilot does not enforce Azure Policy or manage Azure RBAC.

## 1. Epic · Discover workloads and answer ownership questions

IT operations needs to start with an Azure resource and find the team responsible, with evidence and a last-confirmed date. Deliver a read-only inventory, explainable grouping, configurable classification and resource search.

**Acceptance.** #4 and #5. A clean installation can ingest paginated inventory, group resources within subscription boundaries, find a resource by name or ID, and show unknown ownership explicitly.

**Verification.** Run the offline payroll fixture, then verify search, ambiguous owners, and evidence provenance.

[Create issue 1](https://github.com/yumaitau/canopy-ledger/issues/new?title=Epic%20%C2%B7%20Discover%20workloads%20and%20answer%20ownership%20questions&body=%23%23%20Outcome%0A%0AIT%20operations%20needs%20to%20start%20with%20an%20Azure%20resource%20and%20find%20the%20team%20responsible%2C%20with%20evidence%20and%20a%20last-confirmed%20date.%20Deliver%20a%20read-only%20inventory%2C%20explainable%20grouping%2C%20configurable%20classification%20and%20resource%20search.%0A%0A%23%23%20Acceptance%20criteria%0A%0A%234%20and%20%235.%20A%20clean%20installation%20can%20ingest%20paginated%20inventory%2C%20group%20resources%20within%20subscription%20boundaries%2C%20find%20a%20resource%20by%20name%20or%20ID%2C%20and%20show%20unknown%20ownership%20explicitly.%0A%0A%23%23%20Verification%20and%20dependencies%0A%0ARun%20the%20offline%20payroll%20fixture%2C%20then%20verify%20search%2C%20ambiguous%20owners%2C%20and%20evidence%20provenance.)

## 2. Epic · Collect decisions from workload teams

A team should answer once per workload with minimal interruption. Deliver a Teams request, authenticated team review, redirection, exclusions and expiry.

**Acceptance.** #6 and #7. A designated reviewer can inspect membership, confirm or correct answers, redirect the request and recognise when the decision is out of date.

**Verification.** Verify a team cannot review another team's workload. Exercise a stale request and repeated notifications.

[Create issue 2](https://github.com/yumaitau/canopy-ledger/issues/new?title=Epic%20%C2%B7%20Collect%20decisions%20from%20workload%20teams&body=%23%23%20Outcome%0A%0AA%20team%20should%20answer%20once%20per%20workload%20with%20minimal%20interruption.%20Deliver%20a%20Teams%20request%2C%20authenticated%20team%20review%2C%20redirection%2C%20exclusions%20and%20expiry.%0A%0A%23%23%20Acceptance%20criteria%0A%0A%236%20and%20%237.%20A%20designated%20reviewer%20can%20inspect%20membership%2C%20confirm%20or%20correct%20answers%2C%20redirect%20the%20request%20and%20recognise%20when%20the%20decision%20is%20out%20of%20date.%0A%0A%23%23%20Verification%20and%20dependencies%0A%0AVerify%20a%20team%20cannot%20review%20another%20team's%20workload.%20Exercise%20a%20stale%20request%20and%20repeated%20notifications.)

## 3. Epic · Govern tags and operate the release

Ops needs an exact preview before confirmed answers change Azure metadata. Deliver a restricted tag writer, audit, documented installation and an offline pilot.

**Acceptance.** #8, #9 and #10. Writes require an operator and a fresh, confirmed plan. Partial failures can be retried. A new user can run the pilot from the README.

**Verification.** Prove merge-only writes against a mock ARM endpoint and replay the documented demo with a clean database.

[Create issue 3](https://github.com/yumaitau/canopy-ledger/issues/new?title=Epic%20%C2%B7%20Govern%20tags%20and%20operate%20the%20release&body=%23%23%20Outcome%0A%0AOps%20needs%20an%20exact%20preview%20before%20confirmed%20answers%20change%20Azure%20metadata.%20Deliver%20a%20restricted%20tag%20writer%2C%20audit%2C%20documented%20installation%20and%20an%20offline%20pilot.%0A%0A%23%23%20Acceptance%20criteria%0A%0A%238%2C%20%239%20and%20%2310.%20Writes%20require%20an%20operator%20and%20a%20fresh%2C%20confirmed%20plan.%20Partial%20failures%20can%20be%20retried.%20A%20new%20user%20can%20run%20the%20pilot%20from%20the%20README.%0A%0A%23%23%20Verification%20and%20dependencies%0A%0AProve%20merge-only%20writes%20against%20a%20mock%20ARM%20endpoint%20and%20replay%20the%20documented%20demo%20with%20a%20clean%20database.)

## 4. Discover resources and explain workload membership

Query Azure Resource Graph for explicitly selected subscriptions. Page through results before replacing inventory. Use workload tag or resource group within a subscription. Capture suggested owner tag counts and surface conflicting evidence.

**Acceptance.** An interrupted scan preserves the previous snapshot. A resource moving workloads or joining one invalidates the old review. Subscription boundaries remain visible. Tests cover paging, duplicate names and empty scopes.

**Verification.** Parent #1. Test with two subscriptions, a shared component and conflicting owner tags.

[Create issue 4](https://github.com/yumaitau/canopy-ledger/issues/new?title=Discover%20resources%20and%20explain%20workload%20membership&body=%23%23%20Outcome%0A%0AQuery%20Azure%20Resource%20Graph%20for%20explicitly%20selected%20subscriptions.%20Page%20through%20results%20before%20replacing%20inventory.%20Use%20workload%20tag%20or%20resource%20group%20within%20a%20subscription.%20Capture%20suggested%20owner%20tag%20counts%20and%20surface%20conflicting%20evidence.%0A%0A%23%23%20Acceptance%20criteria%0A%0AAn%20interrupted%20scan%20preserves%20the%20previous%20snapshot.%20A%20resource%20moving%20workloads%20or%20joining%20one%20invalidates%20the%20old%20review.%20Subscription%20boundaries%20remain%20visible.%20Tests%20cover%20paging%2C%20duplicate%20names%20and%20empty%20scopes.%0A%0A%23%23%20Verification%20and%20dependencies%0A%0AParent%20%231.%20Test%20with%20two%20subscriptions%2C%20a%20shared%20component%20and%20conflicting%20owner%20tags.)

## 5. Find owners, business impact and observed security posture

Provide a searchable ops view across workloads and member resources. Show owner, confirmation time, business criticality, classification and independent security evidence. Show unconfirmed, conflicting and overdue queues.

**Acceptance.** Search by resource ID or name reaches its workload and team. Unknown security posture is explicit. At least one observed control or exposure reports its source and limits. Fresh and overdue states use the review interval.

**Verification.** Parent #1. Depends on #4. Test unknowns, conflicts, stale evidence and search.

[Create issue 5](https://github.com/yumaitau/canopy-ledger/issues/new?title=Find%20owners%2C%20business%20impact%20and%20observed%20security%20posture&body=%23%23%20Outcome%0A%0AProvide%20a%20searchable%20ops%20view%20across%20workloads%20and%20member%20resources.%20Show%20owner%2C%20confirmation%20time%2C%20business%20criticality%2C%20classification%20and%20independent%20security%20evidence.%20Show%20unconfirmed%2C%20conflicting%20and%20overdue%20queues.%0A%0A%23%23%20Acceptance%20criteria%0A%0ASearch%20by%20resource%20ID%20or%20name%20reaches%20its%20workload%20and%20team.%20Unknown%20security%20posture%20is%20explicit.%20At%20least%20one%20observed%20control%20or%20exposure%20reports%20its%20source%20and%20limits.%20Fresh%20and%20overdue%20states%20use%20the%20review%20interval.%0A%0A%23%23%20Verification%20and%20dependencies%0A%0AParent%20%231.%20Depends%20on%20%234.%20Test%20unknowns%2C%20conflicts%2C%20stale%20evidence%20and%20search.)

## 6. Capture scoped team confirmations and redirects

Authenticate reviewers with Entra-backed hosting and authorise against configured teams. Let the proposed team confirm or edit business answers, exclude shared resources and redirect to another configured team.

**Acceptance.** Only authorised team members can decide. Confirmation binds to inventory revision and membership. Redirects remove the prior team's authority. Unknown answers stay unknown. Retrying a stale form cannot change state.

**Verification.** Parent #2. Depends on #4. Exercise wrong-team access, corrected answers and exclusions.

[Create issue 6](https://github.com/yumaitau/canopy-ledger/issues/new?title=Capture%20scoped%20team%20confirmations%20and%20redirects&body=%23%23%20Outcome%0A%0AAuthenticate%20reviewers%20with%20Entra-backed%20hosting%20and%20authorise%20against%20configured%20teams.%20Let%20the%20proposed%20team%20confirm%20or%20edit%20business%20answers%2C%20exclude%20shared%20resources%20and%20redirect%20to%20another%20configured%20team.%0A%0A%23%23%20Acceptance%20criteria%0A%0AOnly%20authorised%20team%20members%20can%20decide.%20Confirmation%20binds%20to%20inventory%20revision%20and%20membership.%20Redirects%20remove%20the%20prior%20team's%20authority.%20Unknown%20answers%20stay%20unknown.%20Retrying%20a%20stale%20form%20cannot%20change%20state.%0A%0A%23%23%20Verification%20and%20dependencies%0A%0AParent%20%232.%20Depends%20on%20%234.%20Exercise%20wrong-team%20access%2C%20corrected%20answers%20and%20exclusions.)

## 7. Deliver actionable Teams review requests without duplicates

Send an Adaptive Card through a configured Teams Workflow for each team. Link to the authenticated review with the proposed values and an explanation. Support scheduled reruns and a bounded review interval.

**Acceptance.** A current confirmation suppresses prompts. Identical successful requests are suppressed. Material changes, expiry and redirection make a new review eligible. Failed sends can be retried.

**Verification.** Parent #2. Depends on #6. Use a fake delivery endpoint to check audience, payload and deduplication.

[Create issue 7](https://github.com/yumaitau/canopy-ledger/issues/new?title=Deliver%20actionable%20Teams%20review%20requests%20without%20duplicates&body=%23%23%20Outcome%0A%0ASend%20an%20Adaptive%20Card%20through%20a%20configured%20Teams%20Workflow%20for%20each%20team.%20Link%20to%20the%20authenticated%20review%20with%20the%20proposed%20values%20and%20an%20explanation.%20Support%20scheduled%20reruns%20and%20a%20bounded%20review%20interval.%0A%0A%23%23%20Acceptance%20criteria%0A%0AA%20current%20confirmation%20suppresses%20prompts.%20Identical%20successful%20requests%20are%20suppressed.%20Material%20changes%2C%20expiry%20and%20redirection%20make%20a%20new%20review%20eligible.%20Failed%20sends%20can%20be%20retried.%0A%0A%23%23%20Verification%20and%20dependencies%0A%0AParent%20%232.%20Depends%20on%20%236.%20Use%20a%20fake%20delivery%20endpoint%20to%20check%20audience%2C%20payload%20and%20deduplication.)

## 8. Preview and apply controlled Azure tag merges

Generate a per-resource before/after diff for governed keys from fresh confirmations. Apply only the displayed plan through Azure Resource Manager. Preserve unrelated tags. Recheck current values before each write.

**Acceptance.** Unconfirmed, excluded or stale resources cannot be changed. Wrong-role writes fail. Drift requires a new preview. Partial failures retain per-resource outcomes and successful changes are safe to retry.

**Verification.** Parent #3. Depends on #4 and #6. Test independent tags, changes since preview, replay and partial failure.

[Create issue 8](https://github.com/yumaitau/canopy-ledger/issues/new?title=Preview%20and%20apply%20controlled%20Azure%20tag%20merges&body=%23%23%20Outcome%0A%0AGenerate%20a%20per-resource%20before%2Fafter%20diff%20for%20governed%20keys%20from%20fresh%20confirmations.%20Apply%20only%20the%20displayed%20plan%20through%20Azure%20Resource%20Manager.%20Preserve%20unrelated%20tags.%20Recheck%20current%20values%20before%20each%20write.%0A%0A%23%23%20Acceptance%20criteria%0A%0AUnconfirmed%2C%20excluded%20or%20stale%20resources%20cannot%20be%20changed.%20Wrong-role%20writes%20fail.%20Drift%20requires%20a%20new%20preview.%20Partial%20failures%20retain%20per-resource%20outcomes%20and%20successful%20changes%20are%20safe%20to%20retry.%0A%0A%23%23%20Verification%20and%20dependencies%0A%0AParent%20%233.%20Depends%20on%20%234%20and%20%236.%20Test%20independent%20tags%2C%20changes%20since%20preview%2C%20replay%20and%20partial%20failure.)

## 9. Record review, notification and write history

Persist attributable review decisions and per-resource outcomes. Expose the history to ops and keep webhook credentials, access tokens and unrelated tag values out of audit payloads.

**Acceptance.** A reviewer, operator or scheduled process is identifiable by stable identity. Write failures are visible without losing prior successes. Restart preserves evidence and queue state.

**Verification.** Parent #3. Depends on #6 and #8. Inspect persisted audit after a process restart.

[Create issue 9](https://github.com/yumaitau/canopy-ledger/issues/new?title=Record%20review%2C%20notification%20and%20write%20history&body=%23%23%20Outcome%0A%0APersist%20attributable%20review%20decisions%20and%20per-resource%20outcomes.%20Expose%20the%20history%20to%20ops%20and%20keep%20webhook%20credentials%2C%20access%20tokens%20and%20unrelated%20tag%20values%20out%20of%20audit%20payloads.%0A%0A%23%23%20Acceptance%20criteria%0A%0AA%20reviewer%2C%20operator%20or%20scheduled%20process%20is%20identifiable%20by%20stable%20identity.%20Write%20failures%20are%20visible%20without%20losing%20prior%20successes.%20Restart%20preserves%20evidence%20and%20queue%20state.%0A%0A%23%23%20Verification%20and%20dependencies%0A%0AParent%20%233.%20Depends%20on%20%236%20and%20%238.%20Inspect%20persisted%20audit%20after%20a%20process%20restart.)

## 10. Package installation, pilot configuration and release checks

Ship a local fixture, configuration example, install/run commands, hosted identity and permission setup, and tests for a complete pilot. Document a customer-tenant acceptance checklist.

**Acceptance.** Run from a clean environment without Azure credentials. Verify discovery through review, preview and apply locally. Document scoped read/write roles, persisted storage, Teams setup and limitations of offline verification.

**Verification.** Parent #3. Depends on #4–#9. Keep hosted tenant acceptance separate from local test results.

[Create issue 10](https://github.com/yumaitau/canopy-ledger/issues/new?title=Package%20installation%2C%20pilot%20configuration%20and%20release%20checks&body=%23%23%20Outcome%0A%0AShip%20a%20local%20fixture%2C%20configuration%20example%2C%20install%2Frun%20commands%2C%20hosted%20identity%20and%20permission%20setup%2C%20and%20tests%20for%20a%20complete%20pilot.%20Document%20a%20customer-tenant%20acceptance%20checklist.%0A%0A%23%23%20Acceptance%20criteria%0A%0ARun%20from%20a%20clean%20environment%20without%20Azure%20credentials.%20Verify%20discovery%20through%20review%2C%20preview%20and%20apply%20locally.%20Document%20scoped%20read%2Fwrite%20roles%2C%20persisted%20storage%2C%20Teams%20setup%20and%20limitations%20of%20offline%20verification.%0A%0A%23%23%20Verification%20and%20dependencies%0A%0AParent%20%233.%20Depends%20on%20%234%E2%80%93%239.%20Keep%20hosted%20tenant%20acceptance%20separate%20from%20local%20test%20results.)
