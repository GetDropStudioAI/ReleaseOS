# REOS-182 · CAB module QA: clean add-on (D56) and the redesign QA bar

Follows `docs/QA_REPORT_REOS-102.md` and `docs/QA_REPORT_REOS-142.md` (same bar: axe serious/critical in light and dark, loading, error with Retry, empty, keyboard, live regions). Chromium only (Q-102a), Playwright's default viewport, on 2026-12-03. CI is not polled; every result below is from a local run on the final tree.

Evidence added by this story: `tests/ReleaseMgmt.Api.Tests/CabQaTests.cs` (37 test cases) and `tests/e2e/specs/cab-qa.spec.ts` (4 tests). They sit on top of the per-story CAB tests (`Cab*Tests`, `cab*.spec.ts`), which all still pass.

**Result: 27 numbered checks (8 module-off, 6 role-matrix, 4 accessibility, 9 end-to-end) and the states matrix (6 screens × 2 themes, five states each where the screen has them): all pass, 0 fail. 1 defect found and fixed, 2 findings logged (Q-182a, Q-182b), none hidden.**

## 1 · Module off: the CAB is a clean add-on

| # | Check | How | Result | Evidence |
|---|---|---|---|---|
| 1.1 | No CAB route answers anything but an empty 404 | The test lists every route the host maps under `/api/v1/cab` (from `EndpointDataSource`, not by hand), calls each with a planner, module off | **Pass** | `CabQaTests.With_the_module_off_no_mapped_CAB_route_…`: every route, status 404, body `""` |
| 1.2 | Authorisation still comes first, so a probe learns nothing | Same loop signed out; a Viewer on `POST /cab/changes` | **Pass** | 401 on every route signed out; 403 for the Viewer |
| 1.3 | No CAB table read, nothing written | Count of `ChangeRequests` + `CabMeetings` after the probes | **Pass** | `0` |
| 1.4 | The core is untouched | Trains, calendar, analytics M1, modules answer 200 with the module off | **Pass** | same test |
| 1.5 | No SignalR `CabChanged` event | A real hub connection; a real change is raised with the module on (event heard), then the module is switched off and a CAB service write is made (nothing heard in 4 s) | **Pass** | `CabQaTests.A_real_CAB_write_is_pushed_on_the_live_channel_only_while_the_module_is_on` |
| 1.6 | No ICS entry, no analytics metric or workbook sheet, no evidence-pack section | Existing per-story tests, rerun | **Pass** | `CabSchedulingTests.With_the_module_off_the_new_routes_are_404_and_no_meeting_reaches_the_calendar_or_the_feeds`; `CabMinutesAndMetricsTests` (index is M1–M24, workbook 25 sheets, M25–M28 404 in `/`, `/csv`, `/xlsx`); evidence pack: `…the_pack_has_no_cab_file_no_manifest_row_and_no_heading_even_when_changes_exist` |
| 1.7 | No navigation entry, screens are "Page not found" | Existing e2e specs, rerun | **Pass** | `cab.spec`, `cab-scheduling.spec`, `cab-workbench.spec`, `cab-conflicts.spec`, `cab-minutes-metrics.spec` ("module off" tests) |
| 1.8 | The existing suite passes with the module off (it is off by default) | API: 380 tests (role matrix, modules, calendar, ICS, analytics, exports, realtime, all CAB). e2e: 76 tests (modules, calendar, analytics, exports, live, a11y, all CAB specs) | **Pass** | 380 passed, 0 failed (7 min); 76 passed in the run that held one failure of my own new test, which is fixed and rerun (see below) |

## 2 · Role matrix of every CAB action

`CabQaTests.Each_CAB_endpoint_admits_exactly_the_roles_its_policy_names…` is table-driven: **32 rows, one per mapped CAB route** (create / submit / cancel / implement / close a change; decide; schedule; edit; start / complete / cancel a meeting; respond; invite; attendance; remove; agenda add / edit / move / remove; presence; conflicts; calendar; proposals; minutes PDF; rules). Each row runs for Viewer, RTE, Release Manager and Governance Officer **with fresh real rows** (a draft change, a submitted change requested by the Viewer, a planned meeting with all four on the roll and the change on its agenda), plus signed out.

