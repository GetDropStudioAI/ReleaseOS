# Cross-browser findings (REOS-149)

Input for REOS-150 (Firefox), REOS-151 (Edge) and REOS-152 (WebKit/Safari). Nothing in the product was fixed in REOS-149. **Round 2 (2026-11-28) is first; the tables after it are the history of rounds 0 and 1** (the 2026-11-26 container run, then the first fixes) and their "skipped with a ticket key" statements are out of date: no spec skips for a browser any more.

**How this was produced.** `tests/e2e` (275 specs) run once per engine against a fresh host started through `start.py` (demo seed, one worker), on 2026-11-26 in the Linux dev container, Playwright 1.63:
`E2E_CROSS_BROWSER=1 npx playwright test --project=<name>`.

| Engine | Result (full run) | Notes |
|---|---|---|
| chromium (baseline, the per-PR gate) | 274 passed, 1 skipped, 0 failed (26.5 min) | the skip is an existing data-condition skip in `analytics.spec.ts`/`redesign-qa.spec.ts`, not a browser skip |
| firefox 155 | 244 passed, 1 skipped, **30 failed** (49 min) | |
| webkit (Playwright build) | 252 passed, 1 skipped, **22 failed** (31 min) | Linux WebKit is not Safari: macOS runs in CI will say more |
| msedge | **275 passed, 0 failed, 0 skipped** (windows-latest, see the Edge section) | not run in the Linux container; the `cross-browser` workflow run on 2026-11-27 is the evidence |

Each failure below is a spec failure (light and dark theme variants counted separately). Every one of them is currently skipped with its ticket key in the spec, so the `cross-browser` job is green and a *new* regression shows up. Remove the skip when the story fixes the cause.

## Round 2 (2026-11-28): the run on `main` e8c2bfc, and what was done about it

Evidence: Cross-browser run 46097892473 (schedule, 2026-11-28 02:24 UTC), Playwright 1.63 on the real runners. The full suite is now 340 tests per engine.

| Engine | Run on `main` e8c2bfc | This branch (`reos-xb-round2`) |
|---|---|---|
| chromium (per-PR gate) | not part of this workflow | **340 passed, 0 skipped, 0 failed** (33 min, local, Linux Chromium) |
| msedge on windows-latest | 339 passed, **1 failed** (46 min) | fix below; **not yet run on Windows** |
| firefox on macos-latest | 337 passed, **3 failed** (59 min) | fix below; **not yet run on macOS** |
| webkit on macos-latest | 318 passed, 5 skipped, **17 failed** (55 min) | fix below; **not yet run on macOS** |

Local checks on this branch: web build, web unit tests (249), `dotnet build -c Release` (0 warnings), schema oracle (706), workflow check, and the full Chromium suite above. The three other engines have only the CI run to go by (see "What stays unverified").

### Edge: 1 failure, a test that assumed an empty page

| Spec | Error | Cause | Fix |
|---|---|---|---|
| `qa-142.spec.ts:70` "the five frames that use the token shell" | `Portfolio & calendar: heading top (frame: 28 below the bar)`: expected 92, received 127.84 | **Test.** The error context in artifact `playwright-msedge` shows the Sync health banner on the page ("Jira rejected our credentials since Sat 28 Nov 02:44 UTC"), an alert left by an earlier spec in the shared demo database. The banner is 35.84 px tall and moves the page down, as designed. The heading was exactly 28 px below the top of the content (127.84 - 99.84) | The spec asserts 28 below the top of the page content, and that the content starts at 64 or lower; the frame's 28 is still exact |

### Firefox: 3 failures

| Spec | Error | Cause | Fix |
|---|---|---|---|
| `api-tokens.spec.ts:67` | `grantPermissions: Unknown permission: clipboard-read` | **Test setup.** The spec is newer than the clipboard fix and granted the permissions itself | `captureClipboard` / `copiedText` from `support.ts` |
| `workspaces.spec.ts:42` | `page.evaluate: Test timeout of 60000ms exceeded` inside axe | **Slow, not wrong.** Six axe scans of Teams & settings (about a thousand text nodes); 45 s on Edge | Budget 180 s |
| `releases.spec.ts:119` | `locator.click: Test timeout of 60000ms exceeded`, waiting for "Clear filters" | **Not diagnosed.** Passes in 5 s alone and in earlier full runs; failed twice in the full macOS Firefox run. The trace is in artifact `playwright-firefox` and was not read | Budget 120 s. **Open if it recurs**; one candidate is the saved filter not reaching the server before the next page load, which would be a product race, not slowness |

