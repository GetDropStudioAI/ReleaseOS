# REOS-169 independent review: ServiceNow write-back and CAB approval as a gate input

Reviewed 2026-12-14 on `main` at 123c4d4 (story merged in 8fb2980, upgrade 026). No schema change, Jira status not touched.

## Acceptance, line by line

| Line | Proof | Verdict |
|---|---|---|
| Create flow (explicit model and type, approval first) | `ServiceNowWritebackTests`: `A_release_gets_one_change_request_on_the_explicit_model_with_a_link_and_a_replay_changes_nothing`, `By_default_a_change_request_waits_for_approval...`, `A_standard_change_is_created_from_the_template...`, `Switching_it_on_needs_an_explicit_change_type_and_model...`; Domain `ServiceNowWritebackRulesTests` | Proven against the recorded fake |
| Update flow, never moves ServiceNow state | `A_release_change_updates_the_text_without_moving_the_change_state...`, `An_open_release_plans_the_fields_and_never_a_state` | Proven against the fake |
| Close flow (Complete and Aborted) | `A_completed_release_closes_the_change_request_once...`, `An_aborted_release_closes_the_change_request_as_unsuccessful`, `A_release_that_finishes_before_its_change_request_was_created_drops_the_queued_create` | Proven against the fake |
| Replays are idempotent | `...a_replay_changes_nothing`, `A_create_whose_answer_was_lost_finds_its_change_request...` (correlation id), hash ledger (`AppliedHash == DesiredHash`) | Proven against the fake |
| Failures raise alerts | AuthFailed, NoCredentials, RateLimited (+ Retry-After pause), Mismatch (+ retry), ParseError (CAB value) each have a test asserting a SyncAlerts row; `ServiceNowWritebackWorker` raises `SyncEngine/Stalled`. **Gap closed:** the Unreachable path had no test; added `An_instance_url_the_policy_refuses_raises_an_Unreachable_alert_and_sends_nothing` | Proven |
| Disabled connector writes nothing | Workspace off, no settings and host kill switch are tested. **Defect found and fixed:** `ConnectorState.IsEnabled = 0` (the connector switched off) was ignored, so write-back kept sending and reading. See F1 | Fixed, test added |
| CAB approval is a gate input, never certifies | `A_cab_approval_is_stored_as_evidence_against_the_named_gate_and_never_certifies_it`, `An_observation_is_evidence_that_cannot_be_edited...` (trigger), e2e spec 4 (gate keeps its status), no code path writes a gate | Proven |
| OAuth client credentials via Data Protection | `The_client_secret_is_write_only_stored_in_the_credential_store_and_never_audited`, API test `..._never_returned_or_stored_in_the_database`; separate slot `ServiceNowWrite`; error messages carry the status class only (asserted: response body never in `LastError`) | Proven |
| Mismatch never blocks (D9) | Nothing in the service reads or writes release or gate status; a refused close is a Failed row plus alert only | Proven by code reading and the CAB test |
| Research item (Store certification) | `docs/research/05-servicenow-store-certification.md`, partial (criteria are behind the partner login) | Partial, as stated by the story's author |
| "Against a ServiceNow developer instance" | `docs/SERVICENOW_WRITEBACK_CHECKLIST.md` | **Not done.** Human item, needs a real instance. Fake follows documented shapes only |

## Other checks

- **Optimistic concurrency / audit:** every service write stamps `Version`, `LastChangedAt`, `LastChangedByUserId` and writes an AuditEvents row in the same transaction (`Every_row_change_stamps_the_version_and_the_clock_and_has_its_audit_row`). API returns 409 on a stale settings `If-Match` (`ServiceNowWritebackApiTests`). The retry bookkeeping of a held row (`HoldAsync`) bumps `Version` but writes no audit row; deliberate (it is not a state change) and noted for the owner.
- **TimeProvider:** no `DateTime.UtcNow` in the story's files.
- **Secrets:** client secret goes only to the instance's own token endpoint; not logged, audited or returned. Failure alerts and `LastError` carry status class only.
- **UI (tokens, status, controls, dialogs, UTC):** no hard-coded colours, checkboxes or switches in `src/servicenow`. Every state is a StatusChip with words. Every outward act (switch on and off, ask, approve, run a pass, remove client) is a ConfirmDialog; removal is `destructive`. Times use `Time` / `When`. Axe passes in light and dark (e2e).
- **Background failures:** worker catches, logs, raises `SyncEngine/Stalled` (never silent).

## Findings

**F1 (fixed): a disabled ServiceNow connector did not stop write-back.** `ApplyDueAsync` and `ObserveCabAsync` read `ConnectorState` only for its `BaseUrl`. With `IsEnabled = 0` they still fetched a token, wrote and read. Now both return without any call (rows stay queued and resume when the connector is enabled again). Tests: `A_disabled_connector_writes_and_reads_nothing_and_the_queue_waits_until_it_is_enabled_again`. *Built to:* a disabled connector stops the write-back as well as the poller. Say if wrong.

**F2 (not changed, owner's call): the same gap exists in `JiraWritebackService`** (`ConnectorState` read only for the URL, line ~284). Out of this story's files.

**F3 (not changed): `PUT .../writeback` without `If-Match` is accepted** and overwrites. This is `ServiceBase.VersionMismatch`'s general behaviour (null means "no check"), shared by the other services, so not changed here.

**F4 (note): the CAB panel on the release swallows a load error** (renders nothing) by design; the failure is on Sync health. Acceptable, but a person looking only at the release sees no hint.

**F5 (note):** `dotnet build` shows 14 NU1903 warnings (`Microsoft.Bcl.Cryptography` 10.0.2 advisory) in test projects. Pre-existing and not this story's; no warning comes from the story's code.

## Verification run

- `dotnet build`: 0 errors; only the NU1903 warnings above.
- `dotnet test` Infrastructure (ServiceNow*, 33 after the two new tests), Api (ServiceNow, EndpointRoleMatrix, WorkspaceIsolation), Domain (ServiceNow): all green.
- `npx tsc -b`: clean. `npm test`: 448 / 448.
- Playwright `specs/servicenow-writeback.spec.ts`: 6 / 6.

## Not done

A create, update and close run against a real ServiceNow developer instance (checklist above). Jira status left In Review.
