---
name: start-sprint
description: Run the active REOS sprint end to end, from the Jira sprint to every story merged, regressed and pushed on main and Team. The ordered runbook: probe and claim, classify the stories, fan out one remote session per independent story (two schema sessions at most), merge serially, regenerate migrations once, run tools/regress.sh, push main and Team together only when green, move tickets, update the docs, exit checks. Use when the owner says to start, run or finish the sprint. When the exit checks pass it also closes the sprint and starts the next one (owner's standing instruction, 2026-12-03).
---

# /start-sprint: the ReleaseOS sprint runbook

Adapted from the AMORTIS runbook (`GetDropStudioAI/AMORTIS`, `.claude/skills/start-sprint`). The shape is the same: ordered phases, nothing routine waits for a human, hard rules built into the phases, two signals end the run. The mechanics are this project's: Jira project **REOS**, branches **`main` and `Team` kept identical**, parallel remote sessions (CLAUDE.md "Open multiple machines"), one regression script.

**Never hardcode a sprint number.** Work whatever sprint is Active in Jira (`project = REOS AND sprint in openSprints()`). Closing the sprint and starting the next one is automatic (owner's standing instruction, 2026-12-03: "close the sprint and start the next one. This should be automatic"). It happens only in Phase 8, after the Phase 7 checks pass, never earlier.

**Jira constants:** cloudId `2fad1be8-84ec-43f0-9825-de7364859195`, board 34. Transition ids: `To Do 11 · Ready 21 · In Progress 31 · In Review 41 · Done 51`. The owner has said transitions never need permission. Stories move **In Progress when work starts, In Review when merged and regressed**, and **Done only on the owner's sign-off** (or a blanket approval they have given in words for that batch).

**Two signals end the run:** `<<<RELEASEOS_SPRINT_DONE>>>` (Phase 7 passes) or `<<<RELEASEOS_SPRINT_STALLED: one-line reason>>>` (a technical error you cannot resolve after genuinely trying). Nothing else stops the loop. A business or product question goes into `docs/QUESTIONS.md` as "Built to ..., say if wrong" (CLAUDE.md: never pick a default silently) and work continues on what it does not block.

## The owner's standing rule on questions (2026-12-02)

**Never hold a sprint up on a question.** Do not stop to ask the owner which way to go: pick the recommended option, build to it, log it in `docs/QUESTIONS.md` as "Built to ..., say if wrong", and keep going. A story that still cannot finish (a human step, a runner you cannot reach, a proof that needs hardware you lack) is **moved to the next sprint** with a Jira comment saying what is left, not left to block the close. Decisions that are expensive to reverse (spending, deleting data, sending something outward) are the only exception: those still wait, and everything else continues around them.

## Hard rules that apply in every phase

1. **Never push failing tests.** `tools/regress.sh` must print `REGRESSION GREEN` on the exact tree before `main` or `Team` is pushed. No skipping, disabling or quarantining a test to get green; a failing test is a root cause to find, and "flake" is not one (re-run once to confirm a non-reproducing failure, then fix the race in the test or the code).
2. **Push `main` and `Team` together:** `git push origin Team:main Team:Team`. The local branch is `Team`.
3. **Never `git add` a file that still holds conflict markers.** After every merge, `grep -rlE '^(<<<<<<< |>>>>>>> )'` over the tree must be empty before the commit. (This session committed markers once; `tools/regress.sh` now fails fast on them.)
4. **Everything durable lives in the repo.** The scratchpad and tool installs are wiped between turns; the regression script, helpers and docs are in git.
5. Worker sessions verify locally and do not poll CI. They push a branch and a draft PR; they never merge.

## Phase 0: Probe and claim (hard stop if anything fails)

1. `git fetch origin && git status`; you are on `Team`, clean, and `Team` equals `origin/main` (if not, reconcile first: ancestor check both ways, never force-push).
2. **Capability probe:** `dotnet --version` (10.x), `dotnet-ef --version` (10.0.x), `node --version` (22), `python3 --version`, `gh auth status` or the GitHub tools, the Atlassian tools reach the cloudId, `mcp__Claude_Code_Remote__list_sessions` works. A missing tool: install it into a durable place or STALLED with what is missing. Do not "do what you can" build-blind.
3. **Resolve the sprint:** JQL `project = REOS AND sprint in openSprints() ORDER BY rank`; exactly one Active sprint. Read each story's description and acceptance from Jira (the roadmap file `docs/proposals/roadmap-stories.md` is only an index).
4. **Baseline:** run `tools/regress.sh --fast` on the settled tree; a red baseline is the first work item.

## Phase 1: Classify the stories

For each open story record: **kind** (build, human, decision), **schema?** (touches `db/schema.sql`), **depends on** (stories, merges, decisions), **blocked-by-human?**
- **Human and decision stories** (pilot, hands-on trials, owner decisions, Figma by hand, the Safari checklist) are marked and never block the build or the loop. List them for the owner once, in the final report.
- **Carry rule:** a story that cannot start because its dependency is a human decision stays where it is; a story that can be built behind a config key with a provisional default (`docs/DECISIONS.md` open items) is built, not carried.
- **Schema budget:** at most two schema-changing sessions at once. Give each its upgrade number up front (the next free number in `db/upgrades/`, then the next). Stories that need another story's tables wait for it to merge.

## Phase 2: Fan out (one remote session per independent story)

Use `mcp__Claude_Code_Remote__create_session` (`source_revision: main`, `outcome_branch: reos-<topic>`, draft PR, never merge). Every prompt is self-contained: goal, scope, acceptance (tell it to read the Jira story by key and cloudId), the files and docs to read (CLAUDE.md, `docs/DECISIONS.md`, `docs/UI.md`, `docs/QUESTIONS.md`, the neighbouring code), the verification commands, `NEVER push failing tests`, judgement calls to `docs/QUESTIONS.md`, final message = what changed and what is not done.
- **Schema sessions** also get: their upgrade number; keep all `db/schema.sql` edits in delimited blocks (`>>> UPGRADE NNN ... <<<`, separate tables / triggers / indexes blocks); `RAISE(ABORT, ...)` messages are string literals (no `||`: SQLite and Postgres reject expressions); the migration regeneration commands from CLAUDE.md; mark the three re-chain places `CHAIN 1/2/3` in the upgrade script; extend `test_schema.py`, `test_upgrades.py`, `SchemaContractTests`; regenerate fixtures if needed. The coordinator re-chains and regenerates on merge.
- **Front-end stories** also get the UI rule (tokens only, status never colour alone, no checkboxes or toggles, confirmation dialogs, UTC with local time, axe clean light and dark, module off means the screen is absent and the API answers 404).
- Move each story **To In Progress (31)** the moment its session starts.
- Start every collision-safe story at once; a held story never idles the rest.

## Phase 3: Merge train (the coordinator, serial)

**Check the sessions every cycle** (`list_sessions` with `children: true`, and `git fetch` + `git log origin/main..origin/<branch>`): a finished session is merged now, not when someone asks.
1. Order: no-schema branches first, then schema branches one at a time, lowest upgrade number first.
2. `git merge --no-edit origin/<branch>`. Resolve conflicts by understanding both sides:
   - Docs (`QUESTIONS.md`, `RUNBOOK_OPERATIONS.md`): keep both sides; fix any chain text.
   - Single-line unions (`route.ts`, `nav.ts`, `App.tsx` view lists, role matrices, count asserts): combine by hand; counts are the sum of both sides.
   - **`db/schema.sql` on a schema merge:** take ours, splice the incoming `>>> UPGRADE NNN` blocks after the existing ones; never keep-both blindly (git interleaves similar blocks).
   - Generated files (`Entities.g.cs`, `ModelMap.g.cs`, migrations, `seed.db`, `expected_metrics.json`): never merge, regenerate.
3. **After any schema merge, once:** `python3 tools/gen_entities.py`; delete `src/ReleaseMgmt.Infrastructure/Migrations` (scaffolds and snapshot); `dotnet restore` if needed; `dotnet ef migrations add Schema -o Migrations --context ReleaseDbContext`, then `Triggers`, then `python3 tools/patch_migrations.py`; re-chain each new upgrade script (guard = the previous upgrade's "To" pair, DELETE the same pair, INSERT the regenerated pair; headers and `docs/RUNBOOK_OPERATIONS.md` rows too); update counts in `tools/patch_migrations.py`, `SchemaContractTests`, `TriggerSuiteTests` roots, `DisasterRecoveryDrill`, `test_schema.py` roots, `test_upgrades.py` blocks; `python3 tests/reference/seed_and_query.py --write`; `python3 tools/gen_pg_schema.py --embed docs/TENANCY.md` (the RLS policy table follows the schema; CI fails when it is stale); the Postgres track on a throwaway cluster (`/usr/lib/postgresql/16/bin`, initdb as the `postgres` user, `python3.13` has psycopg2, `REOS_PG_DSN=postgresql://postgres@localhost:5432/reos_oracle`): `test_schema.py --dialect postgres --report`, `test_trigger_order.py`, `test_parity.py --write`, `test_parity_selftest.py`, `test_rls.py`, `test_migration.py --report docs/proposals/postgres-migration-rehearsal.md`; then `cd src/ReleaseMgmt.Web && npx tsc -b && npm test`, and the Integrations and sign-in specs list their tabs and forms (new tabs break `integrations.spec.ts` and `integrationsLogic` tests).
   With several schema branches merged in one regeneration, an upgrade's "To" pair is the pair its own branch generated (a real earlier migration id) and only the last upgrade carries the final pair; each script's guard is the previous script's "To" pair, and `test_upgrades.py` proves the chain.
4. Marker check (Hard rule 3), then commit the merge.

## Phase 4: Regression, then push

1. `tools/regress.sh` on the merged tree. **Run it inside a turn with a wait loop (`timeout 590 bash -c 'until grep -qE "REGRESSION|FAILED|<step> exit" .regress-logs/run.out; do sleep 20; done'`, repeated): a background job only advances while a turn is open, and a scheduled wake restarts the container and kills it. Workers must do the same.** It runs: marker check, build (0 warnings), `dotnet test`, `test_schema.py`, `test_upgrades.py`, `seed_and_query.py`, `test_start.py`, `test_workflows.py`, web build, full Playwright on Chrome. Run it in the background and wait; it takes about an hour.
2. **Green:** `git push origin Team:main Team:Team`, then check the CI run on the pushed commit once (macOS and Windows) and treat a red CI as work now.
3. **Red:** reproduce, root-cause, fix in the code or the test's race, rerun. If the failing area belongs to a still-running session, send it the failure only if it can still be messaged; otherwise fix it here.
4. Update the schema counts in `CLAUDE.md`, `README.md`, `docs/PROJECT_SCOPE.md`, `docs/HANDOFF.md` after a schema merge (they drift).

## Phase 5: Tickets

- Merged and regressed stories: **To In Review (41)** with a comment: the merge commit, the regression numbers, anything not done.
- **Done (51)** on the owner's sign-off. **Standing sign-off (owner, 2026-12-15): "Treat clean regression and green CI as sign-off."** A story moves to Done when (1) `tools/regress.sh` printed `REGRESSION GREEN` on a commit that contains it, (2) CI is green on macOS and Windows on the current `main` (one re-run is allowed for an infrastructure-class failure such as a lost runner), and (3) nothing documents an unmet acceptance line: a review file in `docs/reviews/` or a Jira comment that says "not done" keeps the story In Review. Comment on the story with the commit, the regression result and the CI run when moving it. The human checks in the story's comment are listed in the report but no longer hold it. Human and decision stories stay Ready; epics and the pilot are never closed this way.
- **Phase 8 and Done:** stories that qualify are closed Done before the sprint closes; the rest are carried.
- Any story whose session reported "not done" items: leave it In Progress and list the gap; do not move it forward.

## Phase 6: Docs

Update `docs/proposals/roadmap-stories.md` status lines, `docs/QUESTIONS.md` (every judgement call logged), `docs/DECISIONS.md` if a decision changed, the Postgres port plan estimates if a spike reported. Commit by pathspec; push with the next regression-green push (docs-only commits may ride along).

## Phase 7: Exit checks and signal

- [ ] JQL `project = REOS AND sprint in openSprints() AND statusCategory != Done` lists only In Review (waiting on the owner) and human or decision stories.
- [ ] `git rev-parse Team origin/main origin/Team` all equal; `tools/regress.sh` last printed `REGRESSION GREEN` on that commit.
- [ ] CI on that commit is green on macOS and Windows (the cross-browser workflow is tracked separately until REOS-153 makes it a gate).
- [ ] No unmerged finished session branches (`git log origin/main..origin/reos-*` shows only branches still running or deliberately held).
- [ ] `docs/QUESTIONS.md` has every judgement call; the final report lists human items for the owner.

All pass: go to Phase 8, then output **`<<<RELEASEOS_SPRINT_DONE>>>`** with one paragraph: stories merged, stories In Review, human items waiting, the regression numbers, the pushed SHA, which sprint was closed and which started (with dates).

## Phase 8: Close this sprint, start the next (automatic)

Tools: `mcp__Atlassian_MCP__executeDestructive` with `name: "manageJiraSprint"` (find ids with `executeRead` `listJiraBoardSprints`, board 34). Closing is one-way, so do it only after Phase 7 passes.
1. **Carry unfinished stories.** Every story in the sprint with `statusCategory != Done` (To Do, In Progress, In Review, human or decision stories) moves to the next future sprint (`action: "addIssues"`, `sprintId: <next>`), each with a Jira comment ("Carried from <old> to <next>: <reason>"). Stories In Review stay In Review: Done still needs the owner's sign-off, so they are carried, never closed Done.
2. **Close** the active sprint (`action: "close"`).
3. **Start** the next future sprint by number (`action: "start"`) with `startDate` = now and `endDate` = now plus the length of the sprint just closed (default; say so in the report and in `docs/QUESTIONS.md` as "Built to ..., say if wrong"). The goal is kept. If no future sprint exists, create one (`action: "create"`) named after the previous number plus one and carry the goal text forward, then start it.
4. If any call fails, leave Jira as it is, report which step failed, and end with STALLED; do not retry a close.