### WebKit on macOS: 17 failures, 4 causes

| Spec(s) | Count | Error | Cause | Fix |
|---|---|---|---|---|
| `train-close:29`, `deployments:186`, `gallery:70`, `orchestration:139`, `redesign-qa:341`, `cab:110` | 6 | `toBeFocused` on the button that opened the dialog or the edit: `inactive` | **Product.** The first Safari fix (REOS-152 part 1) did not work on macOS: after a click the engine focuses the nearest focusable container, not `<body>`, so `focusOpener()` returned the container. The 5 earlier failures of this kind were the same | `focus.ts`: the pressed control is focused on `mouseup` and `focusOpener()` prefers it when focus is on `<body>` or an ancestor of it. Unit test `focus.test.ts` |
| `synchealth:30` ("Close (Esc)" focused), `audit:30` (Escape closes the panel; light, dark) | 4 | focus not on the clicked button, so Enter and Escape went nowhere | **Product**, same cause: the spec presses Enter and Escape right after clicking a button | same fix |
| `a11y-screens:131` (tour; light, dark), `:234` (Dark and Light choice), `api-tokens:148` | 5 | `Tab never reached /^Overview$/ in 80 presses`; `/account and appearance/`; `toBeFocused` on "Make token" | **Safari's keyboard model.** Without "Press Tab to highlight each item", Tab skips buttons and links; Option+Tab reaches them | `pressTab(page)` presses Alt+Tab on macOS WebKit, Tab elsewhere; same assertions. The three `REOS-152` Tab skips (`analytics`, `gallery`, `importexport`) are removed for the same reason. **Unverified that Playwright's WebKit honours Alt+Tab** |
| `api-tokens:67` | 1 | `grantPermissions: Unknown permission: clipboard-write` | Test setup (as Firefox) | `captureClipboard` / `copiedText` |
| `deployments:61` (dark) | 1 | test timeout 60 s, in `toContainText` after scenario set-up | Slow (the light run failed the same way in the previous run and was skipped, not diagnosed) | budget 150 s; the light skip is removed |

Counts: 6 + 4 + 5 + 1 + 1 = 17.

### What stays unverified

Everything above was run on **Chromium only** (all affected specs and the full suite), plus web unit tests. The macOS and Windows runs are the only evidence for the other engines, and the push of this branch is what produces it. Safari itself is covered by `docs/SAFARI_CHECKLIST.md`, which never blocks a build.

# History: rounds 0 and 1

## Firefox (REOS-150) — 30 failures, 7 causes

| Spec (line) | Failures | Error | Likely cause |
|---|---|---|---|
| `calendar.spec.ts` (all 9 tests, light and dark) | 18 | `browser.newContext: Unknown permission: clipboard-read` | The spec grants `clipboard-read`/`clipboard-write` through `test.use({permissions})`; Firefox has no such permissions in Playwright, so the context is never created. **Everything else in these 18 tests is untested on Firefox** |
| `audit.spec.ts:30` (light, dark) | 2 | `browserContext.grantPermissions: Unknown permission: clipboard-read` | Same. The test also reads `navigator.clipboard.readText()`, which needs another way to check the copy |
| `comms.spec.ts:76` | 1 | `browserContext.grantPermissions: Unknown permission: clipboard-read` | Same |
| `a11y-screens.spec.ts:213` ("Dark" and "Light" choice from the keyboard) | 2 | `Tab never reached /^Dark$/ in 80 presses` (and `/^Light$/`) | Reproduces alone. The keyboard walk reaches `div.os-sidebar-top` as a tab stop (Firefox makes scrollable containers focusable), which the Chromium run does not; the account panel's button is not reached in 80 presses. Not diagnosed further |
| `a11y-screens.spec.ts:111` (overview; light, dark) and `:153` (train plan; light, dark) | 4 | `overview (light) tab order: focus is cycling among 1 elements (keyboard trap?)` — expected > 3, received 1 | Reproduces alone. After about 60 stops focus sits on one element and Tab does not leave it. Probably the same Firefox focus behaviour as above (scroll container or an element that keeps focus); not isolated |
| `qa-142.spec.ts:210` (light) | 1 | `Test timeout of 600000ms exceeded` | **Slow, not wrong**: alone it passes in 1.7 minutes; in the full run it exceeded its 10-minute budget. Firefox is slow with the 16 screens × error and slow-API states; no product defect seen |
| `redesign-qa.spec.ts:294` | 1 | `clock times with no UTC or zone label nearby` — received `Orchestration: "0:27:16"` | **Did not reproduce alone (passes).** Likely a timing-dependent countdown shown without its UTC label in the full run's state; may also fail on Chromium given the same state |
| `releases.spec.ts:119` | 1 | `Test timeout of 60000ms exceeded` | **Did not reproduce alone (passes in 4.9 s).** Likely order- or load-dependent |

