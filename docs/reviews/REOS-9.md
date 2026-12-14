# REOS-9 · M8 Hardening + pilot: readiness review

Written 2026-12-14 on branch `reos-review-9`, from `main` at `123c4d4`. **Readiness pack only: no product code and no schema change.** The pilot is a human step and nothing in this file claims a result it does not have.

## 0. How this was checked, and what was not

- **Read:** the Jira epic REOS-9 and its related tickets (REOS-52, 53, 54, 102, 142, 208), `CLAUDE.md`, `docs/MILESTONES.md` (M8), `DECISIONS.md`, `RUNBOOK_OPERATIONS.md`, `HANDOFF.md`, `QUESTIONS.md` (Q-052a to e, Q-053a to h, Q-054a/b), `LOAD_TEST.md`, `DR_DRILL.md`, `SECURITY_REVIEW.md`, `PILOT_GUIDE.md`, `REGRESSION.md`, `QA_REPORT_REOS-142.md`, and the role-matrix test file.
- **CI status of `123c4d4`** read from the GitHub check-runs and job logs (section 2).
- **Not run:** the container has no .NET SDK (`dotnet: command not found`), so **no test, load test or drill was executed for this review.** Every number below is quoted from a repo document or a CI log, with its date. Nothing was re-measured.
- Jira: REOS-9 is **To Do**. Its stories by content are REOS-52 (load test and DR drill), REOS-53 (accessibility and security review) and REOS-54 (runbook and pilot), all **Done**; they carry no parent link to REOS-9. REOS-208 ("Pilot: run one real release", human-led) is the one ticket whose parent is REOS-9; it is **Done**; see finding F1.

## 1. Verdict in one table

M8's "Done when" has six clauses. The first four are engineering and have evidence; the last two are the pilot and have none in the repo.

| # | "Done when" clause | State | One-line reason |
|---|---|---|---|
| 1 | p95 < 300 ms at load | **Evidence exists, stale and not on target hardware** | 104 ms (stress) and 14 ms (typical) on 2026-09-30; 96 ms after workspaces on 2026-10-23. Schema has grown since. Not re-run, not in CI. |
| 2 | Restore < 30 min | **Evidence exists for the scripted part only** | 3.6 s and 13.5 s on a dev container; the 26-minute whole-procedure budget is a plan, not a measurement. Not done on the pilot host. |
| 3 | No serious axe violations | **Evidence exists; one red check on head** | Axe on every screen, both themes, four roles (Chromium). The latest WebKit run has one axe failure (a timeout), cause not investigated. |
| 4 | Role-matrix test passes for every endpoint | **Evidence exists; passing on the macOS CI run of head** | The Windows run of head is red for a different test. Not re-run here. |
| 5 | Pilot RTE runs a real release without a spreadsheet | **Gap: no record in the repo** | Jira says "OK on the owner's word"; no release, log or findings report is on file. |
| 6 | Governance Officer accepts the evidence pack | **Gap: no record in the repo** | The sign-off record in `PILOT_GUIDE.md` section 6 has not been filled in anywhere I can see. |

M8 should not be called done on this evidence. Clauses 1 and 2 need a re-run on the pilot host; clauses 5 and 6 need the pilot's records.

## 2. CI status of `main` at `123c4d4` (read from GitHub, 2026-12-14)

| Check | Result | Detail |
|---|---|---|
| build-test (macos-latest) | **success** | |
| build-test (windows-latest) | **failure** | 2 failing .NET tests, below. Infrastructure.Tests 941 of 942 passed; Api.Tests 1,659 of 1,660 passed; Domain.Tests 736 of 736; DrDrill.Tests 6 of 6 passed (8 m 53 s). |
| cross-browser: Firefox (macOS), Edge (Windows) | success | |
| cross-browser: WebKit (macOS) | **failure** | 549 passed, 1 failed: `scheduled-reports.spec.ts:231` "the Scheduled reports tab and its dialogs have no serious or critical violation (light)", `locator.click` hit the 180 s test timeout. A timeout in an axe test, not an axe finding; not investigated further. |
| schema-oracle-postgres, ef-postgres-spike | success | |

