# Project Scope — Release Management App (v1)

Built on .NET 10. Decisions referenced as D1–D30 and open items as OI-n are in `DECISIONS.md`.

## 1. Purpose and users

An internal tool that bundles several product versions into one **release train**, enforces **stage gates** that mechanically block the train, runs **live runbooks** during deployment windows, keeps **Jira/ServiceNow** links honest with a visible **sync health** view, and generates **stakeholder communications** from live data. It produces the evidence auditors sample (SOX ITGC, SOC 2 CC8.1, PCI DSS 6, FFIEC).

| Role | Can |
|---|---|
| Viewer | Read everything except the audit log |
| ReleaseManager | Everything an RTE can do (including admin in v1); also records Go/No-Go and approves freeze overrides |
| RTE | Create and plan trains, run runbooks, import, dispatch comms, admin (v1) |
| GovernanceOfficer | Certify/waive Compliance-class gates; approve waivers; read the audit log |

Separation of duties is enforced in the database (see §4): a Compliance-gate certifier must be a Governance Officer who completed none of that gate's tasks; a waiver approver must be a Governance Officer other than the requester; a freeze-override approver must be a Release Manager or Governance Officer other than the requester.

### Endpoint permissions
| Action | Viewer | RTE | ReleaseManager | GovernanceOfficer |
|---|---|---|---|---|
| Read trains, gates, runbooks, analytics | ✓ | ✓ | ✓ | ✓ |
| Create/edit trains, products, gates, tasks, steps; import; paste tasks | | ✓ | ✓ | |
| Start/certify/fail Standard gates | | gate owner or RTE | gate owner or RM | gate owner |
| Certify Compliance gates; request/approve waivers | | | | ✓ (not own tasks; not own request) |
| Advance/abort/complete train | | ✓ | ✓ | |
| Record Go/No-Go | | | ✓ | |
| Request freeze override | | ✓ | ✓ | |
| Approve freeze override | | | ✓ (not own request) | ✓ (not own request) |
| Run steps (start/done/fail/skip) | | ✓ + step owner | ✓ + step owner | |
| Dispatch comms | | ✓ | ✓ | |
| Read audit log, evidence packs | | ✓ | ✓ | ✓ |
| Admin (users, teams, holidays, webhooks, connectors) | | ✓ (v1) | ✓ (v1) | |

Enforced by ASP.NET authorization policies on every endpoint; the database backstops the governance rows (certify, waiver, override). A contract test enumerates every endpoint and asserts its policy.

## 2. v1 scope