| # | Check | Result | Evidence |
|---|---|---|---|
| 2.1 | Plan routes (18 rows): 200 for RTE and Release Manager, **403 for Viewer and Governance Officer**, 401 signed out | **Pass** | 18 rows × 5 callers |
| 2.2 | Decide (`POST /changes/{id}/decisions`): 200 for RTE, Release Manager, Governance Officer; 403 for Viewer; 401 signed out | **Pass** | matches the `CabDecide` class of `EndpointRoleMatrixTests` |
| 2.3 | Read routes (13 rows incl. respond, presence, conflicts, calendar, proposals, minutes): 200 for all four; 401 signed out. `:respond` answers 200 for all four because each is on the roll | **Pass** | 13 rows × 5 callers |
| 2.4 | Minutes PDF: no role is refused; 200, or the readable 422 `ExportLicence` where the host has no PDF licence | **Pass** | row accepts 422 only for this route |
| 2.5 | Metrics M25–M28: 200 for all four roles, 401 signed out. Enable / disable the module: 403 for Viewer and Governance Officer | **Pass** | two facts in `CabQaTests` |
| 2.6 | The matrix cannot go stale | **Pass** | `Every_mapped_CAB_route_has_a_row_in_the_role_matrix`: a new CAB route fails until classified, a row for a removed route fails too |

Comparison with `EndpointRoleMatrixTests`: its CAB lines (32 routes: Read 13, Plan 18, CabDecide 1) and this table agree route for route and class for class; where it asserts the class, this asserts the behaviour with real rows (Q-182c).

## 3 · Accessibility, states, both themes (axe serious/critical, wcag2a/aa, 21a/aa, best-practice)

`cab-qa.spec.ts` "A. states", run in light and dark. A state is forced by routing the screen's own GET (slow 2.5 s, 500, `[]`), then Retry is clicked with the API restored.

| Screen | Loading | Error + Retry | Empty | Populated | Dialog open |
|---|---|---|---|---|---|
| Change list (`/cab`) | **Pass** | **Pass** | **Pass** ("No change requests yet") | **Pass** | n/a |
| Change detail | **Pass** | **Pass** | n/a | **Pass** | **Pass** (Cancel change) |
| Meetings list | **Pass** | **Pass** | **Pass** ("No CAB meetings yet") | **Pass** | n/a |
| Meeting workbench | **Pass** | **Pass** | n/a (no list) | **Pass** | **Pass** (Complete meeting) |
| Schedule a meeting | n/a (form usable while people load) | **Pass** (people list) | n/a | **Pass** | n/a |
| New change request | n/a | **Pass** (risk rules) after the fix below | n/a | **Pass** | n/a |

Every loading state is a `role=status` `aria-busy` with words; every error says what failed, the server's reason, and has a Retry that clears it; no cell is colour alone. 12 passes (6 screens × 2 themes), each with axe on every state it has.

Already covered by earlier specs, rerun and passing: the Analytics "Change advisory" tab (4 figures, 4 panels, axe light and dark: `cab-minutes-metrics.spec`), the calendar overlay (`cab-conflicts.spec`), the Modules tab with its Enable and Disable dialogs (`modules.spec`), the 409 and refusal notices (`cab.spec`, `cab-workbench.spec`).

| # | Check | Result | Evidence |
|---|---|---|---|
| 3.1 | Keyboard tour of the change list: 5 stops, document order (positions strictly increase, no positive tabindex), each stop visible, named and with a focus ring; Shift+Tab goes back; Enter on "New change request" opens the form | **Pass** | "B. keyboard tour" |
| 3.2 | Dialogs (Cancel change, Complete meeting, Enable CAB module): Enter opens, focus moves in, Tab and Shift+Tab (6 each) never reach the page behind, Escape closes, **focus returns to the opener**; Escape on Enable changes nothing | **Pass** | same test |
| 3.3 | Live regions: "raised" is announced after the form, "accepted" after the invitee answers, "CAB module enabled" after the dialog | **Pass** | `announcer` assertions in "C. end to end" and `modules.spec` |
| 3.4 | No checkboxes or switches on the CAB screens or the module dialog; destructive actions (cancel, reject, complete) ask first | **Pass** | `cab.spec` (0 `switch`/`checkbox`), dialogs above |

## 4 · End to end (Playwright, real UI, two other people in their own sessions)

"C. end to end", one test, passing in 8 s with `Pdf__QuestPdfLicense=Evaluation`:

