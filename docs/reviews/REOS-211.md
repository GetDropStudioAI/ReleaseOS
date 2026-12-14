# REOS-211: stale CAB list on WebKit, and runner budgets

## Findings
- The race named in the story (older Status-only answer arriving after the Status+Type answer, `cab.spec.ts:311`) is **already fixed on `main`**: `ChangeList.tsx` carries a request counter (merged with REOS-182/213). What was missing was a test: the counter lived inside a component and node `--test` has no DOM.
- Budgets named in the story are **already raised on `main`**: `csp.spec.ts` 360 s, `deployments.spec.ts` 600 s with a 60 s `toPass`, `cross-browser.yml` job timeout 100 min. `importexport` year collision and `versions` tab click are also in the findings doc as fixed. No new evidence in this container shows them too low, so **no budget was changed**.
- WebKit is not installed here (only Chromium under `/opt/pw-browsers`, and `playwright install` was off limits), so the race was **not reproduced in a browser**; it is proven with a unit test that makes the first request answer last.
- Same pattern checked in `MeetingList.tsx`: it has no filter, so one in-flight request at a time per mount; left alone.

## Changed
- `cab/cabLogic.ts`: `latestOnly()` (pure helper: `begin()` returns a test that is true only for the newest request).
- `cab/ChangeList.tsx`: uses it, behaviour unchanged.
- `tests-unit/cab.test.ts`: out-of-order test.

## Built to ... say if wrong
- Built to keep the fix on `main` rather than redo it, and to move the counter into a testable helper. Say if you wanted the budgets raised further without new runner evidence (I did not).
- The next macOS WebKit run is the only proof the story's spec is green; it was not run here.
