# REOS-158 · CAB module: gap report (no product code)

**Date:** 2026-12-14 · **Mode:** read-only review; no schema, no product code changed. Findings live only in this file.
**Epic (Jira):** REOS-158, status **To Do**, no assignee, no fix version, no comments, no acceptance section of its own. Last updated 2026-11-25.
**Basis:** Jira read through the Atlassian connector (epic and the nine children); repository at `main` (`123c4d4`); `docs/DECISIONS.md` D56, D57, D63, D64; `docs/QUESTIONS.md` (Q-174 to Q-182d); `docs/QA_REPORT_CAB.md`.

## 1 · What I ran and what I only read

| Check | How | Result |
|---|---|---|
| Schema oracle | `python3 tests/reference/test_schema.py` | 1756 passed, 0 failed (this review) |
| Upgrade scripts | `python3 tests/reference/test_upgrades.py` | 0 failures (this review) |
| Jira statuses | `parent = REOS-158` plus the epic | read (below) |
| Code, test and doc presence | file and symbol lookups | read, **not executed** |
| .NET suites, Playwright, axe | **not run here** (35-minute Api suite; CI is not polled) | **taken from `QA_REPORT_CAB.md` (2026-12-03), not re-verified** |

## 2 · Child stories

The epic has nine children plus one more tagged to it in `docs/proposals/roadmap-stories.md`. **All ten are Done in Jira.**

| Story | Jira | Evidence in the repo | Gap against the story's own acceptance |
|---|---|---|---|
| **REOS-174** Module entitlements, Enable button | Done | `WorkspaceModules` (schema.sql:81), upgrade `014_workspace_modules.sql`, `Domain/Services/Modules.cs`, `ModuleTests.cs`, `modules.spec.ts`, Q-174 | None found. Plan entitlement later plugged in by REOS-203 (`TenantAddOns`, upgrade 035). Module-off regression is proved in REOS-182. |
| **REOS-175** CAB data model and services | Done | `ChangeRequests`, `CabMeetings`, `CabAgendaItems`, `CabAttendees`, `CabDecisions` (schema.sql:1223-1304); upgrade 016; `CabServiceTests` (36), `CabTriggerBackstopTests` (8); schema oracle green | None found. Story says "upgrade script 013"; it is **016** (renumbered at merge, Q-175). `RiskFactors` is free text in the table; the visible rules are in the service (REOS-176). |
| **REOS-176** Change screens, visible risk rules | Done | `Domain/Services/ChangeRisk.cs`, `ChangeRiskTests` (9), `ChangeRiskConfigTests`, `cab/ChangeList.tsx`, `ChangeDetail.tsx`, `GET /cab/risk-rules`, `cab.spec.ts` (409 and Viewer cases) | None found. Thresholds are settings with defaults (D56). |
| **REOS-177** Separation of duties, database-enforced | Done | Three rules documented beside the triggers (schema.sql:3534-3545), `CabTriggerBackstopTests`, service guards `ChangeSelfApproval`, `ChangeChairSoleApprover`, `ChangeEmergencyNeedsReview` | None found. "Audit records the refused attempt" was not re-checked in code; claimed by the story, covered by the CAB service tests. |
| **REOS-178** Meeting scheduling, invitations, calendar | Done | `CabMeetingSeries` (schema.sql:1525), upgrade 020, `CabSchedule` (holiday-aware), `CabCalendar.cs`, `CabSchedulingTests` (12), `cab-scheduling.spec.ts`, Q-178a | Built to its Q, but **not done** (Q-178a): meeting clash warning, free/busy, `.ics` download of one meeting from the workbench, editing a series as a whole, notifying someone removed from the roll. |
| **REOS-179** CAB workbench | Done | `cab/Workbench.tsx`, `workbenchLogic.ts`, `CabWorkbenchApiTests`, `cab-workbench.spec.ts` (two-browser-context 409), Q-179 | Substitutions, all logged in Q-179: **Skip is a move to the end** (no Skipped flag); **timer is browser-only** (not stored, not shared); attendee "responses" are Invited/Attended/Absent marks; required comment is enforced on the screen, not by the service (API requires a rationale only for Reject). |
| **REOS-180** Conflict, freeze, blackout visibility | Done | `ChangeConflictService.cs`, `Domain/…ChangeConflicts`, `ChangeConflictsTests` (9), `CabConflictApiTests`, `cab-conflicts.spec.ts`, calendar "Changes in this period" with a ◆ marker | **Story scope "show conflicts on … the CAB agenda item" is only partly met.** `AgendaConflictsPanel` exists in `ConflictPanels.tsx:93` but **no screen mounts it** (grep finds only its definition). The workbench shows client-side flags (`flagsFor`) from REOS-179 instead. Also not done (Q-180): conflict count on the change list, conflicts on the ICS feed. |
| **REOS-181** Minutes PDF, evidence pack, metrics | Done | `CabMinutesAndMetricsTests` (19), `CabPackFilesTests`, metrics M25-M28, `cab-minutes-metrics.spec.ts`, Q-181 | Minutes PDF needs a QuestPDF licence (`Pdf__QuestPdfLicense`); without it the user sees a readable 422 `ExportLicence` (Q-182d). The PDF's text was **not re-read** in the QA story (QA report "Limits"). |
| **REOS-182** CAB module QA | Done | `docs/QA_REPORT_CAB.md`: 27 checks and a states matrix, all pass; `CabQaTests` (37 cases), `cab-qa.spec.ts` (4) | Chromium only, one viewport. **Not run:** the full Api suite and full Playwright suite (a 380-test and 76-test subset were). Two open findings: **Q-182a** (`ErrorState` is `role="status"`, not an alert, app-wide) and **Q-182b** (below). |
| **REOS-209** Hands-on ServiceNow trial | **Done**, but see §4 | none | **Its acceptance is not evidenced.** The story needs a person and a "findings note" that updates `servicenow-comparison.md` section 10 from "documentation absence" to "tested". Section 10 is unchanged: it still reads "Verification pass results (25 Nov 2026, second agent)" and "Change in a PDI is **unverified**". No findings note and no screenshots exist (`grep REOS-209` in docs finds only the roadmap row). |

