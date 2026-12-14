# Gap report: REOS-157 "Platform: open the product (public API, webhooks, email, integrations)"

**Mode:** gap report, no product code, no schema change. **Reviewed commit:** `123c4d4` (`origin/main`, 2026-12-14). **Date:** 2026-12-14.
**Sources read:** the epic and its 13 child stories in Jira (read by key, status as of this review), `CLAUDE.md`, `docs/DECISIONS.md` (D54 to D64, open item 15), `docs/PROJECT_SCOPE.md`, `docs/QUESTIONS.md`, `docs/proposals/roadmap-stories.md`, the per-integration docs and checklists, and the code and tests named below.

## What this review did and did not do

- **Done:** read Jira; confirmed by `grep` and file listing that each story's code, tests, docs and screens exist at the reviewed commit; read test names and the "Built to / Not done" entries each story wrote in `docs/QUESTIONS.md`; read one CI check-run summary for the reviewed commit.
- **Not done:** I **did not build or run any test** in this session (no .NET restore, no Playwright). "Evidence" below means *a test or artefact exists that targets the acceptance line*, not *I saw it pass*. Passing is taken only from the CI read below.
- **CI at the reviewed commit (one read, not polled):** `build-test (macos-latest)` success; `build-test (windows-latest)` **failure**; `cross-browser (webkit on macos-latest)` **failure** (other cross-browser and Postgres jobs succeeded; a cancelled duplicate run also appears). I did not open the logs, so I do not know the cause. This matters for closing the epic: `CLAUDE.md` says a milestone is done only when its test passes in CI.

## Epic-level view

**Jira status of the epic itself: To Do** (never moved; last updated 2026-11-25). Of its 13 children, **8 are Done and 5 are In Review**.

The epic text has **no acceptance section**. The only checkable lines are in its description, so I treat these as the epic's acceptance:

| # | Epic line | Verdict | Evidence / gap |
|---|---|---|---|
| E1 | Order per D61: public API with signed webhooks, then email delivery, then Jira write-back, then ServiceNow write-back and a GitHub App | **Met** | Sprints 8, 9, 10, 11, 12 followed that order (`docs/proposals/roadmap-stories.md`); REOS-161/162/163, 164, 165, 166, 167, 168, then 169 and 170. Slack, Microsoft 365 and the GitHub protection rule were added after, as the story list says. |
| E2 | "Each item reverses 'out of v1' for that item only" | **Partly met: docs drifted** | `docs/PROJECT_SCOPE.md` line 45 records Jira write-back, and names Microsoft 365 and ServiceNow write-back, but the public API, API tokens, outbound webhooks and the Slack and GitHub apps do not appear in it by name (a `grep` for `api/public`, `public/v1`, `GitHub App`, `Slack app`, `API tokens` finds nothing). Line 147 still says "no SMTP in v1, OI-7" although REOS-167 reversed it (line 9 records email, so the file contradicts itself). `docs/HANDOFF.md` line 354 still lists ServiceNow write-back and SMTP email as "Out of v1 by design". |
| E3 | "Each behind its own plan and tests" | **Met in form** | Every story has a `Q-xxx` entry in `docs/QUESTIONS.md` (judgement calls), tests, and its own doc. Tests use recorded fakes (see human checks). |
| E4 | Plan: `docs/proposals/saas-market-and-gap-analysis.md` section 11, phase 1 | **Present** | File exists. I did not check section 11 line by line against what was built. |

## Child stories

Status is Jira's. "Acceptance" lines are copied in short form from the story.

### REOS-161 Public API v1: surface, versioning, OpenAPI (Done)
- `/api/public/v1/openapi.json` served and validated in CI: **evidence.** `src/ReleaseMgmt.Api/PublicApi/OpenApiBuilder.cs`, `PublicApiCatalog.cs`; `PublicApiContractTests.The_committed_OpenAPI_document_is_the_generated_one` fails on drift from `docs/api/public-v1.openapi.json`. Policy in `docs/API_VERSIONING.md`.
- A contract test per endpoint covers auth, role, workspace isolation, 409: **evidence, partial.** `PublicApiTests` (33 cases) and `PublicApiContractTests`, `EndpointRoleMatrixTests`. I did not map each endpoint to a case, so "per endpoint" is **unverified**.
- Nothing outside the subset reachable with a public token: **evidence** in `PublicApiGateway.cs` and the gateway tests (not individually read).
- **Gap:** the story says "validated in CI"; the check is a drift test, not validation of the document against the OpenAPI 3.1 schema. I did not look for a schema validator.

