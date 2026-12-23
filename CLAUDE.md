# CLAUDE.md — Release Management App

You are building an internal release-management tool for Release Train Engineers, Release Managers and Governance Officers. The scoping is finished. **Your job is to build, not to decide.** Every architectural choice is recorded in `docs/DECISIONS.md`. If something is not covered, write the question into `docs/QUESTIONS.md` and continue with work it does not block; if nothing is unblocked, stop and ask. Never pick a default silently.

## Read before any work
1. `docs/PROJECT_SCOPE.md`: what the app does and every mechanism behind it
2. `docs/DECISIONS.md`: D1–D30 (confirmed), rejected alternatives, open items with provisional defaults
3. `docs/MILESTONES.md`: the milestone you are on, its prompt and its "Done when" test
4. `docs/UI.md`: before touching any front-end file

## Stack (locked)
- **.NET 10 LTS** (`net10.0`), ASP.NET Core minimal APIs, EF Core 10 with `Microsoft.EntityFrameworkCore.Sqlite`
- SQLite in WAL mode, set on **every** connection: `PRAGMA journal_mode=WAL; PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;`
- SignalR for live updates
- React + TypeScript + Vite, built into `wwwroot` and served by the .NET host (one deployable)
- Charts: Apache ECharts 6 via `echarts/core` selective imports, SVG renderer
- PDF: QuestPDF · CSV: Sep · XLSX: ClosedXML · ICS: Ical.Net 5
- Tests: xUnit for unit, integration and contract tests (no Testcontainers: SQLite runs in-process); Playwright for end-to-end

## Solution layout
```
src/
  ReleaseMgmt.Domain/          entities, enums, domain services (no EF, no ASP.NET)
  ReleaseMgmt.Infrastructure/  EF DbContext, migrations, SQLite triggers migration, connectors, exporters
  ReleaseMgmt.Api/             minimal API endpoints, SignalR hub, auth, background services
  ReleaseMgmt.Web/             React + Vite app (outputs to Api/wwwroot)
tests/
  ReleaseMgmt.Domain.Tests/
  ReleaseMgmt.Infrastructure.Tests/   includes the trigger suite ported from tests/reference/
  ReleaseMgmt.Api.Tests/              WebApplicationFactory contract tests
  e2e/                                Playwright
db/          schema.sql and analytics.sql: the reference, not the runtime source
tests/reference/   Python oracle tests; must keep passing against db/schema.sql
```

## Non-negotiable rules
1. **`db/schema.sql` is the contract** (143 tables, 573 triggers, 120 indexes). EF migrations must produce the same tables, CHECKs, indexes and triggers. Triggers go in one hand-written migration (`migrationBuilder.Sql`), verbatim and **in file order** (SQLite fires same-event triggers newest-first, and the error each rule reports depends on that order). If you need to change the schema, change `db/schema.sql` first, rerun `python3 tests/reference/test_schema.py`, then the migration.
   - **Every entity** is configured with `ToTable(t => t.UseSqlReturningClause(false))`. EF Core's default save path (SQLite `RETURNING`) is not supported on tables with AFTER triggers.
   - A trigger `RAISE(ABORT, …)` surfaces as a `SqliteException`. Map it to 422 `{guard:"DbRule", message}`, never a 500. The service normally catches the rule first; the mapping covers races and clock skew.
   - SQLite migrations that rebuild a table silently drop its triggers. A CI test asserts the migrated database has exactly the trigger names in `db/schema.sql`; if a migration rebuilds a table, it must re-apply that table's triggers.
