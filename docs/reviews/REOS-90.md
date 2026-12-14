# REOS-90 gap report: the seven redesign screens against Figma and the UI rules

Mode: findings only. No product code, no schema change. Written 2026-12-14 on branch `reos-review-90` from `main@123c4d4`.

## 1. What this report is built from (and what it is not)

| Source | How it was used |
|---|---|
| Jira REOS-90 and its 44 children (REOS-91 to REOS-114, REOS-123 to REOS-142, REOS-207) | Read. Every child is **Done**. The epic itself still reads *To Do* (last updated 2026-10-22). The epic's scope note says dark mode, mobile and tablet are not in the Figma file. |
| Figma file `uxMlQ7LTNoW8sIKWSIeY98`, the seven light frames (6:4718, 6:4990, 6:5279, 6:5552, 6:5838, 6:6058, 6:6333) | Read with `get_metadata` (layer names, structure, sizes, and the text that is stored in layer names). **No screenshots were taken and no variables were read.** Where the metadata gives only a placeholder layer name ("Title", "Value"), this report does not claim what the text says. The dark frames were not read. |
| `CLAUDE.md` rule 9, `docs/UI.md`, `docs/ui/tokens.css`, `docs/ui/redesign-tokens.json` | Read. `python3 tools/gen_tokens.py --check` was run: "tokens.css matches redesign-tokens.json". |
| `docs/ui/mockups/` | These are the pre-redesign mockups (Main, Runbook, Comms and others). None of them is one of the seven redesign screens, so they were not used as the reference for this epic (REOS-102 reached the same conclusion). |
| `docs/review/UX_WORKFLOW_REVIEW.md`, `docs/review/ACCESSIBILITY_AUDIT.md` | Read the headers. Both audit `main@c9a1180`, a pre-redesign tree, so their per-line findings are not carried over. |
| `docs/QA_REPORT_REOS-102.md`, `docs/QA_REPORT_REOS-142.md`, `docs/proposals/redesign-mapping.md` | Read. Their claims are quoted as *reported*, not re-run (see section 2). |
| `src/ReleaseMgmt.Web/src`, `src/ReleaseMgmt.Api/Endpoints`, `tests/e2e/specs` | Read and searched. File references below are relative to `src/ReleaseMgmt.Web/src` unless a path starts with `src/`, `tests/` or `docs/`. |

### Not done

- **No screenshots, no running app.** This container has no `dotnet` (`which dotnet` finds nothing), so the API cannot start and the app cannot be driven in Chromium. Nothing here was verified by looking at a rendered screen. No image was committed.
- **No axe run, no unit or e2e run.** The "axe clean in light and dark" column below rests on the spec files that exist and on the REOS-102 and REOS-142 reports. I did not execute them. REOS-142 says CI was blocked by a billing lock and its numbers are from a local run on 2026-10-29. I have not checked CI status since.
- **No pixel comparison with Figma.** Only structure, text and layout skeletons were compared.
- **Dark frames and Figma variables were not read** (see above).

## 2. Verdict at a glance