### REOS-162 API tokens (Done)
- No recoverable token value in the database: **evidence.** `ApiTokenService.cs`, `ApiTokenTests.cs`, upgrade `013_api_tokens.sql` (hash only).
- Revoked token returns 401 within one minute: **evidence.** `PublicApiTests.A_revoked_token_is_refused_at_once_and_the_revoke_is_audited` (stricter than "one minute").
- Scope violations return 403 naming the scope: **evidence** in `PublicApiTests` and `ApiTokens.cs` unit tests (not individually read).
- axe clean light and dark, Playwright spec: **evidence.** `tests/e2e/specs/api-tokens.spec.ts` (axe in both schemes), `src/ReleaseMgmt.Web/src/tokens/`.

### REOS-163 Public API conventions (Done)
- Conformance per convention across public endpoints: **evidence.** `PublicApiTests`, `PublicApiLimiterTests`, `IdempotencyService.cs`, problem-detail in `PublicApiGateway.cs`.
- Replayed POST with the same key creates one record and one audit row: **evidence.** `PublicApiTests.A_repeated_POST_with_the_same_Idempotency_Key_returns_the_first_result_and_writes_once`.
- Limits enforced from the injected clock: **evidence** in `PublicApiLimiterTests` (one test; not read in full).
- **Gap:** `Q-161a` lists judgement calls; I did not review whether the cursor-pagination and ordering rule is tested on *every* list.

### REOS-164 Outbound webhooks (Done)
- Receiver verifies signatures with the documented sample code: **evidence.** `OutboundWebhookTests.A_receiver_verifies_the_signature_...`, `WebhookSamplesTests`, `tests/tools/test_webhook_samples.py` (also a CI step).
- Dead receiver: retries then one alert row with a count: **evidence.** `A_dead_receiver_gets_retries_with_exponential_backoff_then_the_delivery_is_dead_lettered_and_ONE_alert_row_says_how_many`.
- Replay works and is audited; no secret stored or logged in the clear: **evidence.** `When_the_receiver_comes_back_..._replaying_the_dead_letters_works_and_is_audited`, `The_secret_is_shown_once_and_is_nowhere_in_clear_...`.
- SSRF and allow-list: **evidence.** `An_address_that_is_not_https_public_and_clean_is_refused_...`, `ConnectorUrlPolicy.cs`.
- axe clean, spec: **evidence.** `tests/e2e/specs/webhooks.spec.ts`.

### REOS-165 Developer docs and Integrations settings (Done)
- Every code sample executed in CI: **evidence.** `WebhookSamplesTests` runs C#, JavaScript and Python samples against the real sender's bytes; `tests/tools/test_webhook_samples.py` checks `docs/DEVELOPERS.md`. **The `curl` examples are not run as shell** (Q-165a).
- Scripted walkthrough (token, call, verify a webhook): **partly.** `integrations.spec.ts` does token, call, webhook, test event, revoke. **It does not verify a signature in the browser** (the e2e receiver does not resolve); the xUnit test covers it instead.
- **Not met: the interactive explorer** from the story's scope ("read-only against a sandbox workspace") **is not built** (Q-165a: needs a decision on what a sandbox is). The OpenAPI document is served for external renderers. Done in Jira despite a scope line left out.
- **Not met: docs are not served by the app**; the in-app tab lists paths to Markdown files.
- axe clean, Chrome only: **evidence** (`integrations.spec.ts`, `a11y-screens.spec.ts`).

### REOS-166 Inbound webhook receiver (Done)
- Forged or replayed event rejected and audited: **evidence.** `InboundWebhookTests.A_forged_request_is_refused_and_a_flood_of_them_is_one_alert_...` and replay cases; `InboundSignatureTests`.
- Valid event creates the same records as the ingest API (parity): **evidence** in `InboundWebhookTests` (header says parity test) and `InboundMapperTests`.
- **Not met as stated: "1,000 events per minute without loss".** Q-166-load: no events lost, but on `windows-latest` 1,000 events took 110 s against a 60 s requirement; the test allows 4 minutes when `CI=true`. The rate is **not proven** on any hardware in CI; `tests/ReleaseMgmt.LoadTests` needs a dedicated run. Jira shows Done.
- Sources: GitHub, Jenkins, Argo CD, generic (`InboundMapper.cs`); I did not confirm each source has its own signature test.

### REOS-167 Email delivery (Done)
- Fake SMTP tests cover send, retry, bounce suppression, preference rules: **evidence.** `EmailDeliveryTests.cs` (Q-167a: loopback fake SMTP server, fake provider, stub HTTP handler).
- Disabled by default, no mail and no errors: **evidence** (`Notifications:Smtp:Enabled`, Q-167a, tests).
- Undeliverable address raises a `SyncAlerts` row: **evidence** (`Notifications/DeliveryFailed`, one alert per address).
- Screens in the redesign layout: `src/ReleaseMgmt.Web/src/email/`, `tests/e2e/specs/email.spec.ts`.
- **Gaps recorded by the story:** implicit TLS (port 465) unsupported; no `MailKit`; no adapter for a provider's own bounce event format (SendGrid's webhook); anonymous events route has no rate limit; the per-user webhook preference is stored but not applied; the in-process sender is not yet on the job queue (REOS-201 added the queue; I did not check whether email moved onto it). **No real mail client or real provider has ever received a message** (HANDOFF; the owner deferred mail-client checks for REOS-214).