| Area | In v1 | Out of v1 |
|---|---|---|
| Trains | Create, clone from template or prior train, archive; bundle N products with versions; risk tier; change-record fields | Cross-train dependencies, except the links of one version's releases (D48, RT2) |
| Gates | Ordered gates, business-day offsets, owner (user xor team), certify / fail / reopen, dual-approval waiver, DB-enforced lockout, evidence attachments, transition log, notifications + escalation | Custom gate types |
| Runbooks | Steps with section, planned start/duration, dependencies; Rehearsal and Live runs; countdowns, forecast finish, late escalation; rollback section | Executing deployments (this app records, it does not deploy) |
| Bulk parser | Line grammar, preview, atomic commit | Excel import |
| Governance | Go/No-Go record with expiring conditions; freeze windows + reasoned, expiring overrides; SoD; PIR auto-required; hypercare / known issues | Hash-chained audit |
| ITSM | Jira + ServiceNow read-only polling, per-link state, mismatch rules, Sync Health. Pulled forward by D61 (REOS-168): **Jira write-back** (opt-in per workspace and off by default, approval first, idempotent, every write audited; OAuth 3LO, open item 15) and Jira as an inbound webhook source (polling stays the fallback). The real-Jira proof is a human step, `docs/JIRA_WRITEBACK_CHECKLIST.md`. Pulled forward by D61/D64 (REOS-169): **ServiceNow write-back** (create, update and close a change request on an explicit change model and type; opt-in, approval first, idempotent, OAuth client credentials; a CAB approval is read back as evidence and an input to a gate, never a certification). The real-instance proof is a human step, `docs/SERVICENOW_WRITEBACK_CHECKLIST.md`. Pulled forward by D61 (REOS-172): **Microsoft 365** (release target dates, deployment windows, freezes and CAB meetings written to one shared Outlook calendar as the ICS feed's own events, announcements and approval requests posted to one Teams channel; delegated, minimal permissions, per-tenant admin consent, secrets in the per-tenant store; opt-in, approval first, idempotent, throttling handled; `docs/MICROSOFT365.md`). The real-tenant proof is a human step, `docs/MICROSOFT365_CHECKLIST.md` | Workflow transitions in Jira |
| Comms | Template library, per-train copies, T-minus schedule, token hydration, copy / `mailto:` / allowlisted Teams-Slack webhooks, dispatch log. Pulled forward by D61: email delivery (REOS-167) and the **executive weekly digest** (REOS-214: an opt-in, once-a-week HTML email of where the releases stand, built from the release risk score, the overview and analytics M10 and M23, sent exactly once on a schedule, audited with its recipients, scope and body hash, with a signed unsubscribe link; `docs/EMAIL.md`) | Scheduled auto-send of release comms |
| Calendar | Month/week across trains + freeze windows, each release's type, version chain and client dates, filtered by type and client segment; ICS feeds | Environment booking |
| Analytics | 24 metrics (§8) plus the 8 gate metrics M29 to M36 (REOS-215): 15 per workspace, 9 executive across the person's workspaces (REOS-121); analytics screen with VP and Director views; per-train scorecard; portfolio PDF. With the CAB module on, four more (M25 to M28: change lead time, approval time, emergency share, change failure rate by type) under a Change advisory tab, and the CAB minutes PDF (REOS-181) | Ad hoc report builder |
| Import/export | CSV import (9 kinds), CSV+XLSX export of every grid, 4 PDFs, ICS | Excel import |
| Session | Per-tab UI state, autosaved drafts, deep links | Co-editing |
| Admin and support screens | Users, teams, holidays, webhooks, connectors, train templates, comm library, audit viewer, notifications inbox, My work, calendar (see `UI.md`, no mockups) | — |
| Identity | OIDC, 4 roles, teams | SCIM |

## 3. Domain model

A **ReleaseTrain** owns: `BundledProducts`, `StageGates` (→ `ChecklistTasks`, `GateWaivers`, `GateTransitions`), `RunbookSteps` (→ `StepDependencies`), `RunbookRuns` (→ `StepExecutions`), `Blockers`, `KnownIssues`, `ChangeRecords` (1:1), `AffectedCIs`, `DeploymentWindows`, `GoNoGoDecisions` (→ `GoNoGoConditions`), `PostImplementationReviews` (→ `PirActions`), `Baselines`, `ExternalLinks`, `CommTemplates` / `CommSchedule` / `CommDispatches`, `Attachments`, `TrainMilestones` (named key dates; informational, never a guard).

`TargetReleaseDate` is the scheduling anchor (the CERT date). Gate `DueOn` = target minus `OffsetDays` business days, skipping weekends and `Holidays`; recomputed whenever the target changes (and audited).

### Train state machine
Legal moves only: Planning→Gated, Planning→Aborted, Gated→Planning, Gated→Executing, Gated→Aborted, Executing→Complete, Executing→Aborted. Anything else: 422 `IllegalTransition`.

| Transition | Guards (each a trigger + service check, each with a test) |
|---|---|
| Planning → Gated | Every gate with `RequiredBeforeStatus='Gated'` is Certified or Waived |
| Gated → Executing | Every gate required before Executing is Certified/Waived; latest Go/No-Go is Go or GoWithConditions; a Baseline exists; if RiskTier High/VeryHigh, `RollbackRehearsedAt` is set |
| Gated → Executing (cont.) | no open Go/No-Go condition past its `ExpiresAt` (D29) |
| Executing → Complete | every gate with `RequiredBeforeStatus='Complete'` is Certified/Waived; `CloseCode` set; if not Successful a PIR row is auto-created. A Live run ended RolledBack, or an abort while Executing, also requires the PIR, due within `Pir:DueBusinessDays` (REOS-87, Q-0870) |

### Gate state machine (D26, trigger `trg_Gate_Transition`)
Pending → InProgress → Certified | Failed | Waived. Failed → InProgress on reopen. Certified → InProgress on reopen, and automatically when a task is reopened or added. Certified → Failed is illegal (reopen first); Waived is terminal. Anything else: 422 `IllegalGateTransition`.

Certify requires: all tasks done; all earlier gates Certified/Waived; for Compliance gates, certifier is a Governance Officer who completed none of the gate's tasks, and the gate has ≥1 task (OI-14). Waive requires an approved `GateWaivers` row with a different approver. Certifying locks the gate's and its tasks' attachments.

### Runbook execution
Plan (`RunbookSteps`) and actuals (`StepExecutions` per `RunbookRuns`) are separate. Live runs use absolute planned times; Rehearsal runs shift all planned times by (run start − earliest planned start of non-Rollback steps) (D28). Each train has exactly one `DeploymentWindows` row (D25). At most one open Live run per train; a Live run needs the train Executing; a step cannot start until dependencies are Done/Skipped in the same run; Skipped needs a note; a Deploy-section step cannot start inside a matching freeze window without an unexpired, second-person override.

**Forecast** (computed server-side on every step event and pushed): for each not-yet-done step, forecast start = max(planned start, forecast end of all dependencies, now for the running step's successors); forecast end = start + planned duration (running step: actual start + planned duration, or now if already over). **Rollback deadline** = window end − total planned duration of Rollback-section steps. Alert when forecast finish > rollback deadline. Before any run, the same terms give the plan's **contingency** (spare time before the deadline ÷ planned execution time, advisory, minimum `Runbook:MinContingencyPct`; REOS-88, Q-0880); open trains whose windows overlap and share a CI or product are warned of on both (REOS-85, Q-0850; a warning, not a cross-train dependency). **Late escalation:** warning when a step starts ≥5 min after plan (notify step owner + RTE), critical at ≥30 min (notify Release Manager).

## 4. Schema

`db/schema.sql` is the contract: 127 tables, 473 triggers, 100 indexes; `tests/reference/test_schema.py` (1546 cases) must pass against it. Workspaces (D45, REOS-104): every root row (train, team, holiday, template, comm library entry, freeze, webhook, connector state, notification, import, export, ICS token, sync alert, audit row) carries `WorkspaceId`; child rows take their parent's; section 10b's triggers keep every reference inside one workspace (Q-104a). Every query, permission, background pass and live update runs in the current workspace, taken from the request and checked against membership; the role that counts is the one held there, in the API and in the role triggers (REOS-105, Q-105a–h). Conventions: UUIDv7 TEXT ids; UTC ISO-8601 TEXT timestamps; 0/1 booleans with CHECK; `Version` on every mutable table.

Immutable by trigger: `AuditEvents`, `GateTransitions`, `Baselines`, `GoNoGoDecisions`, `CommDispatches` and `FreezeOverrides` (no update, no delete), and `Attachments` once locked (no update of any column, no delete).

Release model, environments and deployments (upgrade 006; REOS-107, 109, 110; D42, D46): `ReleaseTrains` gains `ReleaseKey` (`PREFIX-n`, unique per workspace, never changes, never reused; the prefix and the counter are `Workspaces.KeyPrefix`/`NextKeyNumber`), `OwnerUserId`, `OwnerTeamId`, `ReleaseBranch`, `OnCallUserId` or `OnCallTeamId` (not both) and `ReleaseTypeId`; `TrainEnvironments` are a release's target environments; `ReleaseTypes` (per workspace, seeded Beta, CERT, PenTest Cert, Production), `Environments` (Staging or Production, order, control webhook destination, thresholds and SLOs), `CatalogServices` (the service catalog; `BundledProducts.CatalogServiceId` links a product), `IngestKeys` (SHA-256 of per-workspace API keys; the key is shown once), `Deployments` (service × environment × version × strategy, state Queued → Running ⇄ Paused → Successful / Failed → RolledBack, traffic, pods, linked train and live run) and the append-only `DeploymentEvents` (integer id: their order). All are workspace-scoped like the tables before them; section 10b's triggers hold the references inside one workspace. Telemetry samples, thresholds' enforcement, the control webhooks and automatic rollback are the next stories.

Release types (upgrade 008; REOS-116, RT1; D46, D48): every release has a type from the workspace's list (`ReleaseTypes`, seeded Beta, CERT, PenTest Cert, Production when a workspace is created and at start; planners add, rename, order, archive and choose each type's default template under Teams & settings, Release types). A release cannot be created without one once its workspace has types (`POST /trains` and clone: 422 `ReleaseTypeRequired`; `trg_Train_TypeRules_Insert` behind it), and it never loses it. A Beta type (`ReleaseTypes.IsBeta`) gives its releases a number, `ReleaseTrains.BetaNumber` 1 to 3 (422 `BetaNumberInvalid`; `trg_Train_TypeRules_Update`); no other type has one. A new release of a type starts from the type's default template (gates, runbook steps and T-minus plan) when no template is named; an explicit template wins; a default that is no longer Approved gives a blank release and says so. Existing releases became Production (the app sets it at start, audited). The Releases list, the calendar and every analytics metric filter by type (`GET /trains`, `/calendar` and `/analytics*` take `releaseTypeId`; `db/analytics.sql` takes `:type`, NULL for all; freeze exceptions, M11, have no type).

Clients (upgrade 009; REOS-118, RT3; D47): the workspace's list of clients (`Clients`: name unique per workspace ignoring case, `Segment` Standard or OnDemand, `CertEnvironmentId`, archive instead of delete, `Version` and `LastChangedAt` stamped). Only an On-Demand client has a CERT environment, and it must name one, an environment of the same workspace: the service answers 422 `ClientInvalid` with a readable message (a Standard client given an environment, an On-Demand client without one, an unknown or archived environment), `trg_Client_SegmentRules_Insert/Update` and `trg_Ws_Clients_Insert/Update` behind it. `GET/POST /clients`, `GET/PATCH /clients/{id}` (If-Match), `POST /clients/{id}:archive` and `:unarchive`: any signed-in role reads, planners (RTE, Release Manager) write; every write has its `Client` audit row in the same transaction. Teams & settings has a Clients tab; Imports & exports has a Clients kind. Per-client dates on releases are RT4, not built here.

Versions (upgrade 010; REOS-117, RT2; D48): a version (`ReleaseVersions`, a per-workspace product version such as "Orion 5.2") groups the releases of one product version in a chain: `ReleaseTrains.ReleaseVersionId`. The chain's order is the workspace's release type order (`ReleaseTypes.SortOrder`: Beta, CERT, PenTest Cert, Production when seeded), then the Beta number, so Beta 1, 2 and 3 (for products that have betas) come before CERT, then PenTest Cert, then Production. A version has one live release for each type (and Beta number): 422 `VersionSlotTaken`, `UX_Trains_VersionSlot` behind it; an aborted release gives its place back. A release in a version has a type (`trg_Train_TypeRules_*`); an archived version takes no release; a version belongs to its workspace (`trg_Ws_ReleaseTrains_*`, `trg_Ws_ReleaseVersions_Update`). Each release keeps its own gates, dates and runbook. The chain shows on the release page (context row and the Dependencies tab), on the calendar's upcoming list, week rows and timeline, and on the overview's activity table. A slip shows against the next release: a later open release planned before the release ahead of it plus `Versions:MinGapDays` (default 1) is an advisory (`GET /trains/{id}/advisories` `version`; the readiness list; the Dependencies tab). It never blocks a move. `POST /trains/{id}:create-next` creates the next release of the chain from the previous one, from its type's default template, carrying over risk tier, owner, team, branch, on-call, environments and bundled products; its target date defaults to the previous one's plus `Versions:NextOffsetDays` (7). Cross-train dependencies stay out of v1 for everything except these links (D48; Q-117a).
Client dates (upgrade 011; REOS-119, RT4; D47): on a CERT or Production release (release type named "CERT" or "Production", ignoring case) every client has a date. All Standard clients take the release's target date (the Standard date; Standard clients have no CERT environment, so a CERT release lists only On-Demand clients). Each On-Demand client has an offered date, by default the Standard date plus `Release:OnDemandOffsetDays` (7 calendar days), stored as `ReleaseClientDates.OfferedDate` once scheduled, and may have a chosen date (`ChosenDate`, with `ChosenByUserId` and `ChosenAt`; every change also writes a `ReleaseClientDate` audit row: `Schedule`, `RecordChosen`, `ChangeChosen`, `ClearChosen`, `ChangeOffered`, `OfferedMoved`). Moving the Standard date (`PATCH /trains/{id}`, the CSV import) moves every offered date by the same days and no chosen date. `GET /trains/{id}/client-schedule` is the combined Standard + On-Demand view: every client with its date, segment, wave, who chose and when, and the freeze or chill windows (the existing freeze service) that cover the date, as advisories. `PATCH /trains/{id}/client-schedule/{client}` (If-Match is the row's Version, 0 when it has none) and `POST /trains/{id}/client-schedule:schedule` are for planners; 422 `ClientDateInvalid` for a chosen date before the Standard date, a Standard client, another type of release, or a closed release. Provisional rules and the exact behaviour: Q-119a.