Status legend: **Built** (the frame's content is present and bound to data), **Partly built** (present, but with named parts missing or not bound), **Missing**.

| # | Screen (Figma node) | Story | Verdict | One-line reason |
|---|---|---|---|---|
| 1 | Organization overview (6:4718) | REOS-95 | **Partly built** | Cards, throughput and attention list are built. The activity table has no Environment or Owner column, and Environment health is an empty state although environments exist. |
| 2 | Release portfolio and calendar (6:4990) | REOS-96 | **Built** (extended) | The week grid, upcoming windows and capacity panel exist. Open question: whether lanes are per team as in the frame. |
| 3 | Release detail and readiness (6:5279) | REOS-97 | **Partly built** | Team, Owner, Target environments, Release branch and On-call show "Not recorded" although the API serves them. External dependencies is an empty state. |
| 4 | Orchestration pipeline (6:5552) | REOS-98 | **Built** (with named omissions) | Stage graph, steps, canary panel and Pause run exist. "Autosaved" and the canvas maximize control are not built, by decision. |
| 5 | Approvals and governance (6:5838) | REOS-99 | **Partly built** | Queue and decision pane work on the derived queue. Request changes, Policy library and Policy coverage are still disabled or empty although REOS-113 is Done and the API exists. |
| 6 | Deployment monitoring (6:6058) | REOS-100 | **Built** | All frame regions are present, with Rollback and Pause behind confirmation dialogs. Not verified: the time-range control and the "refresh 5s" text. |
| 7 | Audit history (6:6333) | REOS-101 | **Partly built** | The table, filters and details panel exist. The integrity banner and the signature line still say "not hash-chained or signed" although REOS-114 is Done and `/audit/integrity` returns the chain result. |

The single biggest pattern: **five screens carry copy and disabled states written before the backing stories landed** (REOS-107, 109, 110, 113, 114 are Done). The UI was not revisited. That is where the real gap is, rather than in layout.

## 3. Cross-cutting checks against CLAUDE.md rule 9 and `docs/UI.md`

| Rule | Result | Evidence |
|---|---|---|
| Tokens only, no hard-coded colour | **Met (by search, not by running the unit test)** | Searched all `.css`, `.ts` and `.tsx` under `src/ReleaseMgmt.Web/src` for hex, `rgb(`, `rgba(` and `hsl(` literals: **no match**. Also no named-colour declarations and no `fill="red"`-style attributes. `docs/UI.md` says a web unit test fails on a literal; I did not run it. Generated tokens are in sync (see section 1). |
| No checkboxes, no toggle switches | **Met** | No `type="checkbox"`, `type="radio"` or `role="switch"`/`role="checkbox"` anywhere under `src/ReleaseMgmt.Web/src`. Choices are native selects (`FilterSelect`) and buttons. |
| Status never colour alone | **Met by construction; not re-verified** | `StatusChip` is dot plus word. REOS-102 check 4 reports every `os-chip` carries a word and dots are `aria-hidden`. The Overview attention items use a chip with a word (`shell/Overview.tsx`, `AttentionRow`) where the frame uses an icon. The throughput legend (`shell/ThroughputChart.tsx:39-42`) pairs a swatch with a word and also offers a "Day (UTC)" data table. |
| Confirmation dialogs for destructive actions | **Partly met** | `ConfirmDialog` guards Pause run and Fail step (`orchestration/Orchestration.tsx:203`, `orchestration/RunPanels.tsx:157`), Rollback and Pause/Resume rollout (`deploy/DeploymentMonitor.tsx:241`), and the audit page. **Seven actions still use the older inline confirm (`ConfirmInline`) instead of a dialog**: Fail gate and Decertify (`Planning.tsx:515,518`), Delete evidence (`Evidence.tsx:91`), Close PIR and Exit hypercare (`Closeout.tsx:152,226`), Close condition and Remove CI (`Governance.tsx:99,196`). They are reached from the Release detail screen's sections. `docs/UI.md` says `ConfirmDialog` is "the only dialog" for destructive or irreversible actions. Whether an inline confirm is acceptable for these is an owner call; the report only records that the rule is not applied uniformly. |
| Times UTC, labelled, with local time alongside (D44) | **Met per the QA reports; spot-checked in code** | REOS-102 spec 7 reports every clock time in `main` on 16 screens has a UTC or zone label beside it. Code spot-checks: Calendar day labels and "Window · UTC" columns (`Calendar.tsx:175,190,195-197`), Audit `Stamp` renders "`HH:MM:SS UTC (local)`" (`AuditViewer.tsx:23-29`), Overview windows via `windowText` give UTC with a local secondary line. Not re-run. |
| Axe clean in light and dark | **Specs exist for all seven screens; not run here** | `tests/e2e/specs/{overview,calendar,release-detail,orchestration,approvals,deployments,audit}.spec.ts` each mention `dark` and use axe. REOS-102 and REOS-142 report clean runs. Light `text/tertiary` fails contrast (2.64 to 2.95:1) and is therefore decoration-only; Q-102b is still open in `docs/QUESTIONS.md`. |
| Fonts from the OS | Not examined | Outside this epic's screens. |

### 3.1 Shell (REOS-94, REOS-207)

| Frame element (read from metadata) | Built? | Reference |
|---|---|---|
| Rail 216 wide; utility bar 64 high | **Built.** All seven frames now read 216 and 64 (the earlier mismatch in Q-102c and Q-142a was addressed by REOS-207). | `docs/QA_REPORT_REOS-142.md`, Gap 1; frames measured in this review |
| Navigation: the seven destinations in order with Lucide icons | **Built** | `shell/nav.ts` `NAV[0]` |
| Approvals count badge | **Built** (hidden at zero) | `docs/UI.md` Shell section; `shell/Sidebar.tsx` |
| Control plane card and user card in the rail footer | **Built** | `shell/health.ts`, `shell/UserMenu.tsx` |
| Search with ⌘K hint, bell, clock in UTC | **Built** | `shell/UtilityBar.tsx`, `shell/clock.ts` |
| Management destinations (Service catalog, Environments, Teams & settings) | **Built** (REOS-155, REOS-156 added the first two) | `shell/nav.ts` `NAV[1]` |
| "Workspace meta" block in the rail ("8 teams · 42 services · 24 active releases") on the Overview and Orchestration frames only | **Not checked** against the sidebar; the other five frames do not have it | Frame 6:4718 node 20:300 |
| Utility bar "Date chip" ("Last 14 days") and "Workspace pill" on the Overview and Orchestration frames only | **Not built in the bar.** The date range is a page action on Overview only; Orchestration has none. The two frames disagree with the other five, which have a plain breadcrumb and no date chip. | Frames 6:4718 node 20:359, 6:5552 node 20:655 |
| Mobile, tablet | Out of scope per the epic | Epic description |

## 4. Screen by screen

### 4.1 Organization overview, Figma 6:4718, REOS-95: **Partly built**

Code: `shell/Overview.tsx` (92 lines), `shell/ThroughputChart.tsx`, `shell/overviewApi.ts`. Spec: `tests/e2e/specs/overview.spec.ts`.

| Frame element | Status | Notes |
|---|---|---|
| Breadcrumb "Workspace / Overview" | Built | `PageHeading trail` |
| Title "Organization overview" and its description | **Differs** | App title is "Overview" with description "Releases in flight, what needs attention, and how recent releases went." (`Overview.tsx:36`). The frame's title is a different string. A copy decision, not a defect. |
| Page actions: "Last 14 days" (calendar icon) and "Create release" (plus icon) | Built | `FilterSelect` "Date range" and a primary Button with the Plus icon, shown to planners only (`Overview.tsx:31-34`). |
| Four metric cards (Active releases, Running now, Need attention, Deployment success) | Built | Same labels. The success card shows an em dash and no unit when there is no data (`Overview.tsx:70`). |
| Release throughput panel with a Successful / Failed legend | Built | Legend plus a "Day (UTC)" data table with an extra "With issues" column (`ThroughputChart.tsx:39-47`). |
| Release activity table, columns Release, Status, **Environment**, **Owner**, Window | **Partly built** | App columns: Release, Type, Client dates, Status, Risk, Window (`Overview.tsx:50-56`). **Environment and Owner are absent.** The same data is already bound in the Releases list (`releases/Releases.tsx:49-52`: team and owner, environments), so the data exists. `Overview.tsx:12` still says owner, team and environment "have no source yet (B3, D42)", which is no longer true. |
| "View all releases →" link in the table heading | **Missing** | No link in the panel's `meta` (`Overview.tsx:62-64` holds the Client segment select instead). |
| Table footer "Showing 5 of 24 …" and "SYNCED 14:32:08" | Partly built | App footer: "Showing N releases · as of <UTC>"; no "of 24" total. |
| Needs your attention, with a "3 priorities" chip | Built | Chip with a word; items link to the release or gate. |
| Environment health panel (three environments with status chips and region, a "Next freeze" property) | **Missing** | The panel is an empty state: "Environments are not tracked yet … once environments and deployments are in ReleaseOS (REOS-110)" (`Overview.tsx:73-75`). REOS-109 and REOS-110 are Done, and `/environments` and the deployments list exist (`environments/`, `deploy/`). "Next freeze" appears only on the calendar. |

UI rules: tokens only, no checkbox or switch, loading, empty and error states are the shared ones, windows give UTC with local beside it. The Overview also hosts a `DataQualityPanel` that is not in the frame (REOS-218).

### 4.2 Release portfolio and calendar, Figma 6:4990, REOS-96 (with REOS-134): **Built**, with open points

Code: `Calendar.tsx` (440 lines), `calendarModel.ts`, `calendar.css`. Specs: `calendar.spec.ts`, `calendar-types-clients.spec.ts`.

| Frame element | Status | Notes |
|---|---|---|
| Heading with two actions (download icon, plus icon) | Built | App heading: `ExportMenu` and a plan action (`Calendar.tsx:224-225`). The frame's title text is not recoverable from metadata, so no copy comparison is made. |
| View tabs: the frame has three | Built, extended | App has four (Week, Month, Timeline, Release list), `Calendar.tsx:228`, from REOS-134. |
| Filters: the frame has three (two dropdowns, one filter button) | Built, extended | App has Status, Risk tier, Release type and, off the list tab, Client segment (`Calendar.tsx:231-234`). |
| Week header: seven UTC days, a "Today" marker, a "Timezone" label | Built | `os-cal-zone` shows "UTC" (`Calendar.tsx:211`). |
| **Lanes per team ("Workstream" rows with a team name and service count)** | **Not verified, probably differs** | A search of `Calendar.tsx` and `calendarModel.ts` for `ownerTeam` and `team` finds nothing. The Releases list does carry `ownerTeam` (REOS-107). So per-team lanes are probably not built even though the data now exists. Needs a look at the running screen. |
| Status legend and a summary line in the calendar footer | Built | `os-cal-foot`, `data-testid="cal-summary"` (`Calendar.tsx:241`). |
| Upcoming release windows table (five columns) | Built | `DataTable` with "Window · UTC" and "Target date · UTC" columns. |
| Capacity & constraints panel (a notice, two properties, a policy line) | Built | `Calendar.tsx:353`. Production slots "3 of 4" have no source (mapping doc B3 note); the panel contents were not read line by line. |
| Not in the frame | Added | Month, Timeline, list, Subscribe, CAB meetings, client date cards. These are extensions from REOS-116 to 120, 134 and 178. |

### 4.3 Release detail and readiness, Figma 6:5279, REOS-97 (with REOS-126, REOS-127): **Partly built**

Code: `release/ReleaseDetail.tsx` (371 lines), `release/model.ts`, `Planning.tsx`, `Governance.tsx`, `Closeout.tsx`, `Evidence.tsx`. Specs: `release-detail.spec.ts`, `plan-structure.spec.ts`.

| Frame element | Status | Notes |
|---|---|---|
| Heading with a trail, title and two actions (pencil icon, workflow icon) | Partly built | Title is "RLS key + name" when the title carries a key (`ReleaseDetail.tsx:152`). Actions are Export, Live runbook and the lifecycle button (`:154`). **There is no "Edit release" action** (the frame's pencil action); editing is done in the page's sections. |
| Release context row: two status chips, Team, Owner, Window | **Partly built** | Chips and Window are built. **Team and Owner render "Not recorded"** (`ReleaseDetail.tsx` rows with `NOT_RECORDED`). `ReleaseModelView` already carries `Owner`, `OwnerTeam`, `Branch`, `OnCallUser`, `OnCallTeam` (`src/ReleaseMgmt.Infrastructure/Services/ReleaseModelService.cs:15`, served by `GET /trains/{id}/release`, `src/ReleaseMgmt.Api/Endpoints/ReleaseModelEndpoints.cs:29`), and the Releases list already shows them. The page reads `type` from the same model but not these fields. |
| Five tabs | Built | Overview & readiness, Services, Dependencies, Approvals, Activity (`release/model.ts:91-93`). |
| Operational notice with an action link | Built | `releaseNotice`, "Review blockers →" (`ReleaseDetail.tsx:235`). |
| Quality gates panel: score chip, progress bar, five-column table | Built | `ProgressBar` "Gates ready", "Show gates" filter (`:244-249`). |
| Service manifest table with a version label | Built (as Products) | Mapped to products and the baseline lock (mapping doc). The per-environment state columns in the frame have no source. |
| Go / no-go panel, dark, with decision, rationale, owner, time and one action | Built | `Panel inverse` (`:257`). The action is the Record Go/No-Go button in the action row. |
| Release properties: five rows | **Partly built** | Seven rows, but **Target environments, Release branch and On-call render "Not recorded"** (`release/model.ts:128,131,133`), although the API serves all three (REOS-107 Done). |
| External dependencies panel with three entries | **Missing, by decision** | An empty state "Not tracked yet" (`ReleaseDetail.tsx:320-321`). The mapping doc puts cross-release dependencies out of v1 (PROJECT_SCOPE section 2). Record as an open owner decision, not as an oversight. |

Rule 9 on this screen: the actions under the Release detail sections still use inline confirms for seven destructive actions (see section 3).

### 4.4 Orchestration pipeline, Figma 6:5552, REOS-98 (with REOS-128): **Built**, with named omissions

Code: `orchestration/Orchestration.tsx`, `Pipeline.tsx`, `RunPanels.tsx`, `orchLogic.ts`. Spec: `orchestration.spec.ts`.

| Frame element | Status | Notes |
|---|---|---|
| Heading "Orchestration pipeline" with Pause run (pause icon) and View deployment (activity icon) | Built | `Orchestration.tsx:111-128`. Pause run opens a `ConfirmDialog` that asks for a reason (`:203`); non-planners get a `DisabledAction` with the reason. |
| Run context: status chip, run id, trigger, elapsed, release selector | Built | Plus a Run mode select (Live / Rehearsal). |
| Four tabs (Pipeline, Run history, Configuration, Variables & secrets) | Built | `Orchestration.tsx:26`. Variables & secrets is an empty state by design: credentials never live in ReleaseOS (`RunPanels.tsx:203`, rule 11). |
| Progressive delivery graph, five stage cards with a status chip, three task lines, a summary and a time | Built | One card per runbook section, each a button that announces name and status. The frame shows five stages named by environment; the app uses the runbook sections (documented in Q-98a to Q-98d). |
| Canvas actions "Autosaved" and a maximize icon | **Not built, by decision** | The mapping doc says to drop "Autosaved" (a run view is read-only). No maximize control found. |
| "Run rules" strip: a policy line and a concurrency value | **Partly built** | The app prints "On failure: stop downstream stages · Rollback: called by a person, automatic on SLO breach when armed" (`Orchestration.tsx:170`). No concurrency value. |
| Execution steps table with a Live chip and a run-log link | Built | `Pipeline.tsx:75` (Live chip). Run-log link not verified. |
| Canary analysis panel: percent, phase, progress bar, four properties, a policy state | Built | `Pipeline.tsx:104-146`, bound to deployments and telemetry (REOS-110, 111). Shows an empty state when no canary is linked. |

### 4.5 Approvals and governance, Figma 6:5838, REOS-99 (with REOS-113): **Partly built**

Code: `shell/Approvals.tsx`, `shell/ApprovalDecision.tsx`, `shell/approvalsApi.ts`, `shell/approvals.css`. Spec: `approvals.spec.ts`.

| Frame element | Status | Notes |
|---|---|---|
| Heading with two actions (sliders icon "Manage policies", list-checks icon "Review queue") | **Not built, by decision** | The mapping doc says to hide both; the app heading holds the Export menu only (`Approvals.tsx:63-66`). |
| Four tabs | Built | Pending, Decided, Exceptions, Policy library (`Approvals.tsx:53-56`). |
| Metric cards | **Differs** | The frame has none; the app has four (`Approvals.tsx:69-72`). Recorded as Q-142a. |
| Request queue panel: four items with id, deadline, title, release, requester; a governance note | Built | Derived queue from `GET /approvals`. |
| Decision panel: release context, status chip, window | Built | `ApprovalDecision.tsx:180-183`. |
| Three evidence cards with "Open evidence" | **Partly built** | Shows a gate's attachments as links; otherwise "No evidence is attached to this gate" (`ApprovalDecision.tsx:189-195`). The frame's test report, scan and rollback cards have no source (Q-0990). |
| Approval chain table (approver, role, state chip, note) | **Partly built** | One approver, with the note "Several required approvers, a change-window check and policy rules are not modelled yet (REOS-113)" (`ApprovalDecision.tsx:206`). REOS-113 is Done. |
| Policy checks row | Partly built | Only the checks this app has (certify eligibility, separation of duties). |
| Decision comment field with a requirement label | **Missing** | No comment field in `ApprovalDecision.tsx`. |
| Actions: Request changes and Approve & record | **Partly built** | Approve is built. **Request changes is a `DisabledAction`** with the reason "Request changes needs REOS-113" (`ApprovalDecision.tsx:117-118`). |
| Policy library tab | **Missing** | Empty state "No approval policies yet" (`Approvals.tsx:80-81`), and the card "Policy coverage: Not available … (REOS-113)" (`:72`). |

**Why this matters:** `src/ReleaseMgmt.Api/Endpoints/ApprovalEndpoints.cs` serves `/approval-policies`, `/approval-policies/coverage`, `/approval-requests`, `/approval-requests/{id}:decide`, `:resubmit`, `:cancel`, `/exceptions`, `/waivers/{id}:decline`, and the freeze override decline. A search of `src/ReleaseMgmt.Web/src` for `approval-policies`, `approval-requests` and `/exceptions` finds **no use**. The backend for the missing parts exists; the screen was not wired to it.

### 4.6 Deployment monitoring, Figma 6:6058, REOS-100 (with REOS-110, 111, 112, 140): **Built**

Code: `deploy/DeploymentMonitor.tsx` (275 lines), `deploy/Deployments.tsx`, `deploy/EventStream.tsx`, `deploy/LineChart.tsx`, `deploy/deployApi.ts`. Spec: `deployments.spec.ts`.

| Frame element | Status | Notes |
|---|---|---|
| Heading with Rollback (undo icon) and Pause rollout (pause icon) | Built | Rollback is destructive and opens a `ConfirmDialog`; Pause or Resume does too (`DeploymentMonitor.tsx:163-171,241`). Disabled states carry their reason in words (`DisabledAction`). |
| Deployment context: status chip, `RLS / RUN` id, environment selector, service and version | Built | `FilterSelect` "Environment" (`:194`). |
| Live indicator "LIVE · REFRESH 5s" and a "Last 30 minutes" selector | **Not verified** | The page has a live channel (`live` prop), a heartbeat refetch, an offline state (`:158`) and a range, but the exact words and the range control were not read. Check in the running app. |
| Four metric cards (canary traffic with pods, error rate, p95, availability) | Built | Seen via `MetricCard`. |
| Two health charts with a threshold line, a canary window and a deployment marker; series legend | Built | `LineChart.tsx`, with a legend (`DeploymentMonitor.tsx:227`). The charts have text alternatives per REOS-102 check 5. |
| Health policy bar "Automatic rollback armed · All SLO gates passing" | Built | A `Notice` (`:230`). |
| Service rollout table (service, version, pods, traffic, health, state) | Built | `:234-236`. |
| Deployment events panel with "STREAM CONNECTED", an event count and "Open full logs" | Built | `EventStream.tsx`. The log link was not verified. |
| Not in the frame | Added | A deployments list (`Deployments.tsx`, REOS-140) with search, filters and export. |

### 4.7 Audit history, Figma 6:6333, REOS-101 (with REOS-114): **Partly built**

Code: `AuditViewer.tsx` (300 lines), `auditLogic.ts`, `audit.css`. API: `src/ReleaseMgmt.Api/Endpoints/AuditEndpoints.cs`. Spec: `audit.spec.ts`.

| Frame element | Status | Notes |
|---|---|---|
| Heading with Retention policy and Export audit log | Built | Retention opens an info `Notice` saying events are kept indefinitely and exports 365 days (`AuditViewer.tsx:230-232`). The frame's "365 days immutable retention" is a different claim; the mapping doc chose "kept indefinitely". |
| **Audit integrity banner**: "Audit chain verified · No missing or altered events", 12,846 retained events, 365 days, last verified time, archive sync | **Partly built, and stale** | App banner: "Append-only protection verified … Not hash-chained or signed yet (REOS-114)" (`AuditViewer.tsx:48-51`). The component's own comment says "There is no hash chain yet (REOS-114), so it never says chain verified" (`:38`). REOS-114 is Done: `GET /audit/integrity` returns `hashChained`, `status`, `sealedRows`, `pendingRows`, `firstBad`, `verifiedAt` and `headHash` (`AuditEndpoints.cs:36-40`). The client interface declares `hashChained` (`AuditViewer.tsx:19`) but a search finds **no use of it** and none of the other chain fields. The archive-sync line has no source. |
| Filter bar: search, date, release, actor, event type, "412 events today" | Built | `SearchField`, three `FilterSelect`s and From/To (UTC) dates (`:237`). |
| Event table: Time · UTC, Event, Resource, Actor, Outcome | Built | `:254`. Outcome is derived (mapping doc). |
| Pagination "Showing 1–11 of 412" with Previous and Next | Built | Cursor paging with a total (`:15,152-169`). |
| Event details panel: status, id and UTC time, properties, change diff, evidence, copy button | Built | `PropertyList`, `Copy event record` (`:91,106`). |
| **Cryptographic record**: "Signed · Hash chain verified" and a SHA-256 value | **Partly built, stale** | The panel says "Not signed. The log is append-only; signatures and a hash chain arrive with REOS-114" (`:104`). Per-event hash display is not built. |

## 5. Prioritised gaps (what to do next, none done here)

| # | Gap | Screens | Type | Where |
|---|---|---|---|---|
| 1 | Audit page does not show the hash-chain result `/audit/integrity` already returns; the "not hash-chained or signed" copy is now wrong | 4.7 | Wiring and copy | `AuditViewer.tsx:19,38,48-51,104` |
| 2 | Approvals ignores the approval-policy, approval-request, decide and exceptions API: Request changes is disabled, Policy library and Policy coverage are empty, one approver only, no decision comment | 4.5 | Wiring | `shell/ApprovalDecision.tsx:117,206`, `shell/Approvals.tsx:72,80` |
| 3 | Release detail shows "Not recorded" for team, owner, target environments, release branch and on-call although the release model serves them | 4.3 | Wiring | `release/model.ts:128-133`, `release/ReleaseDetail.tsx` context row |
| 4 | Overview activity table lacks Environment and Owner columns; its code comment says there is no source | 4.1 | Wiring | `shell/Overview.tsx:12,50-56` |
| 5 | Overview Environment health is an empty state although environments and deployments exist; "Next freeze" is not shown | 4.1 | Wiring | `shell/Overview.tsx:73-75` |
| 6 | Seven destructive actions use an inline confirm, not `ConfirmDialog` | 4.3, section 3 | Rule 9 | `Planning.tsx:515,518`, `Evidence.tsx:91`, `Closeout.tsx:152,226`, `Governance.tsx:99,196` |
| 7 | Calendar lanes: confirm whether per-team lanes are wanted now that `ownerTeam` exists | 4.2 | Check, then maybe build | `Calendar.tsx`, `calendarModel.ts` |
| 8 | Missing small items: "View all releases →" on Overview, "Edit release" on Release detail, a concurrency value in the Orchestration run rules | 4.1, 4.3, 4.4 | Small build | see tables |
| 9 | The Overview and Orchestration frames carry a utility-bar date chip and workspace pill that the other five frames do not; the frames need one answer before the bar is changed | 3.1 | Owner decision | frames 6:4718, 6:5552 |
| 10 | External dependencies stays an empty state | 4.3 | Owner decision (PROJECT_SCOPE section 2) | `ReleaseDetail.tsx:320` |
| 11 | Copy differences from the frames (Overview title, retention wording, Approvals metric cards) | 4.1, 4.5, 4.7 | Owner decision (Q-142a) | see tables |

## 6. What would close the "not verified" items

1. Run the app (needs .NET 10) and screenshot the seven screens in light and dark at 1600 px, then compare with `get_screenshot` of each frame. Items marked *Not verified* above are the first to check: the calendar lanes, the Deployments time-range and "refresh 5s" text, the Orchestration run-log link, the Overview rail meta block.
2. Run `cd tests/e2e && npx playwright test overview calendar release-detail orchestration approvals deployments audit redesign-qa` for the axe results in both themes.
3. Read the dark frames (REOS-103) and the Figma variables for a colour check; this review did not.