## 3 · Epic-level acceptance (from the epic's description) that is unmet or unproven

The epic carries scope, not numbered acceptance lines. Each clause below is checked against it.

| Epic clause | Status | Evidence / gap |
|---|---|---|
| Enabled per workspace by an "Enable CAB module" button with a confirmation dialog; plan-controlled; audited (D63) | **Met** | REOS-174; QA 4.1, 4.8, 4.9, 3.2 |
| Off by default; the core works without it | **Met** (per the QA report) | QA 1.1-1.8; **suite not re-run in this review** |
| Meeting calendar | **Met** | REOS-178; ICS and calendar tests |
| Agenda of changes | **Partly met** | API has add/remove/invite; **no screen adds a change to an agenda or invites to an existing meeting** (Q-182b, logged, not fixed). A chair cannot build an agenda from the UI; the QA end-to-end adds it by API. |
| Attendee list | **Met** | Workbench roll with live presence |
| Per-item approve/reject with required comment | **Met, with a caveat** | Required on the screen only (Q-179); the API requires a rationale for Reject only |
| Conflict and blackout visibility | **Partly met** | Change detail and calendar yes; **agenda item panel unmounted**; no ICS or list-count conflicts (Q-180) |
| Decisions on the meeting record; completed state | **Met** | Completed meeting refuses further decisions (`CabMeetingClosed`); minutes can still be written after completion (Q-179, owner not yet answered) |
| Change record (Standard/Normal/Emergency; risk from visible rules; links to release, Go/No-Go, freezes) | **Met** | `ChangeRequests` columns; freeze link is derived conflict detection, not a stored link (by design, Q-180) |
| Out of scope respected (no CMDB, custom forms, workflow designer, scripting) | **Met** | Fixed schema, no custom fields; none found in the tables or services reviewed |
| Positioning claims validated (REOS-209, implied by the epic's reliance on `servicenow-comparison.md` §11) | **Unmet** | See §4 |

## 4 · Human checks outstanding

1. **REOS-209, hands-on ServiceNow trial** (needs a person with a Personal Developer Instance). Not evidenced anywhere in the repo; Jira shows Done. Until it is done, claims that Digital Product Release lacks release trains/environments and that ServiceNow has no native separation of duties rest on documentation absence and community posts (`servicenow-comparison.md` §10). **Decision for the owner:** reopen REOS-209, or accept the story as Done and record why.
2. **Owner answers to the "say if wrong" items.** None of Q-174, Q-175, Q-176, Q-178a, Q-179, Q-180, Q-181, Q-182a-d has a recorded answer in `docs/QUESTIONS.md`. The ones that change behaviour: Skipped flag and stored timer (Q-179); whether completion locks minutes (Q-179); whether Standard changes are exempt from the approve-over-conflict reason (Q-180); the `ErrorState` alert role (Q-182a).
3. **Cross-browser and real-client checks** for CAB screens are the cross-browser workflow's job (REOS-149 to 153), not CAB QA; this review did not look at their results.
4. **Minutes PDF on a licensed host** (the QA end-to-end downloaded it only with `Pdf__QuestPdfLicense=Evaluation`).
5. **Full regression** (`tools/regress.sh`): the QA report ran subsets only. Re-run before the epic is closed.

## 5 · Recommendation

**Do not close REOS-158 yet; it can be closed after three small items.** The module is built and QA'd to the standard the stories set, every child story is Done, and the schema oracle (1756) and upgrade checks are green today. The remaining gaps are narrow:

1. **REOS-209:** either run the trial and update `servicenow-comparison.md` §10, or reopen the story and carve it out of the epic so the epic's engineering scope can close. Done without a findings note is a false Done.
2. **Q-182b (agenda and invite screens)** and the **unmounted `AgendaConflictsPanel`** are product gaps against the epic's "agenda of changes" and "conflict visibility" lines. File one follow-up story for both (front-end only, no schema), or have the owner accept them as out of the epic in `docs/QUESTIONS.md`.
3. **Full regression** green on `main`, then close the epic with the owner's sign-off. Epic status is also stale: still "To Do" with all children Done; move it through In Progress and Done with that sign-off, not before.

Everything else listed as "not done" in Q-178a, Q-179, Q-180 and Q-182 is a deliberate, logged deferral and does not block closing, provided the owner has seen the list.