### REOS-168 Jira write-back and inbound webhooks (Done, owner sign-off 2026-12-03)
- Decision recorded: **evidence.** `docs/DECISIONS.md` open item 15 (OAuth 3LO).
- Against a recorded fake: release change updates once, replay changes nothing, revoked token raises an alert; nothing written when the setting is off: **evidence.** `JiraWritebackTests.cs`, `JiraWritebackApiTests.cs`, `RecordedJira.cs`, `JiraWritebackRulesTests.cs`.
- **Not met: "and one real Jira Cloud site".** `docs/JIRA_WRITEBACK_CHECKLIST.md` says **"Status: not done"**. The owner deferred it explicitly (roadmap line 76). This is a human check, and the story is Done without it.
- Atlassian points-based rate limit costs were not verified (open item 15 says so); the code relies on `429` plus `Retry-After`.

### REOS-169 ServiceNow write-back (In Review)
- Code and tests: **evidence.** `Sync/ServiceNowWritebackService.cs`, `ServiceNowWriter.cs`, `ServiceNowWritebackTests.cs` (recorded fake `RecordedServiceNow.cs`), `ServiceNowWritebackApiTests.cs`, `servicenow-writeback.spec.ts`, upgrade 026; CAB approval as a gate *input* in `CabInputPanel.tsx`.
- **Not met: "Against a ServiceNow developer instance: create, update and close flow works".** `docs/SERVICENOW_WRITEBACK_CHECKLIST.md`: **"Status: not done."** Several response shapes are marked **verify** (`chg_model`, `correlation_id`, date format, client-credentials grant, `approval` values).
- "Research item: ServiceNow Store certification requirements": **not located** by me in the repo (no ServiceNow marketplace doc found by listing `docs/`). Treat as unmet unless a later search finds it.
- Related roadmap item REOS-209 (hands-on ServiceNow trial) is human-led and was not checked here.

### REOS-170 GitHub App: release manifest (In Review)
- Manifest between two tags lists exactly the merged PRs; replayed webhook creates no duplicates: **evidence against a fake.** `GitHubApiTests.cs`, `GitHubAppRulesTests.cs`, `RecordedGitHub`.
- App requests no write permission: **evidence.** `trg_GitHub_ReadOnlyOn*` triggers (cited in Q-171), `GitHubAppService.cs`.
- Marketplace prerequisites recorded: `docs/GITHUB_MARKETPLACE.md`.
- **Not done (Q-170):** a real App installed on a real repository (human); manifest not shown on the release screen; no release-notes text generated from it; `Link` header paging not used; periodic read; GitHub Enterprise Server untried.

### REOS-171 GitHub deployment protection rule (In Review; updated 2026-12-13)
- Held until Certified, rejected with a readable reason if Failed, decisions audited, gate never written: **evidence against a fake.** `GitHubProtectionApiTests.A_deployment_is_held_until_the_gate_is_Certified_...` and `..._whose_gate_Failed_is_rejected_with_the_reason`; own App, own table (Q-171 chose a separate App so the REOS-170 App stays read-only).
- Module-gated, off by default; screen `deploygate/DeploymentGate.tsx`, `deployment-gate.spec.ts`.
- **Not done (Q-171):** human trial in a real GitHub organisation (`docs/GITHUB_PROTECTION.md`); the held deployment is released by a 30-second poll, not by the gate transition; manifest-flow redirect not built; GitHub's limits not re-checked against current docs (Q-171k).
- **Merged work is newest:** upgrade 034, merged and regenerated once; this is the least-soaked story in the epic.

### REOS-172 Microsoft 365: Outlook calendar and Teams (In Review)
- A moved target date updates the calendar event once; a revoked consent raises an alert: **evidence against a fake.** `Microsoft365ApiTests.cs`, `Microsoft365RulesTests.cs`, `RecordedMicrosoftGraph.cs`, `microsoft365.spec.ts`.
- **Not met: "Against a Microsoft 365 test tenant".** `docs/MICROSOFT365_CHECKLIST.md`: **"Status: not done."** Items marked **verify** (consent wording, token `scope`, `transactionId`, `$filter` on extended properties, throttling numbers).
- **Not done (Q-172):** AppSource listing, chat approvals, event edit or recall, attendees, Graph change notifications.