Counts: 18 + 2 + 1 + 2 + 4 + 1 + 1 + 1 = 30.

## WebKit (REOS-152) — 22 failures, 4 causes

| Spec (line) | Failures | Error | Likely cause |
|---|---|---|---|
| `calendar.spec.ts` (all 9 tests, light and dark) | 18 | `browserContext.newPage: Unknown permission: clipboard-write` | WebKit rejects the clipboard permissions the spec grants. **Everything else in these tests is untested on WebKit** |
| `audit.spec.ts:30` (light, dark) | 2 | `browserContext.grantPermissions: Unknown permission: clipboard-write` | Same |
| `comms.spec.ts:76` | 1 | `browserContext.grantPermissions: Unknown permission: clipboard-write` | Same |
| `redesign-qa.spec.ts:212` ("API failure shows an error state with Retry on every screen") | 1 | `FAIL  Analytics: loading state shown; error shown, Retry no: Your workspaces could not be loaded Request failed (500)` (the other 15 screens pass) | The Analytics error state has no Retry button in this run. Not seen on Chromium or Firefox. Possibly WebKit-specific rendering or request timing of the workspaces call; needs a look at the Analytics error path in WebKit |

Counts: 18 + 2 + 1 + 1 = 22.

## REOS-150 (Firefox) and the shared clipboard fix: before and after

Full Firefox run on 2026-11-27 against a fresh host (demo seed, one worker), Playwright 1.63, `E2E_CROSS_BROWSER=1 npx playwright test --project=firefox`: **before 244 passed, 1 skipped, 30 failed (all skipped by key); after 275 passed, 0 skipped, 0 failed (42.2 min).** Every `REOS-150` skip is gone. WebKit could not be run in this container (missing host libraries); the clipboard fix is engine-independent and the WebKit clipboard skips are removed too, so REOS-152's first macOS run is its evidence.

| Cause | Verdict | Fix |
|---|---|---|
| Clipboard permissions (21 per engine: `calendar` 18, `audit` 2, `comms` 1) | Test setup | `captureClipboard` / `copiedText` in `specs/support.ts`: grant permissions only on Chromium/Edge and read the real clipboard there; elsewhere record what the page passed to `navigator.clipboard.writeText` / `write`. Firefox and WebKit skips removed from all three specs |
| `div.os-sidebar-top` a Tab stop | **Product** | `tabIndex={-1}` on the scroll container (UI.md, Tab order across browsers) |
| Tab never reached "Dark" / "Light" | **Product** | The account panel came *before* its trigger in the DOM, so it was a whole page of Tab stops behind the card (reachable only by wrapping round in Chromium). It now follows the card; CSS still places it above |
| "Focus cycling among 1 element" (overview, train plan) | Test, not a trap | Headless Firefox does not wrap or leave the page after the last control (Tab does nothing), and a date input is four stops on one element. The walk now tells the end of the order from a trap with Shift+Tab (a real trap still fails), and each walk starts from the top. The keyboard tour's Sync and Inbox steps also start from the top |
| `redesign-qa.spec.ts:294` unlabelled `0:27:16` | **Product** (data-state dependent, so it can also fail on Chromium) | "To rollback deadline" showed only "Under 30 minutes" or "Passed", dropping the deadline's UTC time, so the countdown had no zone label. It now always carries "Deadline HH:MM UTC" (unit test). Found by reading the code; I did not reproduce the exact 27-minute state |
| `qa-142.spec.ts:210` timeout | Slow, not wrong | Passes alone in 1.7 min per theme and passed in the full run (1.8 min); no product defect. The file's 10-minute budget (`test.setTimeout(600_000)`) was kept: it is 5x the measured time. The first full run's timeout was not reproduced |
| `releases.spec.ts:119` timeout | Not reproduced | Passes alone (4.6 s) and in the full run. Skip removed; no cause found, so if it recurs treat it as open |