2. **Status changes only through domain services** (`TrainLifecycleService`, `GateService`, `RunService`). No endpoint PATCHes a `Status` column. The service checks the rule first to return a readable 422; the trigger is the backstop.
3. **Every service write** stamps `Version` (optimistic concurrency, `If-Match` → 409 with the current row) and writes one `AuditEvents` row **in the same transaction**. Effects cascaded by triggers (decertify, evidence lock, baseline capture, PIR creation) write their own audit rows. The service must set `LastChangedByUserId` and `LastChangedAt` on rows that have them so those audit rows carry the right actor and time.
4. **Time comes from an injected `TimeProvider`**, never `DateTime.UtcNow` directly. Services write `LastChangedAt` (and every timestamp) from it, which is how the test clock reaches triggers. SQLite's own `'now'` is used only where noted in `schema.sql`.
5. **Timestamps:** UTC ISO-8601 TEXT via a value converter. `DateTimeOffset` and `decimal` are banned in entities (EF's SQLite provider evaluates them client-side). Metrics are `double`/`long`.
6. **Ids:** UUIDv7 as TEXT (`Guid.CreateVersion7()`). Rows created by triggers use random hex ids: a documented exception.
7. **Actuals never overwrite the plan.** Runbook actuals live in `StepExecutions`; baselines in `Baselines` are immutable.
8. **Fail fast, never silent.** Any background failure becomes a `SyncAlerts` row and a SignalR push. No `catch {}` without logging and surfacing.
9. **UI rule (D41, 2026-10-23):** the Figma redesign (REOS-90) is the visual reference: sidebar and utility bar, status chips (dot + label), count badges, panels and metric cards, filled primary / outlined secondary buttons, confirmation dialogs for destructive actions. Status is never colour alone; no checkboxes or toggle switches. Use tokens from `docs/ui/tokens.css` (from the Figma variables, light and dark); no hard-coded colours. Times are UTC, labelled, with the person's local time alongside (D44).
10. **Fonts come from the OS** (SF on macOS, Segoe UI Variable on Windows). Never bundle SF Pro.
11. Credentials only via ASP.NET Data Protection / OS secret store, never in SQLite or appsettings committed to git.

## Commands
```bash
dotnet build
dotnet test
python3 tests/reference/test_schema.py          # 1855 cases, must stay green
python3 tests/tools/test_workflows.py           # after editing .github/workflows: an invalid workflow never runs, so CI cannot report it
python3 tools/infra_audit.py [--validate] && python3 tests/tools/test_infra.py   # REOS-204: offline lint + residency rules over infra/; --validate also runs real terraform fmt/validate on a temp copy when a binary and the plugin registry are reachable (nothing is ever planned or applied)
python3 tools/gen_pg_analytics.py --check       # db/analytics.pg.sql (Postgres form of db/analytics.sql) is current; without --check it regenerates it
python3 tests/reference/seed_and_query.py       # seeds history through the triggers, runs all 24 metrics and the executive cases
python3 tests/reference/test_parity.py          # Postgres track (REOS-198; needs psycopg2 + REOS_PG_DSN): SQLite/Postgres rule parity, a proving case per trigger
psql "$ADMIN_DSN" -v app_password=... -v host_password=... -f tools/pg_roles.sql   # REOS-229, once per Postgres server: the application role (NOBYPASSRLS) and the host role (BYPASSRLS); the suites below run as the application role
REOS_TEST_PROVIDER=Postgres REOS_PG_DSN=postgresql://postgres@localhost:5432/reos_test REOS_PG_HOST_DSN=postgresql://reos_host:...@localhost:5432/reos_test REOS_PG_APP_DSN=postgresql://reos_app:...@localhost:5432/reos_test dotnet test tests/ReleaseMgmt.Infrastructure.Tests   # REOS-225 (+ REOS-229 roles): the same xUnit suites on Postgres (SQLite stays the default; Category=SqliteOnly tests are skipped loudly; failures are REOS-226's list, see docs/reviews/REOS-225.md)
python3 tests/reference/test_migration.py       # Postgres track: SQLite -> Postgres data migration rehearsal (tools/migrate_sqlite_to_pg.py)
python3 tests/reference/seed_and_query.py --write   # regenerates fixtures/seed.db + expected_metrics.json (only if schema/analytics change)
python3 tools/gen_entities.py                   # regenerate Domain entities + EF model map after any db/schema.sql change
# then re-scaffold + patch the two migrations (they execute schema.sql verbatim, see docs/QUESTIONS.md Q-001):
#   cd src/ReleaseMgmt.Infrastructure && dotnet ef migrations add Schema -o Migrations --context ReleaseDbContext && dotnet ef migrations add Triggers -o Migrations --context ReleaseDbContext && python3 ../../tools/patch_migrations.py
cd src/ReleaseMgmt.Web && npm run dev            # Vite dev server, proxies /api to :6080
npx playwright test                              # from tests/e2e
```

## Working method
- One milestone at a time from `docs/MILESTONES.md`. A milestone is done only when its **Done when** test passes in CI.
- After M2 merges, M3, M4 and M5 may run as parallel subagent streams: all tables exist from M1, and the streams build disjoint services, endpoints and screens. Cross-stream calls go through interfaces defined in M2 (`INotifier`, `IReadinessService`). M6 and M7 wait for all three.
- **Open multiple machines (rule, 2026-11-26).** Whenever a sprint has independent stories, open one remote session per story or stream (`create_session`, its own branch `reos-<topic>`, a draft PR, never merge) instead of building one after another. Give every session a self-contained prompt: goal, scope, acceptance criteria, the files and docs to read, the verification commands, and "never push failing tests". Rules that keep parallel work safe:
  - At most **two schema-changing sessions at a time**. Give each its upgrade number up front (the next free number in `db/upgrades/`) and tell it to keep its `db/schema.sql` edits in one delimited block. Stories that need another story's tables wait for it to merge.
  - Stories that do not touch the schema (documents, tests, tooling, front-end only, pure services) can all run at once.
  - The coordinating session reviews each diff, merges them one at a time into `main`, regenerates the EF migrations **once** after any schema merge (delete the scaffolds and the snapshot, then run the migration commands below), renumbers colliding upgrade scripts, runs the full regression, and pushes `main` and `Team` together only when it is green.
  - Worker sessions verify locally and do not poll CI. Move each story through its Jira statuses as work starts and finishes.
- **`/start-sprint`** (`.claude/commands/start-sprint.md`, runbook in `.claude/skills/start-sprint/SKILL.md`) runs the active REOS sprint end to end: probe, classify, fan out sessions, serial merge, `tools/regress.sh`, push `main` and `Team` together only when green, tickets, docs, exit checks, then carries unfinished stories, closes the sprint and starts the next one (owner instruction 2026-12-03; stories In Review are carried, never closed Done).
- Open items in `docs/DECISIONS.md` list a **provisional default**. Build to the default behind the named config key, and do not treat it as settled.
- Mockups in `docs/ui/mockups/` are the visual reference. Match layout, density and copy; the data in them is illustrative.