**Update, same day, second Windows run (head `0ee472d`, this review's own commit; the only change is this file).** The Windows job failed again, with the same two tests **plus three new ones in `ReleaseMgmt.DrDrill.Tests`**: `Total_loss_is_restored_from_the_backup_and_the_three_directories_within_budget` and `RegionalRecoveryDrillTests` for `eu` and `us`, each `TimeoutException: /healthz was not healthy within 90s` (job log, `AppProcess.cs` line 118). On `123c4d4` the same project passed 6 of 6, so the drill is **intermittent on the Windows runner** (the restored API did not report healthy in 90 s), not a stable pass. A third Windows run (head `3679355`, docs-only again) failed the same way for two of the three drill cases (`eu` and the total-loss drill), plus the same two standing failures. A fourth run (head `92513bc`) passed the drill and failed only the two standing tests. Across the four Windows runs seen (`main` once, this branch three times) the drill timed out in two: intermittent, and common enough that it is not a rare flake. This section is not updated for later runs. I did not find the cause and did not re-run the job. Read every "DrDrill passes in CI" statement below with that in mind.

The two Windows failures present in both runs, from the job log:

1. `ResidencyPolicyTests.The_audit_finds_nested_regions_shared_provider_regions_wrong_zone_and_bad_pins`: `Assert.Superset()` fails; the audit returned `tenant-region, tenant-id, provider-region, provider-region-one-zone, provider-region-zone` but the test expects also `regions-separate` and others (line 102). This is an assertion about the REOS-204 infra audit, a real mismatch, not an environment error.
2. `GitHubProtectionApiTests.Only_administrators_connect_and_everyone_signed_in_reads_the_decisions_and_no_answer_carries_the_key_or_the_secret`: `IOException`, `app.db` "is being used by another process" at `File.ReadAllBytes` (test line 173). Looks like a Windows file-lock in the test's own secret scan, not a product defect, but the test is the one that checks that only administrators may connect, so it should be understood, not skipped.

Neither is an M8 item, but **a red `main` is an entry condition problem for the pilot** (section 4). I did not investigate beyond the log lines above.

## 3. The "Done when" clauses one by one

### 3.1 p95 < 300 ms at load (REOS-52, `docs/LOAD_TEST.md`)

**Evidence in the repo**
- Harness: `tests/ReleaseMgmt.LoadTests` (NBomber 6.6, a separate server process on loopback), run with `python3 tools/run_load_test.py`. 50 users (10 RTE, 5 Release Manager, 5 Governance Officer, 30 Viewer), 200 trains, 100,000 audit rows, 3 to 4 online backups during the run. Gates: overall p95 and every read's p95 under 300 ms, no unexpected non-2xx, no SQLite busy/locked.
- Results on a 4-core shared container, .NET 10.0.12: `stress` p95 **104.3 ms** (869 req/s, 0 errors, 0 busy/locked); `typical` p95 **13.5 ms**. After REOS-105 (workspace filters), 2026-10-23: `stress` **96.0 ms**, `typical` **15.5 ms**.
- The run found and fixed two real defects (`GET /trains` per-train readiness queries: p95 1,504 ms before; the audit entity-type filter plan). Regression tests `TrainBlockerCountsTests` and `AuditQueryPlanTests` pin them.
- Separate CI check: `IngestApiTests.Fifty_events_a_second...` (`Category=Load`) passes in CI as its own step (REOS-110). It covers ingest only, not the 50-user mix.

**Gaps**
- **Stale.** The last recorded run is 2026-10-23. Since then the schema has grown to 138 tables and 542 triggers (upgrades up to 035) and tenancy, billing, CAB, AI, webhooks and the audit hash chain were added. `LOAD_TEST.md` records no later run. The audit hash chain (REOS-114) and per-request membership lookups sit on the write and read paths measured. I did not check whether the harness still passes.
- **Not part of CI.** The load test is an executable, not a test project, so a regression in latency would not turn CI red.
- **Not the target host.** Doc section 5 lists what it does not show: no reverse proxy or TLS, no antivirus on the database file (a real risk on Windows Server), no separate client machine, SignalR fan-out not exercised, no OIDC, no export jobs or connectors running, no soak test.
- Headroom: p95 fails at 100 users with no think time (262 ms overall; single reads 353 ms) and at 200. Informational only; the criterion is 50 users.
- Open: Q-052a (NBomber licence terms for an organisation), Q-052b (suggested index `AuditEvents(EntityType, Id)` not applied).

**To close:** run `python3 tools/run_load_test.py` on the pilot host (or one the same size) against current `main`, attach the two reports. Human, because it needs the host.

### 3.2 Restore < 30 min (REOS-52, `docs/DR_DRILL.md`, runbook section 7)

**Evidence in the repo**
- Timed drill: `tools/dr_drill.py` and `tests/ReleaseMgmt.DrDrill.Tests`. Deletes the whole instance, restores from the off-box copy with `ReleaseMgmt.Api restore`, copies back `keys`, `secrets`, `attachments`, starts the API, waits for `/healthz`. Recorded 2026-09-30: **3.59 s** (43 MB database, 100k audit rows, 60 MB attachments) and **13.54 s** (360 MB database, 1 GB attachments).
- It checks, at every scale: backup equals live (row counts, trigger set equal to `schema.sql`, SHA-256 over every audit row), audit append-only trigger still aborts an update, `/healthz` Healthy, connector credentials decrypt with the restored key ring and **do not** without it, crypto-shred is unrecoverable, attachment hashes match, an ICS token issued before the loss still works.
- The small drill runs inside `dotnet test` on the Windows and macOS runners. **On `123c4d4` the Windows run showed `ReleaseMgmt.DrDrill.Tests` 6 of 6 passed (8 m 53 s), but the next Windows run (`0ee472d`, docs-only change) failed 3 of 6 on a 90 s `/healthz` timeout** (section 2). So the drill passed against the current schema once and timed out once; it is not yet a reliable green.
- Found and fixed a real defect (the API could not start on a restored database); `RestoredDatabaseStartupTests`.
- Runbook section 7 gives the whole-procedure budget: 5 + 10 + 5 + 1 + 5 = **26 minutes** (decide, replacement host, fetch off-box files, scripted restore, checks). Recovery point: 15 minutes (the backup interval).

**Gaps**
- **The 26 minutes is a budget, not a measurement.** Only the 1-minute scripted part was timed. The runbook's own table says to write measured figures in after a drill on the pilot host; it holds none. Its checklist item "A restore drill on the pilot host has been done and its time recorded" is unticked.
- **The drill ran with an unprotected key ring** (Development, plain XML; `DR_DRILL.md` section 5). Production requires a certificate or DPAPI (D37). Restoring with the certificate (PFX and password, or the thumbprint in the store) configured first, and DPAPI on a new machine (which cannot be read there), are **not exercised**. The milestone says "including the Data Protection key ring"; the protected-ring path is the one the pilot host will use.
- The figures in `DR_DRILL.md` still say 49 tables and 42 triggers (2026-09-30). The checks read the trigger set from `schema.sql`, so the current drill covers the current schema, but the recorded timings predate it. REOS-204 added a per-region restore drill (`DR_DRILL.md` last touched there); I did not review it.
- Not tested, by the doc's own list: a second physical machine and a different service account or ACLs, a multi-GB database, a cold disk or network share, restoring an older backup into a newer build, RPO as a measurement.
- Nothing in the app backs up `keys/`, `secrets/` (including `secrets/kek/`) or `attachments/`. An operator job must; none is evidenced.

**To close:** do the drill on the pilot host from a real off-box copy with the production key-ring protection on, time the whole procedure including provisioning, and write the figures into the runbook's table.

### 3.3 No serious axe violations (REOS-53, REOS-102, REOS-142)

**Evidence in the repo**
- `tests/e2e/specs/a11y-screens.spec.ts` (REOS-53): every route opened with Tab and Enter only, then axe (`wcag2a/2aa/21a/21aa/best-practice`, no rules disabled) in light and dark; the train in Plan, Rehearsal and Live; drawers; the full tab order walked for name, box and visible focus. One finding fixed (F7, bottom-rule inputs had no focus indicator, which axe cannot see).
- `qa-142.spec.ts` (REOS-142, 2026-10-29, 1600×1000): four roles × every built screen (14 + Sync health + Inbox) + a release page, light and dark, no serious or critical violation; loading, error and empty states; Viewer offered no write control on 17 pages. Full Playwright run recorded as 262 passed. REOS-102 measured contrast (lowest 4.54:1 light, 5.15:1 dark).
- Later specs (`cab-qa.spec.ts`, billing, scheduled-reports and others) carry their own axe checks; the cross-browser workflow runs the suite on Edge, Firefox and WebKit.

**Gaps**
- **One red axe-labelled check on head** (WebKit, Scheduled reports, light): a 180 s click timeout, not a violation. Unknown whether it is slowness or a real hang. Needs a look before anyone says "no serious violations on head".
- The reports are dated 2026-09-30 and 2026-10-29. Screens added after (CAB, billing, scheduled reports, API tokens and others) have their own specs, but I did not check that **every** screen has one.
- Not verified, by the docs' own lists: real assistive technology (VoiceOver, NVDA, JAWS), Safari the application, Windows high-contrast or forced-colours, 400% zoom and reflow, text spacing, touch target size; the keyboard tour runs as an RTE, who sees every link (REOS-142 covers the four roles for axe, not for the full tab walk); states needing special data (an active live run, a long sync-alert list, an import preview with errors).
- A manual real-Safari checklist exists (`SAFARI_CHECKLIST.md`, `CROSS_BROWSER_FINDINGS.md`); I did not check whether it was filled in.

**To close:** fix or explain the WebKit failure; run the Chrome Playwright suite on head; a person does one screen-reader pass over the pilot's path (RTE and Governance Officer screens).

### 3.4 Role-matrix test passes for every endpoint (REOS-53, `tests/ReleaseMgmt.Api.Tests/EndpointRoleMatrixTests.cs`)

**Evidence in the repo**
- Enumerates every `RouteEndpoint` from the running host and **fails if a route has no row in the matrix or a row has no route**, so a new endpoint cannot ship unclassified. Each route is exercised as anonymous, Viewer, RTE, Release Manager and Governance Officer; denied must be exactly 401 or 403, allowed must be neither and never 5xx. The allowed sets are typed into the test from `PROJECT_SCOPE` section 1, not read from `Policies.cs`. Production is checked to have no dev-only routes. Owned-action tests cover task, gate, step and milestone owners; Compliance gates refuse RTE and Release Manager.
- The review recorded 180 routes (Development) and 900 role checks at the time (2026-09-30); the route count has grown, and the self-enforcing design means the test already covers the current set when green.
- **On `123c4d4` the macOS `build-test` run is green, and in the Windows run the only Api.Tests failure is `GitHubProtectionApiTests`, so the matrix test passed on both.**
- Related, also in CI: `CsrfTests` (every state-changing route refused cross-site), `AttachmentHeaderTests`, `SecretsTests` (no planted secret in any response, table, WAL, backup, log), `TenantSecretsTests`.

**Gaps**
- The matrix proves authorization lets the right roles through, **not** that an allowed role can complete the business action, and not what SignalR pushes to whom (Q-053d). Separation-of-duties triggers are covered by the Infrastructure trigger suite.
- The Windows-only failure in `GitHubProtectionApiTests` is a test about who may connect the GitHub integration. Cause appears to be a file lock, but it should be confirmed.
- Open security decisions from `SECURITY_REVIEW.md` section 8, Q-SEC-B4 and Q-SEC-D6: F10 (a role removed at the IdP does not end a session until it expires; mitigated by the 60-minute idle and 12-hour absolute limits from 2026-09-30), no general rate limiter (add per-user limits on export and import routes if the pilot is reachable beyond the corporate network, Q-SEC-D6), no CSP for the SPA, `Auth:Session:*` defaults awaiting owner confirmation.
- OIDC against a real identity provider, reverse-proxy `Host` rewriting and the WebSocket upgrade are untested.

**To close:** re-run `dotnet test` on head and see the matrix pass; explain the two Windows failures; confirm the open session-limit defaults.

### 3.5 The pilot RTE runs a real release without a spreadsheet (REOS-54, REOS-208)

**Evidence in the repo**
- `docs/PILOT_GUIDE.md`: who does what, the spreadsheet-to-screen map, the 15-step release path with the four steps where order matters, a pilot log template, the Governance Officer's checklist.
- `PilotDressRehearsalTests`: one High-risk release through the HTTP API with `If-Match` required, four roles each doing only their part (template approval, train from template, change record, runbook, pasted checklists, four gates with separation of duties, rehearsal and rollback attestation, Go/No-Go with a condition, live run, three messages, completion, hypercare, PIR, evidence pack and ZIP verified by SHA-256). Runs on every CI run; passes at head on macOS (not separately confirmed on the Windows run, where the only Api.Tests failure was `GitHubProtectionApiTests`).
- Runbook sections 2 to 11, 14 to 18: install, configuration, service definitions, backups, restore, upgrade, credential rotation, monitoring.

**Gaps**
- **No real release is on record.** `HANDOFF.md` (section 9) says: "Not yet done". REOS-208 is marked Done in Jira (2026-11-29) with a comment that says it was "reported by the owner as OK. Closed on the owner's word", and lists what is **not** captured: which release was run, the Governance Officer's signed acceptance checklist, and the findings report. I found none of these under `docs/` or in Jira.
- The runbook says the **service definitions, certificate commands, DPAPI under a service account, reverse-proxy WebSocket and logging, OIDC, and live Jira/ServiceNow connectors have never run on a real server** (section 12). The pilot cannot have exercised them unless someone records that it did.
- Open decisions the pilot touches: `Pdf:QuestPdfLicense` has no default and no pack can be generated until it is set (OI-2, runbook section 4); a pilot must not run in Development; the `email_verified` rule assumes a non-Entra IdP (decided 2026-10-01); who runs the pilot host.

**To close:** see sections 4 and 5. If the 2026-11-29 pilot happened, someone needs to file its log, the signed checklist and the findings; otherwise REOS-208 is closed without evidence.

### 3.6 A Governance Officer accepts the evidence pack

**Evidence in the repo**
- The mechanism: evidence pack PDF and ZIP with `manifest.csv`, SHA-256 stored and verified against the downloaded file (tested in M7 and in the dress rehearsal), kept for `Exports:RetentionDays` (365).
- `PILOT_GUIDE.md` section 6: the nine-section acceptance checklist against the pack and the **sign-off record** to paste into REOS-54.

**Gaps**
- **The sign-off record is not filled in anywhere I can find.** REOS-54 is Done in Jira, but `PILOT_GUIDE.md` says it moves to Done only with an "Accepted" record and the pilot RTE's "yes"; the REOS-208 comment says that record is missing. REOS-54's status therefore does not match its own acceptance rule.
- PDF/A is off by default and not claimed (OI-8 still open: is PDF/A required by the Governance Officer's records policy?). Ask before the pilot, not after.

**To close:** the Governance Officer runs section 6 on the pilot train's pack and posts the record.

### 3.7 The rest of the M8 prompt

| Item in the prompt | State |
|---|---|
| Load test (50 users, 200 trains, 100k audit rows) | Done, stale (3.1) |
| Timed DR drill including the key ring | Done on a dev container, protected-ring path not exercised (3.2) |
| Accessibility pass: axe plus keyboard-only walkthrough of every screen | Done and extended (3.3); screen-reader pass not done |
| Security review: role matrix, antiforgery, attachment headers, secrets | Done: `SECURITY_REVIEW.md`, then `SECURITY_SCAN.md` (2026-09-30) with further fixes; tests named in 3.4 |
| `docs/RUNBOOK_OPERATIONS.md` (install on Windows Server and Linux, backup/restore, key backup, credential rotation) | Written (477 lines, sections 1 to 18, covers macOS too). **Unverified on any real server** (section 12). Has two sections numbered 16 and two 10s (cosmetic; not changed here). |
| Support one real train end to end with the pilot RTE | Not evidenced (3.5) |

## 4. Findings

Ordered by how much they matter to calling M8 done. Findings stay here, not in `QUESTIONS.md`, per the brief.

| # | Finding | Severity | Suggested next step |
|---|---|---|---|
| F1 | **REOS-208 (the pilot) and REOS-54 are Done in Jira with no record** of the release, the signed Governance Officer acceptance, or the findings report. Both tickets' own acceptance wording requires them. M8's last two clauses are unproven in the repo. | High | Attach the records, or reopen both. Decide before closing REOS-9. |
| F2 | **`main` at `123c4d4` is red on Windows** (two .NET tests, section 2; a later run adds three intermittent DR-drill timeouts) and on WebKit (one axe test timeout). The regression gate (`REGRESSION.md`) says nothing closes on red. | High for entry | Fix or explain each; do not skip any. |
| F3 | **Load test last run 2026-10-23**, before 12 weeks of schema and feature growth; not in CI; never on target hardware. | Medium | Re-run on head and on the pilot host; add the report to `LOAD_TEST.md`. |
| F4 | **Restore time for the whole procedure is a 26-minute budget**, never measured; drill used an unprotected key ring; no off-box backup job for `keys/`, `secrets/`, `attachments/` is evidenced. | Medium | Drill on the pilot host with a protected ring (3.2). |
| F5 | **Runbook is unproven on a real server** (service definitions, certificate, DPAPI, reverse proxy WebSocket, OIDC, live connectors). | Medium | Staging dry run before the pilot, following the runbook literally; fix the doc where it fails. |
| F6 | **Jira epic housekeeping:** REOS-3 to 9 still To Do although their stories are Done (`HANDOFF.md` section 9). REOS-52, 53 and 54 have no parent link to REOS-9; only REOS-208 does. | Low | Housekeeping after F1 is settled. |
| F7 | **Docs drift:** `DR_DRILL.md` figures quote 49 tables and 42 triggers; `SECURITY_REVIEW.md` quotes 180 routes; `REGRESSION.md` check 3 says "493 passed" where `CLAUDE.md` says 1,756 cases. Harmless, but a reader will doubt them. | Low | Update when the numbers are next regenerated. |
| F8 | Open owner decisions that the pilot will meet: QuestPDF licence tier (OI-2), PDF/A need (OI-8), session limit defaults, Q-052a NBomber licence. | Medium | Owner answers before the pilot starts. |

I did not re-derive severities beyond what the repo's own documents say; F1 and F2 are my reading of the evidence.

## 5. Pilot checklist

Source of truth for the steps themselves is `docs/PILOT_GUIDE.md` and runbook section 11. This is the frame around them. **Names, data and thresholds marked "decide" are not in the repo; they have to come from the owner.**

### 5.1 Who

| Role | Who | Responsibility |
|---|---|---|
| Pilot RTE | **decide** | Creates and runs the train; keeps the pilot log |
| Release Manager | **decide** (not the template author) | Approves templates the Governance Officer does not, records Go/No-Go |
| Governance Officer | **decide** (must not complete any Compliance-gate task) | Certifies Compliance gates, runs the evidence pack acceptance |
| Task and step owners (developers, QA, operations) | **decide** | Complete only their own items (Viewers can) |
| Operator | **decide** | Host, backups, restore drill, config |
| Pilot sponsor / decision owner | **decide** | Calls go, rollback and "done" for the pilot |

### 5.2 Which release and which data

- **A real release that is low enough in blast radius to be a first run** but real enough that nobody wants a spreadsheet: **decide** which. A High-risk train exercises the rehearsal and rollback attestation path (the dress rehearsal does); a lower tier does not. Say which tier on purpose.
- Data entered by people, not seeded: no `Seed:Demo`, no dev-login, Production environment only.
- Connectors read-only service accounts for Jira and ServiceNow. The app stores keys, states and dates, **not ticket summaries** (OI-12 default: assume customer data may be present).
- The team's last release spreadsheet, mapped tab by tab to screens before the start (`PILOT_GUIDE.md` section 3).
- Real names on the train means real personal data: **decide** whether anything about retention or consent is needed for the pilot users (not covered in the repo).

### 5.3 What is measured

Nothing here is a target I can verify; the thresholds marked decide need an owner.

| Measure | How | Threshold |
|---|---|---|
| Spreadsheet used for status, owners, timings, approvals or evidence | Pilot log column 4, kept by the RTE | **0 uses**, or each use logged as a finding (the guide's own rule) |
| Guard messages the user did not understand | Pilot log | decide |
| Evidence pack accepted | Governance Officer's sign-off record, hash of both files verified | "Accepted" or "Accepted with findings", every finding a ticket |
| Latency as felt by users, and server health | Runbook section 10 (`/healthz`, Sync health, alerts); p95 from logs if collected | Informational; the 300 ms criterion belongs to the load test |
| Alerts during the pilot (`SyncAlerts`: Sync, Webhook, Export) | Alerts screen | No unexplained open alert at exit |
| Plan against actual runbook times | The live run's actuals, evidence pack section 6 | Informational |
| Restore time on the pilot host | Timed drill, before the pilot | Under 30 minutes whole procedure |

### 5.4 Entry criteria (all before the pilot train is created)

1. `main` (or the release tag used) is green on Windows, macOS and WebKit: F2 closed.
2. Full regression of `REGRESSION.md` run on that head, not just the failing part.
3. Host provisioned from the runbook, **Production** environment, every key in the "Minimum for production" table set, including `Pdf:QuestPdfLicense`, key-ring certificate or DPAPI, `App:PublicBaseUrl`, reverse proxy with WebSockets.
4. A staging dry run of the runbook's service definitions and certificate commands, with fixes written back.
5. Restore drill on the pilot host with the protected key ring, whole procedure timed, figures in the runbook table. Off-box copy job for the database, `keys/`, `secrets/`, `attachments/` running and checked.
6. Load test re-run on current head on the host (or same size); report attached; p95 under 300 ms.
7. Everyone has signed in once with the organisation identity and has the right role; one account per person (no shared accounts, the pack checks audit actors).
8. Connectors tested; Sync health shows no open alert; a deliberately wrong key shows a visible broken link, not a silent gap.
9. Template reviewed and approved by someone who did not write it (a Governance Officer, per Q10 in Q-122a); holidays and teams set.
10. Owner answers: QuestPDF licence, PDF/A needed or not, session limits.
11. The pilot log exists and the RTE knows the rule: log every spreadsheet use.
12. A named person for each role in 5.1, and a time slot for the Governance Officer to review the pack.

### 5.5 Exit criteria

Pilot passes when **all** of these hold:

1. The release ran to **Complete** (or to a rollback with its PIR) with the train as the record; the pilot log shows no unlogged spreadsheet use.
2. The Governance Officer completed `PILOT_GUIDE.md` section 6 on the generated pack and ZIP, hashes verified, with "Accepted" or "Accepted with findings".
3. The pilot RTE answered "yes" to "the release ran without a spreadsheet".
4. Every finding is a ticket; each is classed as blocks-next-release or not (decided with the Release Manager).
5. The sign-off record, the pilot log and a findings report are filed in `docs/` (or attached to REOS-54 and REOS-208): this is the missing evidence of F1.
6. The temporary settings are off: `DataProtection:AllowUnprotectedKeys` (if used), anything else the pilot tolerated.

Pilot **fails or pauses** if: a gate certifies out of order, evidence is lost or unlocked, the audit chain verification (runbook section 16) fails, a restore is needed and does not work, or the Governance Officer answers "Not accepted".

### 5.6 Rollback

Two different things, and both need an owner named in advance.

**The release's rollback:** the product's own. The runbook's Rollback section, the rollback deadline and forecast in the live run, "End run: rolled back", and the PIR it forces. The release's actual deployment is not performed by this app (it records, it does not deploy), so the real rollback is the team's own procedure; the app only records it.

**The pilot's rollback (the tool, not the release):**
1. Trigger: data loss, a blocker with no workaround, a failed audit-chain check, or the sponsor's call.
2. Stop writes: stop the service.
3. Take a fresh `BackupService` copy of the current database and keep it (do not overwrite evidence).
4. Restore the last good backup with `ReleaseMgmt.Api restore`, plus `keys/`, `secrets/`, `attachments/` from the same moment, per runbook section 7. Budget: the restore table, measured on the host.
5. If the tool cannot be used at all, the team falls back to its previous process for the remainder of the release and writes down in the pilot log what the fallback was and why. Nothing from the pilot train is deleted: the audit trail is append-only and the evidence pack is kept.
6. Decide, with the sponsor, whether to retry on the next release.

Uncertain and worth deciding up front: whether a fallback to the spreadsheet during the pilot counts as the pilot failing for criterion 1. The guide implies yes (it is a finding), but the owner should say so.

## 6. Human-only steps

Nothing below can be produced by code or by me. Each is needed to close M8 or to start the pilot.

1. **Decide the pilot's people, release, risk tier, dates and sponsor** (5.1, 5.2).
2. **Answer the open owner decisions** that block or colour the pilot: QuestPDF licence tier (OI-2), PDF/A required or not (OI-8), session limit defaults, NBomber licence (Q-052a), whether the pilot may be reachable beyond the corporate network (if so, rate limits first, Q-SEC-D6).
3. **Provision the pilot host and identity:** OIDC client, role map, groups, DNS, TLS, reverse proxy with WebSockets, key-ring certificate, service account, off-box storage. Needs infrastructure and IdP admin access.
4. **Staging dry run** of the runbook's service definitions and certificate commands on Windows Server or Linux; correct the runbook where it fails.
5. **Restore drill on the pilot host**, whole procedure, timed, with the protected key ring; write the figures into the runbook table.
6. **Re-run the load test** on current head on target-size hardware and file the report.
7. **Create read-only Jira and ServiceNow service accounts**; test connections; for Jira write-back, the human proof against a real site is still open.
8. **Run the pilot:** the RTE runs the release with real people and keeps the log.
9. **Governance Officer's acceptance:** hash check, the nine-point checklist, the sign-off record.
10. **File the evidence:** the sign-off record, the pilot log and the findings report; raise each finding as a ticket.
11. **Reconcile Jira:** REOS-208 and REOS-54 against what actually exists (F1); then, and only then, move REOS-9. Also the epic housekeeping (F6) and REOS-149 to 153 sprint placement noted in `HANDOFF.md`.
12. **A real assistive-technology pass** (VoiceOver or NVDA) over the pilot path, and the manual real-Safari checklist, if the pilot users use Safari.
13. **Triage the two Windows failures and the WebKit timeout** (F2) if the person fixing them is not an agent session; they are code or test changes, so out of scope here.

## 7. What I verified and what I did not

**Verified by reading, with the source named above:** the "Done when" text and the Jira state of REOS-9, 52, 53, 54, 102, 142, 208; the existence and design of the load harness, DR drill, role-matrix, CSRF, attachment-header, secrets and dress-rehearsal tests; the recorded numbers and their dates; the CI results of `123c4d4` including the failing assertions' text.

**Not verified:** any test, drill or load run (no .NET SDK here); the Chromium Playwright suite on head; whether the REOS-204 regional restore drill is sound; whether every post-October screen has an axe spec; the content of `SAFARI_CHECKLIST.md`; whether the pilot happened in some form outside the repo and Jira.

**Not done, by design:** the pilot, any product code, any schema change, any Jira transition or comment.