Template governance (upgrade 012; REOS-122, RT7): a template (`TrainTemplates`) also carries checklist tasks on its gates (`TemplateTasks`) and milestones (`TemplateMilestones`, calendar days from the target, negative is before it), as well as the gates, runbook steps and T-minus plan it had. A release made from it gets the tasks on its gates and the milestones dated from its target; the milestones keep their offset (`TrainMilestones.OffsetDays`) and move when the target moves (`Templates:MilestonesMoveWithTarget`, default on), and a date set by hand fixes one. Templates have versions: an Approved template gets a new version (a Draft under the same name, `VersionNo` + 1, `SupersedesTemplateId`); approving it retires the old one in the same transaction and moves a release type's default template to it; releases already made keep what they were made from. The approver is not the author (`CreatedByUserId`, `LastEditedByUserId`; service 422 `TemplateApproverIsAuthor`, `trg_Template_ApproverNotAuthor_*` behind it), and a Governance Officer approves a template that adds or changes a Compliance gate (`Templates:ComplianceChangeNeedsGovernanceOfficer`, default on; service only). A Compliance gate that came from an approved template is locked on the release (`StageGates.TemplateLocked`, `Templates:LockComplianceGates`, default on): a planner cannot remove or downgrade it (422 `GateLockedByTemplate`, `trg_Gate_TemplateLocked_*` behind it); a waiver (D10) is the way to skip it. Decisions and the three open owner questions: `docs/QUESTIONS.md` Q-122a.