## Edge (REOS-151) — not tested here

## Edge (REOS-151) — 275 passed, 0 failed

`cross-browser (msedge on windows-latest)`, run 45911834177 (branch `reos-xb-webkit-edge`, 2026-11-26/27, Edge on the Windows runner, Playwright `channel: 'msedge'`): **275 passed, 0 failed, 0 skipped (30.7 min)**. No Edge-only skip exists in any spec, so every spec ran, clipboard ones included (Edge is Chromium and takes the clipboard permissions). Nothing to fix and nothing skipped with `REOS-151`. The Windows log shows a `ConnectionAbortedError [WinError 10053]` from `start.py`'s health endpoint at the end of the run (the harness closing a polling connection at shutdown); no test was affected.

## Safari evidence: macOS WebKit (REOS-152) — 238 passed, 16 failed, 21 skipped

Same run, `cross-browser (webkit on macos-latest)` (Playwright's WebKit build on Apple silicon; closer to Safari than the Linux build, but still not Safari itself). The 21 skips are the clipboard skips (owned by `reos-xb-firefox`). The 16 failures, three causes:

| Spec (line) | Failures | Cause | Status |
|---|---|---|---|
| `train-close:29`, `deployments:185`, `gallery:69`, `orchestration:139`, `redesign-qa:341`, `synchealth:30` (light, dark) | 7 | After Escape the button that opened the dialog or drawer is not focused (`toBeFocused`, received `inactive`). **Product defect**: Safari does not focus a button when it is clicked, so `document.activeElement` was `<body>` when the dialog opened and focus could not be given back | **Fixed** with `focusOpener()` in `focus.ts` (falls back to the control last pressed with a pointer), used by `ConfirmDialog`, `useRestoreFocus`, `InspectorFrame` and `StepDrawer`. `safari-focus.spec.ts` emulates Safari's click on every engine; it fails without the fix and passes with it. **Not yet re-run on macOS** (the temporary trigger is reverted), so the nightly run is the proof |
| `analytics:179`, `gallery:33`, `importexport:129` (light, dark) | 4 | The spec walks by Tab to buttons and links. Safari on macOS does not Tab to them unless "Press Tab to highlight each item" is on (Option+Tab otherwise). Not a product defect | Skipped on macOS WebKit with `REOS-152`; keyboard access in Safari is **untested** by these specs |
| `a11y-screens:111` (light, dark) and `:215` (Dark, Light choice) | 4 | Same Tab behaviour (`Tab never reached /^Overview$/ in 80 presses`, `/account and appearance/`) | **Not touched**: `a11y-screens.spec.ts` belongs to `reos-xb-firefox`. Until it skips or adapts them the macOS WebKit job stays red on these 4 |
| `deployments:61` (light only) | 1 | `locator.fill` on the filter search box timed out at 60 s; the dark run and Edge pass; Linux WebKit passed it | Skipped on macOS WebKit, light only, with `REOS-152`. **Not diagnosed** (trace is in artifact `playwright-webkit`, run 45911834177); may be a one-off |

The Linux-WebKit finding `redesign-qa.spec.ts:212` (Analytics error state without Retry) was fixed earlier on this branch: the scope notice "Your workspaces could not be loaded" had no Retry, and the check passed or failed on whether the main error state (which has one) had rendered yet. It now has Retry, the skip is gone, and the spec passes on Linux WebKit (12 passed, 1 existing data skip) and on macOS (no longer in the failure list).

## What is common to REOS-150 and REOS-152

The 21 clipboard failures per engine are one cause with one fix, the same for both stories: grant the clipboard permissions only when `browserName` is Chromium or Edge, and verify the copy another way on the other engines (for example from what the page puts in the DOM; this has not been tried here). Doing it once removes 21 skips in each engine and un-masks the rest of those tests.

## Not covered

Safari itself (macOS WebKit differs from the Linux build; the macOS `cross-browser` job covers it), Firefox on macOS/Windows, mobile engines, and anything the specs do not exercise.
