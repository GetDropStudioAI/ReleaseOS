# REOS-171 independent review: GitHub deployment protection rule

Reviewed at `4815887` on branch `reos-review-171`. No schema change; no Jira status moved.

## Acceptance, line by line

| Line | Proof |
|---|---|
| Custom protection rule (App with Deployments read/write + the protection event) | `GitHubProtectionRulesTests.The_protection_App_asks_for_Deployments_write_and_Metadata_read_and_nothing_else_and_one_event`; `GitHubProtectionApiTests.An_App_with_more_permission_...is_refused_and_nothing_is_stored` |
| On each request, check the linked release's gate; approve or reject with a comment that links back | `A_deployment_is_held_until_the_gate_is_Certified_then_approved_with_a_comment_that_links_back_and_the_gate_is_never_written`; `GitHubProtectionRulesTests.The_comment_links_back_only_when_...` |
| Read-only on gates | `GitHubProtectionDecisionService` writes only `GitHubProtectionDecisions` and audit rows (code read, no `StageGates`/`ReleaseTrains` write path). The Api test asserts the gate row (status/version/LastChangedAt) and the gate audit count are unchanged by the flow. The DB also refuses an approval unless the gate is Certified/Waived |
| Known limits recorded | `The_known_limits_of_GitHub_are_recorded` (+ shown on the tab, Playwright test 3) |
| Held until Certified | same Hold→Approve test; Pending/InProgress/etc. hold in `A_gate_decides_the_deployment_and_only_Certified_or_Waived_approves` |
| Rejected with readable reason if Failed | `A_deployment_whose_gate_is_already_Certified_is_approved_at_once_and_one_whose_gate_Failed_is_rejected_with_the_reason`; unplaceable/no rule also reject with a reason |
| Decisions audited | Hold/Approve/Reject/Expire/Recheck/Delivered/DeliveryFailed each write an `AuditEvents` row (actor NULL = system, filed under the release); asserted in the Hold→Approve test |

## Specific checks

- **Signature**: HMAC-SHA256 over the raw body, constant-time compare (`FixedTimeEquals`), checked *before* any decision work. Missing/wrong → 401, one alert (deduplicated), bounded audit rows, no decision, no GitHub call. Unknown/revoked App or module off → 404. Independent HMAC computation tested. **Added test** for a signature taken from one body and sent with another (tamper) → 401.
- **Replay**: `X-GitHub-Delivery` is the idempotency key; a held deployment re-asked under a new delivery id is the same wait. Repeats are counted, never re-decided or re-sent. **Added test**: a replayed delivery of a rejected request stays Rejected and sends nothing.
- **Time**: all timestamps from the injected `TimeProvider` (grep: no `UtcNow`/`DateTime.Now` in the story's files). 30-day expiry is tested with the fake clock.
- **Secrets**: key and webhook secret live in the per-tenant secret store; audit rows say "never the key or the secret"; `The_credentials_never_print_their_values` and the Api "no answer carries the key or the secret" test cover logs/responses; the callback URL in the body is never called.
- **UI**: `DeploymentGate.tsx` uses the shared components, no colours/hex in `deploygate.css`, no checkbox/radio/switch (asserted in Playwright), every state-changing action goes through `ConfirmDialog` (revoke and remove-rule destructive), `<Time>` shows UTC with local time, axe clean in light and dark.

## Findings

1. **Replay with a fresh `X-GitHub-Delivery` header (not fixed, judgement call).** The delivery header is not covered by the signature. A captured, validly signed body replayed with a new delivery id and *no held row* for that deployment is recorded as a new decision, re-judged against the gate as it is now, and answered to GitHub again. Effects are bounded: the verdict is computed from live gate state (never from the body), GitHub answers 422 for a run no longer waiting (handled as "gone", not retried, alert raised), and the address/App are rate limited. Closing it fully would dedupe on (repository, deployment id, run id) for decided rows too, but GitHub re-requests the same deployment/run after a re-run, so that could wrongly suppress a legitimate re-request. *Built to leave as is; say if you want a dedupe window (e.g. same run id decided within N minutes).*
2. **Waived approves.** Acceptance says "held until Certified". Built (before this review) to treat `Waived` as satisfied, as the rest of the app does; documented in the reason text and the DB rule. *Say if wrong.*
3. **Build warnings.** `dotnet build` reports 14 warnings, all `NU1903` (known vulnerability in `Microsoft.Bcl.Cryptography` 10.0.2, a transitive package) across several projects. Not caused by this story and not story-owned; not changed.

## Verified locally

`dotnet build` (0 errors, 14 NU1903 warnings above); Domain/Infrastructure/Api tests filtered to `GitHubProtection` (20 + 5 + 17 pass); `npx tsc -b`; `npm test` (448 pass); Playwright `deployment-gate.spec.ts` (10 pass). Not run: the full regression and the real-GitHub human check from the Jira comment (needs a GitHub plan with custom protection rules).

## CI follow-up (Windows)

`build-test (windows-latest)` failed `Only_administrators_connect_...` with an `IOException`: the test read `app.db` with `File.ReadAllBytes` while SQLite held it open, which Windows refuses (Linux and macOS allow it). Fixed in the test only: the file is opened with `FileShare.ReadWrite`, and the `-wal` file is now scanned too. The same job also failed `ResidencyPolicyTests` and two `DrDrill` tests, which this story does not touch; they are not changed here.