Support tables: `IcsTokens` (hash of each user's calendar token, one active per user), `ParsePreviews` (parser previews, 30-minute expiry, refused if the train's `Version` moved), `ConnectorState` (base URL, enabled flag and cycle bookkeeping per connector; secrets stay in Data Protection), `Teams.WebhookDestinationId` (team notification channel), `Users.Handle` (optional `@handle`).

Audit (D27): one row per service write; cascaded trigger effects write their own rows. Services must set `LastChangedByUserId` and `LastChangedAt` wherever those columns exist. Honest limit: anyone with write access to the DB file can drop a trigger; mitigated by OS file permissions (service account only) and 15-minute backups (D3).

Port to EF: tables, CHECKs, partial unique indexes (`UX_RunbookRuns_OneOpenLive`, `UX_SyncAlerts_OpenFingerprint`, `UX_IcsTokens_ActivePerUser`) via fluent config; all triggers in one `migrationBuilder.Sql` migration, verbatim from `schema.sql`; `ToTable(t => t.UseSqlReturningClause(false))` on every entity (EF Core cannot use `RETURNING` on tables with AFTER triggers). Port `test_schema.py` to xUnit against the migrated database, keeping every case and expected message, plus a test that the migrated trigger names equal those in `schema.sql`.

## 5. Engines

### 5.1 Bulk checklist parser
```
# Gate name              switch target gate (must exist, case-insensitive)
- task text @owner [Product]
// comment
```
- Lines before any `#` go to the gate selected in the UI. `@handle` (team) or `@email`/user handle sets owner; `[Product]` links a bundled product.
- Missing owner → gate owner, flagged as a warning. Unknown owner/gate/product → error with line number and closest matches.
- Blank lines and `//` skipped; any other line is an error naming the expected forms. Max 500 lines. Duplicate description in a gate → warning.
- `POST /trains/{id}/tasks:parse` returns a preview stored in `ParsePreviews` (30 min); `:commit {previewId}` inserts in one transaction; any error blocks commit; a preview taken at an older train `Version` returns 409.
- Owner resolution order: `@handle` matches `Teams.Handle`, then `Users.Handle`; anything containing a second `@` or a dot is matched against `Users.Email`. Committing into a Certified gate requires the client to echo `acknowledgeDecertify=true`.
- Pasted text is saved in session state until commit or discard.

### 5.2 Communication token hydration
Allowlisted tokens only: `{ReleaseTitle} {TargetDate} {DaysToTarget} {Status} {Window} {ChangeTicket} {ProductList} {ProductCount} {GateTable} {NextGate} {NextGateDue} {TasksDone} {TasksTotal} {PercentComplete} {BlockerCount} {CriticalBlockers} {BlockerList} {Owners} {GoNoGoDecision} {Conditions} {KnownIssues} {CloseCode} {ReleaseKey} {Owner} {Team} {Environments} {Workspace}` (27; the last five are the release model and the workspace, REOS-139). `{Owner}` is the release owner (a person), `{Team}` the owning team, `{Environments}` the target environments on one line; each reads "Not assigned" (environments: "None") when unset. `{Workspace}` is the workspace name.
- **One message style** (D45, D51, D52, REOS-139). Every text the app sends reads the same way: the workspace, the release key and title, UTC times labelled "UTC", and a link back. Notifications and team webhooks are composed as `Payments · RLS-284 Card portal: Gate 'Code Freeze' is overdue (was due 2026-10-30 UTC). Open: https://…/trains/…` (Generic webhook JSON also carries `workspace`, `releaseKey`, `title` and `link`). The default library subjects are `[{Workspace} · {ReleaseKey} {ReleaseTitle}] …` and its bodies end with the owner, team and environments. Instants in `{Window}` and `{Conditions}` are UTC with the display zone beside them (`Fri 30 Oct 06:00–10:00 UTC (Fri 30 Oct 01:00–05:00 CT)`); dates (`{TargetDate}`, gate due days) are dates.
- **Deep link.** The link is built from `App:PublicBaseUrl` (the address people open the app at, e.g. `https://releaseos.example.com`; no credentials, query or fragment: a bad value stops the start). **When it is not set there is no link**: nothing is guessed from a request or a machine name, and the text is otherwise the same. A hydrated communication then ends with `Open in ReleaseOS: <link>`. A gate notice links to the gate, a run notice to Orchestration, approvals to Approvals, sync alerts to Sync health, everything else to the release.
- Unknown token = error; preview returns `tokenErrors[]`; dispatch refused.
- Empty lists render "None". Values escaped per target (Markdown; HTML for rich-text copy; JSON for webhooks).
- Hydration reads one snapshot in a single read transaction; preview returns `asOf` and `trainVersion`; the client warns if the train's version moved.
- Every copy / `mailto:` / webhook writes a `CommDispatches` row with the exact text. Webhook: allowlisted HTTPS only, 10 s timeout, failure recorded and surfaced.
- T-minus schedule seeded from the template's `TemplateCommSchedule` (default T-7, T-3, T-1, T0 start, T0 complete, hypercare exit); `SentAt` vs `DueAt` feeds M12.