| # | Step | Result |
|---|---|---|
| 4.1 | Enable the module with the button and the confirmation dialog: the navigation entry appears here **and in another open session, without a reload** (a marker on `window` survives) | **Pass** |
| 4.2 | Raise a change through the form (live region says so), submit it | **Pass** |
| 4.3 | Schedule a CAB through the form, inviting two people | **Pass** |
| 4.4 | The invitee answers Accept on the workbench (`aria-pressed`, announced) | **Pass** |
| 4.5 | Chair starts the meeting; a Governance Officer selects the item, comments, Approves; the change is Approved | **Pass** |
| 4.6 | Complete through the confirmation dialog ("Meeting complete") | **Pass** |
| 4.7 | Download the minutes PDF: `cab-minutes-2033-06-07.pdf`, 52 118 bytes, `%PDF-` header (without the licence the test asserts the readable licence message instead, Q-182d) | **Pass** |
| 4.8 | Disable through the dialog (says data is kept): the entry goes and the other session's open workbench becomes "Page not found" **with no reload**; the API answers 404 for the meeting and its minutes | **Pass** |
| 4.9 | Enable again: the entry and the same workbench come back live, with the data that was kept | **Pass** |

Not through the UI in step 4.3–4.5: the change is added to the agenda by API, because **no screen can add a change to an agenda or invite someone to an existing meeting** (Q-182b, not fixed).

## Defects

| # | Defect | Outcome |
|---|---|---|
| D1 | **Risk rules panel** (change list and New change request): while loading it said "The rules could not be loaded." (a false error for a moment), and when the request really failed it said the same with no reason, no Retry and no announcement. | **Fixed**: `RiskPanels.tsx` `RiskRulesPanel` now loads its own rules and shows a loading state, then, on failure, an `ErrorState` with the server's reason and Retry (callers `Cab.tsx`, `ChangeList.tsx` no longer pass it). Covered by "A. states" (New change request, error + Retry, both themes). |
| D2 | **Missed live push on first connect.** The shell reads the module list at mount, then connects to the live channel. A module switched on or off between the two was never pushed to that session, so its navigation entry stayed wrong until a reload. Found by CI (macOS, run 47021065351: the second session in the end-to-end test never saw the entry) and once locally. | **Fixed**: `live.ts` re-reads the modules once the first connection is up. End-to-end and `modules.spec` passed 3 of 3 reruns. |
| Q-182a | The shared `ErrorState` is a `role="status"` (polite), not an alert, although its comment says "announced at once". App-wide, not CAB-specific. | **Logged**, not changed: it would change every screen. One-line fix proposed in `docs/QUESTIONS.md`. |
| Q-182b | No screen adds or removes agenda items or invites people to an existing meeting (the API does). A chair cannot build an agenda from the UI. | **Logged**, not fixed: a feature, not a local fix. |

Two failures of my own tests during development were the tests, not the app: the Tab-order check used viewport positions in a scrolling container (now document order), and the first Tab in a page starts at "Skip to content" (the tour now starts from the heading).

## Limits
- Chromium only; one viewport. Safari/Firefox are the cross-browser workflow's job (REOS-149).
- The Analytics tab and the calendar overlay were not put through the forced-failure matrix here; their axe and module-off checks are the earlier specs' (listed above).
- ICS content with the module **on** (UID, one entry) and the minutes PDF's text were not re-read in this story; they are `CabSchedulingTests` and `CabMinutesAndMetricsTests`.
- The role matrix proves the HTTP layer and the service refusals it meets (chair rule, separation of duties); it does not re-prove every guard (`Cab*Tests` do).
- Not run: the full Api suite (35 min, by instruction) and the full Playwright suite. Run: the 380-test CAB/role/module/calendar/analytics/export/realtime subset and 76 Playwright tests across the CAB, module, calendar, analytics, export, live and a11y specs.

## How to rerun
```
dotnet test tests/ReleaseMgmt.Api.Tests --filter "FullyQualifiedName~CabQaTests"
cd tests/e2e && Pdf__QuestPdfLicense=Evaluation npx playwright test --trace off --project=chromium specs/cab*.spec.ts   # 29 tests, about 3 min
```

## Final local run
- `dotnet build -c Release`: 0 warnings, 0 errors. `npm run build` OK. Web unit tests: 300 pass. Workflow test: OK.
- `CabQaTests`: 37 pass. CAB / role matrix / modules / calendar / ICS / analytics / export / realtime API subset: 380 pass, 0 fail.
- Playwright: `specs/cab*.spec.ts` 29 pass (5 files, including the 4 new tests); with modules, calendar, analytics, exports, live and a11y specs, 76 pass at the earlier run.
