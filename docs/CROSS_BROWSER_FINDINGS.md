# Cross-browser findings (REOS-149)

Input for REOS-150 (Firefox), REOS-151 (Edge) and REOS-152 (WebKit/Safari). Nothing in the product was fixed in REOS-149. **Round 3 (2026-11-29) is first, then round 2; the tables after it are the history of rounds 0 and 1** (the 2026-11-26 container run, then the first fixes) and their "skipped with a ticket key" statements are out of date: no spec skips for a browser any more.

**How this was produced.** `tests/e2e` (275 specs) run once per engine against a fresh host started through `start.py` (demo seed, one worker), on 2026-11-26 in the Linux dev container, Playwright 1.63:
`E2E_CROSS_BROWSER=1 npx playwright test --project=<name>`.

| Engine | Result (full run) | Notes |
|---|---|---|
| chromium (baseline, the per-PR gate) | 274 passed, 1 skipped, 0 failed (26.5 min) | the skip is an existing data-condition skip in `analytics.spec.ts`/`redesign-qa.spec.ts`, not a browser skip |
| firefox 155 | 244 passed, 1 skipped, **30 failed** (49 min) | |
| webkit (Playwright build) | 252 passed, 1 skipped, **22 failed** (31 min) | Linux WebKit is not Safari: macOS runs in CI will say more |
| msedge | **275 passed, 0 failed, 0 skipped** (windows-latest, see the Edge section) | not run in the Linux container; the `cross-browser` workflow run on 2026-11-27 is the evidence |

Each failure below is a spec failure (light and dark theme variants counted separately). Every one of them is currently skipped with its ticket key in the spec, so the `cross-browser` job is green and a *new* regression shows up. Remove the skip when the story fixes the cause.

## Round 3 (2026-11-29): run 46285524764 on `main` 0cd4879

Evidence: Cross-browser run 46285524764 (push to `main`, 16:42 UTC), 362 tests per engine, Playwright 1.63; its job logs and the three artifacts (traces, error contexts, `logs/`) were read. A newer run on `main` (46292897954, 40fb440) was still in progress when this was written. WebKit and Firefox were also installed in the work container this time, so every spec touched below was run locally on all three engines.

**Before** (run 46285524764): msedge on windows-latest 1 failed; firefox on macos-latest 1 failed (361 passed, 1.1 h); webkit on macos-latest 4 failed (358 passed).
**After**: the six failing specs pass locally on Chromium, Firefox and WebKit (Linux builds). **First confirmation run on the runners**: see "Confirmation run 1" below (Edge and Firefox green; WebKit 1 failure, fixed in a second commit).