### 5.3 Sync pipeline (fail-fast)
1. `SyncPollerService` (hosted) per connector: every 5 min; every 1 min while any deployment window is open.
2. For each `ExternalLink`, fetch state; compute `ExpectedStatus` from the app; set `SyncState` InSync / Mismatch / NotFound / AuthFailed; stamp `LastSyncedAt` only on success.
3. Errors classified (AuthFailed, Unreachable, NotFound, RateLimited, ParseError) and upserted into `SyncAlerts` by fingerprint `hash(system, kind, key)`: increment `OccurrenceCount` and `LastOccurredAt`; never a new row per cycle. 429 → exponential backoff; alert after 3 consecutive (so within three intervals, not one). Cycle bookkeeping lives in `ConnectorState`.
4. Surfacing: SignalR `SyncAlertRaised` to all clients viewing affected trains; connector-wide failures show a banner on every screen; in-app notification to RTEs and Release Managers; team webhook after 3 consecutive failures.
5. **Watchdog** (separate timer): if `ConnectorState.LastCycleCompletedAt` is older than 3 intervals, raise a `SyncEngine`/`Stalled` alert (D30). Backup, export and webhook failures raise alerts the same way.
6. Links older than 3 intervals render as stale even without an error.
7. Mismatch rules v1: train Executing but CHG not in Implement; train Complete but CHG not Closed after 24 h; train Complete but a Jira fix version not Released after 24 h; CHG planned window ≠ train deployment window; Jira fix-version release date ≠ train target.
8. Alerts auto-resolve after one clean cycle; history stays.
9. Store keys, states and dates only, never ticket summaries (OI-12).

### 5.4 Session engine (state-insulated UI)
- UI state (selected train/node, open drawer, filters, scroll anchors, unsent drafts) saved to `UserSessionState` keyed by (user, clientId). `clientId` lives in `sessionStorage`. Debounce 1 s, plus save on `visibilitychange`.
- A reopened tab restores its own state; a new tab starts from the user's most recent state.
- URL carries train + selected node (deep links survive refresh).
- `SchemaVersion` on state; unknown version resets layout but keeps drafts as raw text. 256 KB cap (CHECK).
- No modals; centre workspace is never unmounted by navigation. A 409 keeps the draft and shows the conflicting change.

### 5.5 Notifications and escalation
In-app inbox (`Notifications`) plus optional team webhooks (no SMTP in v1, OI-7). Both carry the one message style of 5.2 (workspace, release key and title, UTC times, deep link when `App:PublicBaseUrl` is set). Gate entered InProgress → owner. At 50% of the time from entry to `DueOn` → reminder. `DueOn` passed → escalation level 1 to Release Manager; +1 business day → level 2 to RTE. Step late ≥5 min → owner + RTE; ≥30 min → Release Manager. Go/No-Go condition 1 h before expiry → condition owner.

### 5.6 Background services
`SyncPollerService`, `SyncWatchdogService`, `NotificationScheduler` (gate reminders, condition expiry), `ForecastService` (on step events), `BackupService` (SQLite online backup API every 15 min + nightly, 30-day retention, D3), `ExportWorker` (PDF/XLSX jobs from `ExportJobs`), `SessionStateJanitor` (drop client states idle > 30 days).

## 6. API surface

REST under `/api/v1`. Mutations take `If-Match: <Version>`; 409 returns the current row. State changes are action endpoints; 422 bodies name the failing guard: `{"guard":"GateLockout","gates":[…]}`.