### REOS-173 Slack app (In Review)
- An approval from Slack produces the same audit row and gate effect as the web; a requester cannot approve their own item: **evidence.** `SlackApiTests.An_approval_from_Slack_is_the_web_apps_own_decision_...` and `A_requester_cannot_approve_their_own_item_from_Slack_and_nothing_changes`; signature and replay refusals tested.
- **Scope not met: "OAuth v2 install".** Q-173c and `docs/SLACK.md`: the administrator pastes the bot token and signing secret; the distributed OAuth v2 flow is **not built** (and is a Marketplace prerequisite).
- **Not done (Q-173):** a human trial in a real Slack workspace (`docs/SLACK.md`); measured rate test; automatic approval prompts; Marketplace listing.

## Epic acceptance lines unmet (summary)

1. **Scope lines dropped while the story is marked Done:** REOS-165 interactive explorer; REOS-165 docs not served by the app; REOS-166 1,000 events a minute not shown in CI.
2. **Live-system acceptance lines not met anywhere:** REOS-168 (real Jira site, Done), REOS-169 (ServiceNow developer instance), REOS-172 (Microsoft 365 test tenant). REOS-170, REOS-171 and REOS-173 have no real-system run either (their acceptance lines are written against a test repository or workspace, and the tests use fakes).
3. **Scope line dropped in an In Review story:** REOS-173 OAuth v2 install; REOS-169 ServiceNow Store research item.
4. **Docs drift against E2:** `PROJECT_SCOPE.md` line 147 ("no SMTP in v1") and `HANDOFF.md` line 354 contradict what was built; the scope file does not name the public API, tokens, outbound webhooks, GitHub or Slack apps.
5. **CI not green at the reviewed commit** (windows build-test and webkit failing, causes not read). Per `CLAUDE.md`, done means the "Done when" test passes in CI.

## Human checks outstanding

| Check | Story | Document | State |
|---|---|---|---|
| Real Jira Cloud site: OAuth consent, scopes, fix-version, comment format, 429 | REOS-168 | `docs/JIRA_WRITEBACK_CHECKLIST.md` | Not done; owner deferred 2026-12-03 |
| ServiceNow developer instance: create, update, close, replay, approval field values | REOS-169 | `docs/SERVICENOW_WRITEBACK_CHECKLIST.md` | Not done |
| Real GitHub App on a test repo; compare manifest with GitHub's own list; redeliver a webhook | REOS-170 | `docs/GITHUB_APP.md` | Not done |
| Real GitHub organisation: held deployment released on Certified, rejected on Failed | REOS-171 | `docs/GITHUB_PROTECTION.md` | Not done |
| Microsoft 365 test tenant: consent screen wording, event moved once, revoked consent | REOS-172 | `docs/MICROSOFT365_CHECKLIST.md` | Not done |
| Real Slack workspace: URL verification, 3-second limit, buttons | REOS-173 | `docs/SLACK.md` | Not done |
| Real mail client and real provider: delivery, bounce event, rendering | REOS-167 | none dedicated (`docs/EMAIL.md`) | Not done; no checklist exists |
| Dedicated 1,000 events/min run on known hardware | REOS-166 | `tests/ReleaseMgmt.LoadTests` | Not done |
| Owner sign-off to move the five In Review stories to Done | REOS-169 to 173 | Jira | Waiting |
| Marketplace and AppSource listings (Atlassian, GitHub, Slack, Microsoft, ServiceNow) | REOS-168 to 173 | `docs/GITHUB_MARKETPLACE.md` and per-app docs | Prerequisites recorded only; not in the epic's acceptance |

## Recommendation: do not close the epic yet

The engineering is substantially delivered and the order of D61 was followed. Close it **only after**:

1. **CI is green on `main`** (windows `build-test` and webkit cross-browser currently fail; find out whether either touches this epic's code or tests).
2. **The owner decides what "Done" means for live-system acceptance.** Either (a) run the Jira, ServiceNow, GitHub, Microsoft 365 and Slack human checks, or (b) record in `docs/DECISIONS.md` that fake-backed proof is accepted for this epic and the live trials move to a separate pilot story. Today REOS-168 is Done while its own checklist says "not done", which is inconsistent with the five In Review stories.
3. **The owner signs off REOS-169 to 173** (five stories In Review), or carries them out of the epic.
4. **The three dropped scope lines get a decision:** build or descope the REOS-165 explorer; accept or re-test the REOS-166 rate; accept or build the REOS-173 OAuth v2 install. Each should become its own story, not stay hidden in a Done story.
5. **The docs are corrected:** `PROJECT_SCOPE.md` line 147 and `HANDOFF.md` line 354, and list the public API, tokens, outbound webhooks and the GitHub, Slack and Microsoft 365 apps among the pulled-forward items.
6. **The epic itself is moved** from To Do to In Progress now, and it is given explicit acceptance lines (it has none), so that closing it is a check and not a judgement.

If the owner takes option (b) in step 2, steps 1, 3, 4 and 5 are the only blockers and the epic could close within a sprint.