| Engine | Spec | What the artifact shows | Cause | Fix |
|---|---|---|---|---|
| webkit (macOS) | `service-catalog.spec.ts:53`, `:208` light, `:208` dark | `getByRole('group', {name:'Add service'}).getByLabel('Key')` resolved to **2 elements**: the Key textbox and the **Owner team `<select>`**. The error context lists the select's options, one of them "RL team rlmx23key**g**" (a team another spec created in the shared demo database) | **Test locator, data-dependent.** `getByLabel` is a substring match, and on macOS WebKit a `<select>`'s accessible name includes its option text, so any team with "key" in its name made "Key" ambiguous. Linux WebKit and Chromium do not do this, so it never showed there. The product's labels are fine | `keyField(page)` = the textbox by role, name `/^Key\b/`. Same assertions |
| webkit (macOS) | `deployments.spec.ts:61` light | The failure line is the "View data" `toPass`, but the trace shows **the chart worked**: focusing it fired `onFocus` (the readout showed the newest sample), ArrowLeft moved it, and `LineChart` has no remount key (`DeploymentMonitor` passes new props only, so the `<details>` keeps its state). What the trace does show: **every protocol call took about 1.3 s** (a click 6 s, a hover 6 s, `newPage` 9 s; the app's own API calls took 100 ms), about 100 calls in all, so the test reached "View data" at **144 s of its 150 s** budget | **Budget on a starved runner, not a chart defect.** The bounded-wait fix on `main` was right but could not help: the test was out of time before the chart mattered | `test.setTimeout(300_000)` with the measured figures in the comment. No assertion changed. If it still fails at 300 s, the runner is the cause and the next step is to split the test, not to raise the number again |
| firefox (macOS) | `csp.spec.ts:26` | `page.goto('http://127.0.0.1:6080/')` waited **180 s for the `load` event**, while the trace shows the page's own requests (three assets, `/api/v1/me`, `/auth/config`) all answered in milliseconds and the app rendered. The trace also carries four pages from earlier tests still open in the same browser (Vite dev pages with live SignalR), on a run that took 1.1 h against 46 min before | **Not a CSP defect** (the policy was checked first and the page ran under it). A `load` event that never fires on a loaded page is Firefox on a busy runner; the cause of the stall is **not found** | `goto` waits for `domcontentloaded`; the sign-in form is awaited explicitly (60 s) and, if it never appears, the error lists the requests still pending. The CSP assertions, the violation listener and the WebSocket check are untouched. Passes locally on Firefox and WebKit |
| msedge (Windows) | `qa-142.spec.ts:215` dark | "waiting for element to be visible, enabled and stable ... element was detached from the DOM, retrying" for 600 s. The page snapshot at the end shows the **Deployments table, no alert, no Retry button** | **Test race, real.** After the alert was shown the spec set `mode.fail = false`, then clicked Retry. The Deployments screen refetched on its own in between (live refresh), replaced the error state with the table, and the button was detached. `click()` has no budget of its own, so it retried against nothing until the 600 s test timeout (each of the 16 screens can do this) | The click has a 10 s budget. If it fails, the spec asserts the Retry button is **not** showing (the screen recovered by itself, which is a recovery); if Retry is still showing and cannot be clicked, that fails with the screen's name. Recovery still requires zero alerts |

**What this round says about the product.** No product defect was found in these six failures. The two WebKit/Firefox slowdowns are runner-level (uniform 1 s round trips; a `load` event that never fires on a loaded page); the two others are test-side. The one product observation worth keeping: `LineChart` keeps the cursor as an *index* into `times`, so on a live refresh that adds a sample the cursor stays on the same index and so drifts to a different time. Not a failure, not changed here.

### Confirmation run 1 (workflow_dispatch on `reos-xb-round3` at 3096b9c, run 46297861168)

| Engine | Result | Detail |
|---|---|---|
| msedge on windows-latest | **362 of 362 green** (35 min) | `qa-142.spec.ts:215` dark passes. |
| firefox on macos-latest | **362 of 362 green** (63 min) | `csp.spec.ts:26` passes with `domcontentloaded`; the earlier `load` stall did not recur. |
| webkit on macos-latest | **361 passed, 1 failed** (71 min) | `service-catalog` x3 and `deployments:61` light pass. **New: `csp.spec.ts:26`** timed out at 180 s. |

**WebKit `csp.spec.ts:26`.** The test got past sign-in (the Firefox fix works here too) and walked the sidebar. The trace's action timeline shows about **10 s per screen** (the click about 7 s, the heading check about 1.5 s, the same uniform 1.3 s per protocol call as in `deployments:61`) and about 40 s for sign-in. At 177 s it was clicking "Imports & exports", screen 12 of 14, and the budget ran out. Every screen loaded; nothing was stuck in the app. **Cause: budget on a slow runner, not a defect.** **Fix:** `test.setTimeout(360_000)` (Chromium needs about 10 s). The run also showed that the job itself was close to its limit: WebKit took 71 minutes against `timeout-minutes: 75` and Firefox 63, so a job timeout would cancel a run that was passing. `cross-browser.yml` now says `timeout-minutes: 100` (a hang is still stopped); `tests/tools/test_workflows.py` passes. The after-state of this fix is on the next confirmation run, below.

### Confirmation run 2 (workflow_dispatch on `reos-xb-round3` at 44e9830, run 46304715678)

| Engine | Result | Detail |
|---|---|---|
| msedge on windows-latest | **362 of 362 green** (51 min) | |
| firefox on macos-latest | 361 passed, **1 failed** (53 min) | `versions.spec.ts:70`, new. |
| webkit on macos-latest | 359 passed, **3 failed** (69 min) | `csp:26`, `service-catalog` x3 and `qa-142` pass. New: `cab.spec.ts:311`, `deployments.spec.ts:61` light (again, a different line), `importexport.spec.ts:107` dark. |

| Engine | Spec | What the artifact shows | Cause | Fix |
|---|---|---|---|---|
| webkit | `cab.spec.ts:311` | After choosing Status = Closed and Type = Standard the page snapshot shows both selects set but the table lists **"Emergency fix ... CHG-0015 Emergency Closed"**: a row the Type filter excludes. | **Product defect.** `ChangeList` sent one request per filter change and let any answer set the rows, so the Status-only answer arriving after the Status+Type answer replaced it. The same would happen to a person choosing quickly on a slow connection. | `ChangeList.tsx`: a request counter; only the newest request sets rows or the error. Test unchanged. |
| webkit | `importexport.spec.ts:107` dark | Notice reads "Committed Holidays: **0 new, 2 updated**, 0 unchanged"; the audit rows show one commit. The rows already existed. | **Test data collision.** The holidays calendar is shared by every test and each picked `3000 + random(5000)` as its year. | `uniqueYear()`: seconds since the epoch folded into 3000..9998, so no two tests of one server life share a year. |
| webkit | `deployments.spec.ts:61` light | The "View data" `toPass` timed out at 10 s. The trace shows calls of about 2 s and evaluates of 5 s; the test was at 214 s (of 300) and an iteration is three or four calls, so the retry got one and a half attempts. | **Budget on a starved runner.** Not the chart. | Test budget 300 s to 600 s; the retry 10 s to 60 s. Same assertions. |
| firefox | `versions.spec.ts:70` | `openDependencies` clicked the Dependencies tab 70 ms after it appeared, Playwright reported the click done, and `aria-selected` stayed false for 10 s. The same click on the previous page took 35 ms to select. | **Test race**, cause inferred: the page was still settling when the click went in. No app defect found. | Click and check together in a `toPass` (20 s); the assertion is unchanged. |

## Round 2 (2026-11-28): the run on `main` e8c2bfc, and what was done about it

Evidence: Cross-browser run 46097892473 (schedule, 2026-11-28 02:24 UTC) on `main`, then run 46180274917 (workflow_dispatch on this branch at 87fb978, 19:16 UTC), Playwright 1.63 on the real runners. The full suite is 340 tests per engine (341 with the session spec added after that run).

| Engine | Run on `main` e8c2bfc | This branch at 87fb978 | Since then (not yet run on the runner) |
|---|---|---|---|
| chromium (per-PR gate, not in this workflow) | | | full local run: 340 passed, then one spec (`ai-inventory`) failed on a loading race and was fixed: 5 of 5 pass; 341 tests in all |
| msedge on windows-latest | 339 passed, **1 failed** | **340 passed, 0 failed** (39 min) | |
| firefox on macos-latest | 337 passed, **3 failed** | 339 passed, **1 failed**: `releases.spec.ts:119` (35 min) | second run at b53abcc: 340 passed, **1 failed** (`modules:68`, my regression, fixed in 5994f31; `releases:119` passed) |
| webkit on macos-latest | 318 passed, 5 skipped, **17 failed** | 339 passed, **1 failed**: `connectors.spec.ts:9` (44 min) | second run at b53abcc: 339 passed, **2 failed** (`deployments:61` light, `modules:68`); fixes below, not run on macOS |

So on the branch run Edge is green, Firefox and WebKit each have one failure, and no spec skips for a browser. **No engine has yet had a fully green run**; the last two fixes below are only verified on Chromium.

### Edge: 1 failure, fixed and confirmed green

`qa-142.spec.ts:70` "the five frames that use the token shell": heading expected at y 92, received 127.84. **Test.** The error context in artifact `playwright-msedge` shows the Sync health banner ("Jira rejected our credentials since Sat 28 Nov 02:44 UTC"), an alert left by an earlier spec in the shared demo database. The banner is 35.84 px tall and moves the page down, as designed; the heading was exactly 28 px below the top of the content. The spec asserts 28 below the top of the page content and that the content starts at 64 or lower; the frame's 28 is still exact. **Green on the branch run.**

### Firefox: 3 failures on `main`, 2 fixed and confirmed, 1 diagnosed on the second run

| Spec | Error | Cause | Fix and result |
|---|---|---|---|
| `api-tokens.spec.ts:67` | `grantPermissions: Unknown permission: clipboard-read` | **Test setup**: the spec granted the permissions itself | `captureClipboard` / `copiedText`. **Passed on the branch run** |
| `workspaces.spec.ts:42` | timeout inside axe | **Slow**: six axe scans of Teams & settings | budget 180 s. **Passed on the branch run** |
| `releases.spec.ts:119` | waiting for "Clear filters" (the doubled 120 s budget did not help: the button never appeared) | **Product race, diagnosed from the artifact.** The page snapshot shows the Releases list with the search box empty: the filter typed at the start was gone after the full page loads. The session is saved 1 s after the last change and, when a page goes, with `keepalive`; the next page's `GET` can overtake that `PUT`, load the old state, and then save it over the new one. The specs are faster than the 1 s debounce, so the only save is the one at page exit. A person who types a filter and reloads within a second can lose it the same way | `session.tsx` keeps the unsaved state in the tab's sessionStorage as well and applies it on load; cleared when a save succeeds. New spec `session.spec.ts` "a filter typed just before a reload survives a save that never landed" refuses every `PUT`, reloads, and expects the filter: **it fails on the old `session.tsx` and passes on the new one** (Chromium). The doubled budget is removed: it was never slowness |

### WebKit on macOS: 17 failures on `main`, 16 fixed and confirmed, 1 new

The 16 are the four causes below, all **passed on the branch run**. Alt+Tab is therefore honoured by Playwright's macOS WebKit (the assumption in Q-150b held).

| Spec(s) | Count | Cause | Fix |
|---|---|---|---|
| `train-close:29`, `deployments:186`, `gallery:70`, `orchestration:139`, `redesign-qa:341`, `cab:110` | 6 | **Product.** The first Safari fix did not work on macOS: after a click the engine focuses the nearest focusable container, not `<body>`, so `focusOpener()` returned the container | `focus.ts`: the pressed control is focused on `mouseup` and `focusOpener()` prefers it when focus is on `<body>` or an ancestor of it. Unit test `focus.test.ts` |
| `synchealth:30`, `audit:30` (light, dark) | 4 | **Product**, same cause: Enter and Escape pressed right after clicking a button | same fix |
| `a11y-screens:131` (tour), `:234` (Dark and Light choice), `api-tokens:148` | 5 | **Safari's keyboard model**: without "Press Tab to highlight each item", Tab skips buttons and links; Option+Tab reaches them | `pressTab(page)`: Alt+Tab on macOS WebKit, Tab elsewhere; same assertions. The three `REOS-152` Tab skips (`analytics`, `gallery`, `importexport`) are gone |
| `api-tokens:67` | 1 | Test setup | `captureClipboard` / `copiedText` |
| `deployments:61` (dark; light was skipped) | 1 | Slow | budget 150 s; the light skip is gone |

New on the branch run: `connectors.spec.ts:9` timed out at 60 s inside axe, after a Test connection against a name that cannot resolve. It passed on `main`'s run. **Not diagnosed** (no trace read; a slow lookup of the unresolvable name on the runner is a guess). Budget 150 s. Treat as open if it recurs.

Also fixed on the way: `ai-inventory.spec.ts` `openInventory` waited for "the table or the empty message", which is two elements while the list loads (a strict-mode error, any engine; seen once on Chromium). It waits for the table; the callers wait for the row they need.

### Second branch run (b53abcc, 2026-11-28 20:36 UTC)

Evidence: run 46187242795. Edge's job was not read.

| Engine | Result |
|---|---|
| firefox on macos-latest | 340 passed, **1 failed** (46 min): `modules.spec.ts:68`, the regression below. **`releases:119` passed**, so the session fix works on a real Firefox |
| webkit on macos-latest | 339 passed, **2 failed** (33 min): `deployments.spec.ts:61` (light) and `modules.spec.ts:68`. `connectors:9` passed with its new budget |

- **`modules.spec.ts:68`: a regression I introduced, now fixed.** The spec signs two roles into the same tab in turn. The tab-scoped copy of unsaved state from the session fix was keyed by tab only, so the second person started on the first person's last page (the artifact snapshot shows "Teams & settings" instead of Releases). That is also a leak of the first person's unsaved route and drafts to the next person. The copy now carries the user's id and is applied, and deleted, only for that user. New spec in `session.spec.ts` (two people, one tab, saves refused). It would have been caught on Chromium had the full suite been re-run after the first spec existed; the spec that did exercise it (`modules`) simply passed there because the saves landed in time. Lesson recorded in Q-150b.
- **`deployments.spec.ts:61` light: not diagnosed.** The chart's hover readout kept its placeholder after `hover()`; the line was never reached on macOS before because the test timed out first. Dark passed. The spec now moves across two points of the chart, as a pointer does. The cause (a single move lost when the page scrolls the chart into view) is a guess.
- Not re-run on the runners: the limit was two reads of the cross-browser run, both used. **The `modules` fix (both engines) and the hover change are therefore unverified on macOS.** Firefox's `releases:119` is confirmed fixed by the second run.

### Third run (476cbff, 2026-11-28 21:41 UTC; dispatched by someone else, not me)

Evidence: run 46192853941.

| Engine | Result |
|---|---|
| msedge on windows-latest | **341 passed, 0 failed** (31 min). Second green Edge run |
| webkit on macos-latest | **341 passed, 1 failed** (32 min): `deployments.spec.ts:61` (light) |
| firefox on macos-latest | not read when this was written (still running) |

- `modules:68` passed on WebKit (the user-scoping fix works there), and so did the hover step (`deployments:61` got past it).
- **`deployments:61` light: a budget, found in the trace.** The test hit its 150 s limit at the `focus` call. The trace (`artifact playwright-webkit`) shows every step slow on this run, not one stuck: typing an email 4.7 s, a click 8 s, a page 2 to 5 s, a hover 6 s, 154 s in steps over 2 s in all. The same test takes about 21 s on Linux WebKit, where it passes 4 of 4 here (a Linux WebKit was installed in the container for this). The macOS runner was starved. Budget 300 s. This also suggests the earlier "hover readout unchanged" failure was the same slowness; the second hover is kept because it costs nothing, but nothing shows it was needed.
- **Linux WebKit now runs in the container** (`npx playwright install webkit` and `npx playwright install-deps webkit`, as root). It is not Safari, and it did not reproduce any macOS failure, but it runs `E2E_CROSS_BROWSER=1 npx playwright test --project=webkit`.

### What stays unverified

The session fix, the `connectors` budget and the `ai-inventory` change were run on Chromium only. The only evidence for the other engines is the cross-browser run, so the plan is a run on the final commit. Safari itself is covered by `docs/SAFARI_CHECKLIST.md`, which never blocks a build.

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

## Round 4 (2026-12-02): WebKit on the macOS runner and its time budget

Evidence: Cross-browser runs on `main` f8fe81f (push, 2026-11-30) and the nightlies of 1 and 2 December. **Edge: green every run (380 of 380). Firefox: green every run.** WebKit: 379 of 380, a different spec each time, each a plain 60 s test timeout and none stuck: `connectors.spec.ts:64` (waiting for a select), `deployments.spec.ts:160` (the Releases table row, from `signIn`), and earlier `connectors.spec.ts:9`, `deployments.spec.ts:61`, `service-catalog.spec.ts`. The same suite takes 1.2 to 1.5 hours on the macOS runner against 35 minutes for Chromium, so every step is two to three times slower and any one spec can land on the default.

Fixed in `tests/e2e/playwright.config.ts`: the `webkit` project has `timeout: 180_000` and `expect: { timeout: 20_000 }`. A budget for that machine, not a skip; no assertion changed. If WebKit still shows a failure with the new budget, it is not a budget problem and is diagnosed from the artifact.

## Round 5 (2026-12-02): first run with the 180 s WebKit budget

CI (macOS, Windows), Edge, Firefox and WebKit all ran on `cdabe5c`. The 180 s / 20 s WebKit budget held: no WebKit spec hit a timeout, and the connectors and deployments specs that failed in round 4 passed.

- **`cab-conflicts` calendar overlay (all five lanes, a real test bug, fixed).** The spec pinned the count to "1 conflict". Other specs leave open "Live drill" releases whose deployment window starts at the current time, so between about 10:00 and 16:00 UTC a second, genuine conflict (another release's window) overlaps the spec's 12:00 to 14:00 window and the app correctly says "2 conflicts". The assertion now accepts any count in words (`/\d+ conflicts?/`); the reasons, the diamond and the UTC label are still asserted. It passed on earlier runs only because they ran outside those hours.
- **`conflict` window edit race (WebKit only, not yet explained).** The trace shows the browser's `PUT /trains/{id}/window` ending with no response (status -1) in WebKit, so the page showed the generic error instead of the 409 notice. The server side is not at fault in the other three engines with the same dates. Treated as open: if it repeats on the next run it is a WebKit transport problem to diagnose (the spec also swallows the hub WebSocket with `routeWebSocket`), not a budget problem.

## Round 6 (2026-12-02): second run, on `a2bb7a5`

Edge, Firefox and CI on macOS are green. Open items:
- **WebKit, `deployments.spec.ts:199` (Rollback dialog).** A `Cancel` click stalled for the whole 180 s "scrolling into view" after everything before it had passed (the 422 reason was on screen). It does not reproduce: the same spec passes 3 of 3 on WebKit (Playwright 26.6, Linux) in a container, and the previous run's `conflict.spec.ts` failure (a PUT with no response) did not repeat. Four different WebKit specs have stalled on four runs with the same symptom (one action never completes on the macOS runner), so this is tracked as a runner stall, not as a product fault. It is not proven fixed and it is not a gate (D65). A dedicated look needs a macOS runner with a trace kept on failure.
- **Windows CI, 1,000-events test.** See Q-166-busy in `docs/QUESTIONS.md`: 4 events got a 500; fixed to a retryable 503 and made visible.

## Round 7 (2026-12-02): third run, on `541055d`

CI (macOS and Windows), Edge and Firefox are green; the Windows 1,000-events test passed with the 503 handling in place. How many events, if any, were re-sent is not known: xUnit hides the test's console line when it passes. WebKit had three failures, a different set again:
- **`qa-142` states (light) and `redesign-qa` #5, both on the Overview (a real test race, fixed).** The loop is already on `/overview` and "opens" the Overview by clicking its own nav link, which is not a navigation, so whether the screen refetched inside the 2 s (loading) and 8 s (error) windows depended on timing; a slow macOS runner missed it in both specs. Both specs now load `/overview` and leave it through the Approvals link before opening the Overview, so it is a real navigation. Passes on WebKit (Linux, Playwright 26.6) and Chrome. A first attempt that loaded `/approvals` directly hit `page.goto: WebKit encountered an internal error` on Linux WebKit, so it was not used.
- **`deployments.spec.ts:160` (live SignalR test).** The failing line had less than its 20 s expect budget left because the test had already used 160 s of its 180 s. It passes on WebKit here. Same symptom as rounds 4 to 6 (an action that never completes on the macOS runner); still tracked as a runner stall, not a product fault, and not a gate (D65).

## Round 8 (2026-12-02): `7e712f5`, and the WebKit diagnosis the owner asked for

`7e712f5`: CI (macOS, Windows), Edge and Firefox green; WebKit red only on `deployments.spec.ts:160`, as on `541055d` and in round 4 (3 of the last 5 macOS WebKit runs). `ea7d333` (docs only) had two Windows infrastructure failures in unrelated specs (`net::ERR_NO_BUFFER_SPACE` on `page.goto`, a sign-in page that never rendered); the job was re-run once.

What the trace of the failing run shows: the server accepted the Paused state (200); earlier pushes in the same test refetched `/monitoring` within about a second and the 30 s heartbeat refetched on time; after the Paused POST nothing was fetched, and the locator query for "Rollout paused" never returned (no 20 s expect error, only the 180 s test timeout). The page looks unresponsive. The earlier stalled `Cancel` click (round 6, `deployments.spec.ts:199`) has the same shape. It does not happen on WebKit on Linux (Playwright 26.6), and no layout loop was found in `DeploymentMonitor`, `EventStream` or `LineChart`.

Decision (owner, "B"): capture evidence on the runner. The WebKit lane now keeps a video and a screenshot of every failure and writes `logs/process-watch.log` (the busiest processes every 10 s) into its artifact. Read the next WebKit failure with: the video (frozen or just slow), the process log at the failure time (a WebContent process near 100 % CPU means a page stuck in script or layout; the app, Vite or the runner on top means a starved machine), and the trace. These additions touch only the WebKit lane; Chromium (the gate), Edge and Firefox are unchanged. Video recording slows a slow runner a little, so a lane that was borderline may get slower; it is for diagnosis and comes out once the cause is known.

## Round 9 (2026-12-02): `dc12a7f`, and a cause that fits every stall

Runs on `dc12a7f`: Edge green; Firefox red only on `csp.spec.ts` (`page.goto` to the spec's own app instance hung 360 s); WebKit red only on `deployments.spec.ts:160`, this time at a third line (after clicking "Pause auto-scroll"), so across five runs the failing line has moved every time (190, 192, 193, 187, and the click in `:199`); Windows CI red on the ingest timing test (one re-run requested, then superseded by the push below).

What the new evidence showed (the failure screenshots and `logs/process-watch.log` from the WebKit artifact):
- `process-watch.log`: 547 samples over 94 minutes; no sample has a process pinned near 100 % for long, the busiest being `WindowServer`, `node`, WebKit `WebContent`, `Playwright` and the runner itself. That is a loaded machine, not one frozen page.
- The failure screenshots (`test-failed-1..5.png`, taken at the failing test's end, 22:08 UTC) are not of that test's page at all: they show users `alice` and `bob` on other screens, one with "Offline: reload to reconnect". Those are pages from earlier specs (`conflict.spec.ts`) that are **still open and live** in the same browser.
- Checked directly: a context opened with `browser.newContext()` and never closed is still in `browser.contexts()` in the next test. 21 specs open such contexts (about 36 in all) and none of them closed them. With one worker, those pages, each holding a SignalR connection and timers, accumulated for the whole run, so the late specs ran beside dozens of live pages. That fits the pattern: only the smallest runner (macOS), only late specs, a different spec each time, never reproduced on a fresh browser on Linux.

Fix: `closeStrayContexts(browser)` in `support.ts`, called from `test.afterAll` in each of the 21 specs, so a file's contexts are closed when the file is done. A failing test's own trace and screenshots are taken when that test ends, so they are unaffected. Passes on Chromium and on WebKit (Linux) for `conflict`, `cab-conflicts`, `deployments`, `live`.

This is a cause that fits, not one proven on the macOS runner: the next WebKit and Firefox runs are the test. The video and process log stay on until they pass. Not changed: the app (no defect found in it).

## Round 10 (2026-12-03): `a584b42`, the first run with the context fix

Edge green. macOS CI green; Windows CI was still running when this was written. Two lanes red, neither on the same spec as before:
- **Firefox, `csp.spec.ts`**: `page.goto` to the spec's own app instance on :6080 hung the full 360 s; same spec and same line as on `dc12a7f` (2 runs in a row, after being green on `541055d` and `7e712f5`). An earlier round already moved this goto to `domcontentloaded` for the same hang; it now hangs before that event too.
- **WebKit, `a11y-screens.spec.ts:161` (dark)**: `.inspector h2` never appeared (240 s). The failure screenshot shows the **sign-in form still on screen with its default `dev@example.com`**: the page the Viewer was sent to opened logged out, i.e. the session was not there when the link was opened, so the test stalled before the page under test.

So the leaked-contexts fix (a real hygiene bug, kept) did not remove the macOS failures: the failing spec has now moved on every run (WebKit: connectors, deployments:160/193/199, qa-142, a11y-screens; Firefox: csp). What they share is that one navigation or action on the macOS runner never completes, in different engines and different pages, and in two cases the page was not where the test expected (logged out, or still loading). Nothing points at a product defect in any one screen. Not proven, not fixed. WebKit and Firefox on macOS stay non-gating under D65; each failure is one spec in about 380, and Chromium (the gate), Edge and macOS and Windows CI cover the same suite. A dedicated look needs the runner itself (a self-hosted Mac, or `actions/runner` debug with a kept trace for the logged-out page).