| Area | Endpoints |
|---|---|
| Trains | `GET/POST /trains`, `GET/PATCH /trains/{id}`, `POST /trains/{id}:clone`, `:archive`, `GET/PUT /trains/{id}/window`, `GET /trains/{id}/readiness` (guard list used by the "To reach Executing" line; same checks as `:advance`) |
| Lifecycle | `POST /trains/{id}:advance {to}`, `:abort`, `:complete {closeCode, notes}`, `:rehearsed-rollback`, `:capture-baseline` |
| Change record | `GET/PUT /trains/{id}/change-record`, `GET/POST/DELETE /trains/{id}/cis` |
| Products | `GET/POST /trains/{id}/products`, `PATCH/DELETE /products/{id}` |
| Gates | `GET/POST /trains/{id}/gates`, `PATCH /gates/{id}`, `POST /gates/{id}:start` `:certify` `:fail` `:reopen`, `GET /gates/{id}/transitions` |
| Waivers | `POST /gates/{id}/waivers`, `POST /waivers/{id}:approve` (no `:reject`; see Q-005) |
| Tasks | `GET/POST /gates/{id}/tasks`, `PATCH /tasks/{id}`, `POST /tasks/{id}:complete` `:reopen` |
| Parser | `POST /trains/{id}/tasks:parse`, `POST /trains/{id}/tasks:commit` |
| Runbook | `GET/POST /trains/{id}/steps`, `PATCH /steps/{id}`, `PUT /steps/{id}/dependencies` |
| Runs | `POST /trains/{id}/runs {mode}`, `POST /runs/{id}/steps/{stepId}:start` `:done` `:fail` `:skip`, `POST /runs/{id}:end`, `GET /runs/{id}/forecast` |
| Governance | `POST /trains/{id}/gonogo`, `POST /gonogo/{id}/conditions`, `POST /conditions/{id}:close`, `GET/POST /freezes`, `POST /freezes/{id}/overrides`, `GET/PATCH /trains/{id}/pir`, `/trains/{id}/known-issues` |
| Blockers | `GET/POST /trains/{id}/blockers`, `POST /blockers/{id}:resolve` |
| Release model | `GET/PATCH /trains/{id}/release` (key, owner, owning team, branch, on-call, type, target environments; PATCH needs the train's `If-Match`), `PATCH /workspace {keyPrefix}`, `GET/POST /release-types`, `PATCH /release-types/{id}`, `:archive` `:unarchive` (REOS-107, RT1, D46) |
| Versions | `GET/POST /versions`, `GET/PATCH /versions/{id}`, `:archive` `:unarchive`, `GET/PUT /trains/{id}/version` (join, move or leave: `{versionId}`, `If-Match` the train's), `POST /trains/{id}:create-next` (REOS-117, RT2, D48) |
| Environments, services | `GET/POST /environments`, `GET/PATCH /environments/{id}`, `:archive` `:unarchive`; `GET/POST /services`, `GET/PATCH /services/{id}`, `:archive` `:unarchive`; `PUT /products/{id}/service {serviceId | serviceKey}` (REOS-109, D42) |
| Deployments | `GET /deployments?environmentId&serviceId&trainId&state`, `GET /deployments/{id}` (with events), `GET /trains/{id}/deployments`, `GET /trains/{id}/environments` (per-environment state of each service in the release); admin: `GET/POST /ingest-keys`, `POST /ingest-keys/{id}:revoke` |
| Push ingest | `POST /ingest/deployments` (create or update by `externalId`), `POST /ingest/events` (up to 100 per call); `Authorization: Bearer rk_…` (or `X-Api-Key`), a per-workspace key, no cookie and no role; idempotent; 401 for a bad key (audited), 429 beyond the rate limit (REOS-110, D42) |
| Milestones | `GET/POST /trains/{id}/milestones`, `PATCH/DELETE /milestones/{id}`, `POST /milestones/{id}:done` `:undone` (informational key dates; never a guard, Q-0840..Q-0846) |
| Milestone slip (REOS-216) | `GET /milestones` (every release; `trainId`, `owner`, `team`, `status`, `sort=slip`), `GET /milestones/{id}/slip` (history, needs, needed by), `GET /trains/{id}/milestone-path` (critical path), `POST /milestones/{id}/dependencies`, `DELETE /milestone-dependencies/{id}` (Plan). Slip = current date minus the date in the milestone's audit "Add" row; statuses On track, At risk, Late, Done, Done late (Q-216) |
| Evidence | `POST /attachments` (multipart, 50 MB max, SHA-256 server-side), `GET /attachments/{id}` |
| Integrations | `GET/POST /trains/{id}/links`, `GET /sync/health`, `GET /sync/alerts`, `POST /sync/alerts/{id}:resolve`, `POST /sync:run-now` |
| Comms | `GET/POST /trains/{id}/comms`, `POST /comms/{id}:preview`, `POST /comms/{id}:dispatch {channel}`, `GET /trains/{id}/comm-schedule` |
| Templates | `GET/POST /templates`, `GET/PUT /templates/{id}`, `POST /templates/{id}:approve` `:retire` `:new-version`, `/comm-library` |
| Analytics | `GET /analytics/{metric}?from&to&now&releaseTypeId&workspaces&groupBy` (M1–M24); `GET /analytics/scope`; `GET /analytics/xlsx`, `/analytics/{metric}/xlsx`, `/analytics/portfolio.pdf` (REOS-121). `train`, `product`, `riskTier` and `gateClass` are not supported (Q-046e) |
| Import | `POST /imports/{kind}:preview` (multipart), `POST /imports/{id}:commit` |
| Export | `GET /export/{grid}.csv` or `.xlsx`, `POST /exports {kind, trainId}` → job, `GET /exports/{id}` |
| Calendar | `GET /calendar?from&to[&releaseTypeId][&segment]`, `GET /ics/{token}/trains/{id}.ics`, `GET /ics/{token}/all.ics`, `POST /me/ics-token:rotate` |
| Session / me | `GET/PUT /me/session/{clientId}`, `GET /me/work`, `GET /me/notifications`, `POST /notifications/{id}:read` |
| Audit | `GET /audit?train&entity&from&to`, `GET /audit.csv` (GovernanceOfficer, RTE) |
| Admin | `/users`, `/teams`, `/holidays`, `/webhooks`, `/connectors` |

SignalR hub `/hub/trains`: join a group per open train; server pushes `TrainChanged{id,version}`, `StepChanged`, `ForecastChanged`, `SyncAlertRaised`, `DeploymentChanged{id,version,trainId}`, `NotificationCreated`, and `ServerTime` every 10 s (client computes clock offset for countdowns). Clients refetch rather than trust payloads.

## 7. Screens

Reference: `docs/ui/mockups/*.html` (open in a browser) and `*.png`. Layout: three panes: left **Stream** (trains by state), centre **workspace**, right **Inspector / drawer**. Details in `UI.md`.

| # | Screen | Must show |
|---|---|---|
| 1 | Planning workspace | "To reach Executing" guard line from the same checks the API uses; products rollup; gate timeline to scale in business days; inline checklist of the selected gate; Inspector with certify eligibility and the reason when disabled |
| 2 | Live runbook | Now, window countdown, forecast finish, time to rollback deadline, steps done; per-step plan / actual / forecast bars on a window-scaled axis; forecast-crosses-deadline alert; running-step drawer (timer, instructions, notes, Done/Fail/Skip) |
| 3 | Bulk parser drawer | Line-numbered text, inline error/warning markers, parsed preview, disabled commit with reason |
| 4 | Communication drawer | Template with token highlighting, hydrated preview with "data as of", T-minus schedule, dispatch actions; centre shows the Go/No-Go record |
| 5 | Sync health | Banner for connector-wide failure; connectors table; mismatches with rule; alerts with counts; watchdog status |
| 6 | Analytics | Six headline figures; charts titled with their finding; CSV/XLSX/SVG per chart |
| 7 | Imports & exports | Import preview (new/updated with diffs/unchanged/error), error table, export catalogue, ICS link, recent jobs with SHA-256 |
| 8 | Evidence pack PDF | See §9 |

## 8. Analytics (queries in `db/analytics.sql`, tested by `tests/reference/seed_and_query.py`)

| Key | Metric | Definition |
|---|---|---|
| M1 | On-time rate | completed trains with actual end ≤ **baseline** planned date ÷ completed |
| M2 | Slip days | actual end − baseline planned date |
| M3 | Gate cycle time | first InProgress → first Certified/Waived, median and p90, per gate name |
| M4 | Gate first-pass | gates never Failed or Waived ÷ gates |
| M5 | Late certification | certified after `DueOn`; average days late |
| M6 | Scope churn | products added + removed since baseline |
| M7 | Step variance | start lateness and duration overrun per step (Live runs) |
| M8 | Runbook summary | total overrun and worst step per train |
| M9 | Blocker aging | open blockers by severity × (<1 d, 1–3, 3–7, ≥7) |
| M10 | Outcomes | rollback rate; close code ≠ Successful ÷ completed |
| M11 | Freeze exceptions | overrides per window; average TTL |
| M12 | Comms timeliness | sent ≤ due ÷ scheduled; missed |
| M13 | Waiver rate | waived ÷ certified Compliance gates, by month |
| M14 | Sync health | links by state; stalest sync; open alerts |
| M15 | Throughput | completed per month; median created→complete days |

### Executive metrics (REOS-121, D49)

M16 to M24 serve the VP and Director views. They read **across a set of workspaces** (`workspaces=` slugs, or `all`), always limited to the workspaces the person is a member of: a workspace they are not a member of is the same 404 `WorkspaceNotFound` as anywhere else, so a figure never includes one. No new role. Each row starts with six group columns (`workspace, team, release_type, version, segment, quarter`), `''` where the request (`groupBy=`) does not group by it. A quarter is calendar (`2026-Q3`) unless `Analytics:FiscalYearStartMonth` says otherwise (`FY2027-Q1`, Q-121a). A release's **track** is read from its type's name: `CERT`, `Production`, or `Other`. A release's **segment**: `Standard` for a Production release (every Standard client takes its date, D47), `On-Demand` when it has On-Demand client dates, else `No client segment`; one release can be in both segments, so segment rows are not additive.

| Key | Metric | Definition |
|---|---|---|
| M16 | Time to restore | first Failed step of a rolled-back Live run → the run's end; median and longest |
| M17 | Predictability and change failure | M1/M2 by group **and by track** (CERT and Production measured separately): completed, measured (has a baseline), on time, on-time %, median and longest slip; change failed (close code ≠ Successful) and its % |
| M18 | Risk and compliance exceptions | per kind: waivers granted, freeze overrides granted, Go conditions left open past expiry, gates decertified, Compliance gates certified after `DueOn`, PIRs overdue |
| M19 | Approval latency | median and p90 hours: waiver requested → approved; freeze override requested (audit row) → granted; a gate's last task done → certified |
| M20 | Slip reasons | target moves after the baseline (audit rows): moves, days later/earlier, by reason. A reason is only what the records show (a No-Go decision with that new date); a manual move is "Not recorded" until a reason code exists (needs a `TargetChanges` table: owner decision, proposal 1.6 question 3) |
| M21 | Risk exposure | **as of now**: open releases by risk tier: nearest target, past target, with blockers, open blockers, High/VeryHigh without a rehearsed rollback |
| M22 | Throughput by group | completed releases and lead time (created → complete), median and p90 |
| M23 | Deployment success and availability | deployments linked to a release: successful, failed, rolled back, success %, confirmed threshold breaches (availability ones apart) |
| M24 | PIR follow-through | reviews of releases that ended in the period: held, held by their due date (`Pir:DueBusinessDays`), overdue now, review actions done and overdue |

**Gate analytics (REOS-215, core, no module; the Gates tab).** M29 gate cycle time by gate, class, release type and owner team (first In progress to first Certified, median and p90, hours); M30 first-pass rate; M31 waiver rate per gate name; M32 waiver reasons as written (waivers have no reason code); M33 open waivers with their age; M34 overdue gates with business days overdue, oldest due day first; M35 overdue gates in the buckets 1-2, 3-5, 6-10 and 11+; M36 gates due in the next 7 and 14 days. A figure built from fewer than 3 gates is a dash with its reason, never 0. M33 to M36 are as of now and ignore the period; M34 to M36 are the Gate board's rows. Decisions: `docs/QUESTIONS.md` Q-215.

The **VP view** is portfolio and quarter rollups, change failure rate, time to restore, risk and compliance exceptions, risk exposure and deployment success. The **Director view** is team and version operations (M22, M17), gate cycle time (M3), blocker ageing (M9), slip reasons, approval latency and PIR follow-through. The analytics workbook takes `workspaces` and `groupBy` and holds M1 to M24; the **portfolio PDF** (`/analytics/portfolio.pdf`, QuestPDF, same page identity and UTC rule as the other PDFs, REOS-137/D51) prints the headline, quarter and workspace tables, lead time, exceptions and risk exposure for the workspaces asked for (all of the person's own by default).

M10 and M15 are labelled release-level, not DORA (no CI/CD commit data in v1). Queries run via `SqlQuery<T>` with bound parameters. Evidence-pack generation writes the values it prints to `MetricSnapshots`.

## 9. Import and export

### CSV import
| Kind | Upsert key | Required | Optional |
|---|---|---|---|
| Trains | Title | Title, TargetReleaseDate, RiskTier | Template, ChangeTicketNumber, WindowStart, WindowEnd, Owner (email), Team (handle), Branch, OnCall (email or @team), ReleaseType (required on a new release once the workspace has types), BetaNumber (1 to 3, Beta types only), Environments (names, comma separated); the export adds a read-only `#Key` (REOS-107) |
| Products | Train + ProductName | Train, ProductName, VersionTag, ProjectCode | ServiceKey (a service of the catalog, REOS-109) |
| Gates | Train + SequenceOrder | Train, GateName, SequenceOrder, OffsetDays, RequiredBefore, Owner | GateClass |
| Tasks | Train + Gate + Description | Train, Gate, Description, Owner | Product, Order |
| RunbookSteps | Train + StepCode | Train, StepCode, Title, Section, PlannedStart, DurationMin, Owner | Product, DependsOn, Instructions |
| ExternalLinks | System + Key + Entity | Train, EntityType, EntityRef, System, Key | — |
| Holidays | Day | Day, Name | — |
| Users | Email | Email, DisplayName, Role | Handle |
| Teams | Handle | Handle, Name, Members (`;`-separated emails) | — |
| Clients | Name | Name, Segment (`Standard` or `On-Demand`) | CertEnvironment (an environment's name; required for an On-Demand client, empty for a Standard one); the export adds read-only `#Id`, `#Archived`, `#Version` (REOS-118) |

Rules (all enforced in code): UTF-8 (BOM ok), RFC 4180, header required, case-insensitive headers, ≤10,000 rows / 5 MB; **unknown columns are errors**; columns starting `#` are skipped (exports mark read-only fields with `#` so files round-trip); ISO-8601 only, timestamps need `Z` or an offset; owners must exist (email or `@handle`); `DependsOn` = `;`-separated step codes resolved within file + train, cycles rejected; modes **Append** (existing key = error) and **Upsert** (changes audited with before/after), no replace-all; plan imports refused once Executing/Complete; task import into a Certified gate warns it will decertify; preview returns counts + `[{row, column, message}]`; commit is one transaction; `ImportJobs` stores file SHA-256 and errors, and a job with errors cannot commit (trigger).

### Exports
| Export | Format | Contents |
|---|---|---|
| Any grid | CSV, XLSX | current filters + visible columns + ids; XLSX frozen header, typed cells. Last, read-only `#Workspace` and, for a grid about releases, `#ReleaseKey #ReleaseOwner #ReleaseTeam #ReleaseEnvironments` (an import skips `#` columns, so files still round-trip; the trains grid has its own `Owner`, `Team`, `Environments` and `#Key`) |
| Release report | PDF | summary, products, gate timeline + cycle times, blockers, comms sent, close code, scorecard |
| Runbook run sheet | PDF, CSV | before: plan, owners, deps, rollback; after: actuals, variance, skips with notes |
| Audit evidence pack | PDF + ZIP | change record; certifications with timestamps + SoD check; transition log; waivers + freeze overrides with reasons; Go/No-Go + conditions; attachment manifest with SHA-256; audit-log extract; metric snapshot. ZIP adds files + `manifest.csv` (columns `workspace, release_key, owner, team, environments` follow `zip_path`) |
| Post-release scorecard | PDF | planned vs actual, on-time, churn, variance, incidents/rollback, PIR |
| Portfolio report | PDF | the person's workspaces for a period: headline, by quarter, by workspace (CERT and Production on-time apart), lead time, exceptions, risk exposure (REOS-121; rendered in the request, not an export job) |
| Analytics workbook | XLSX | `GET /analytics/xlsx`: a `Parameters` sheet first (workspace, period, filters, generated-at in UTC with the display zone beside it, data as-of, a table of the sheets), then `M1`..`M15`, each equal to its per-metric download (REOS-141, Q-141a). Per-metric download: an `About` sheet with the workspace; the per-release metrics (M2, M6, M7, M8) add `release_key, owner, team, environments` after the metric columns |
| Audit log | CSV | filtered events with before/after JSON |
| Calendar | ICS | gate due dates, milestones, windows, freezes, and the Standard and On-Demand client dates of CERT and Production releases (release type and version in the category and description); stable UIDs; per-user revocable token; times only |

Every PDF, the manifest, the grids and the analytics workbook say which workspace they came from and carry the release key, owner, team and environments (REOS-137). PDF times are UTC, labelled, with the display zone beside them (D51): `Mon 2 Nov 2026 14:14 UTC (09:14 CT)`; no second reading when `Display:TimeZone` is UTC. Mechanics: PDFs are `ExportJobs` background jobs; header = document name and workspace; footer = generated-at, generated-by, release key and title, workspace, train `Version`, page n of m; PDF SHA-256 stored. Charts in PDFs are the client's ECharts SVG sent with the request; unattended exports use ECharts `renderToSVGString` in a small Node step. CSV/XLSX cells starting `= + - @`, tab or CR are prefixed with `'` (OWASP CSV injection). Evidence packs are regenerated on demand, never cached.

## 10. Non-functional

| Area | Target |
|---|---|
| Scale | 50 concurrent users, 200 trains, 100k audit rows |
| Latency | p95 API < 300 ms at that load |
| Recovery | restore from backup < 30 min; RPO ≤ 15 min |
| Security | OIDC; role checks on every endpoint; antiforgery for cookie auth; secrets via Data Protection; webhook allowlist; CSV injection escaping; attachments stored outside `wwwroot`, served with `Content-Disposition: attachment` |
| Accessibility | keyboard reachable, real `<button>`/`<a>`, WCAG AA contrast (tokens already comply), `prefers-reduced-motion` |
| Platforms | server on Windows Server or Linux; client in current Edge, Chrome, Safari on macOS and Windows |
| Observability | structured logs (Serilog to file), health endpoint `/healthz` reporting DB, poller, watchdog |
| Dev ports | API `http://127.0.0.1:6080`, Vite `http://127.0.0.1:6273` (IPv4 loopback: `localhost` binds IPv6 only on Windows) proxying `/api` and `/hub` |
| Time | server stores and returns UTC; screens, PDFs and messages show UTC labelled, with `Display:TimeZone` (default America/Chicago, D24) beside it (D44, D51), and business days count in that zone; all server time from an injected `TimeProvider` |
