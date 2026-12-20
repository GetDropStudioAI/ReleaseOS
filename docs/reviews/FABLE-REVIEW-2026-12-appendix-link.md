<!-- Appendix to docs/reviews/FABLE-REVIEW-2026-12.md. Area reviewer's full notes, verbatim apart from path clean-up. Severities here are the area reviewer's first rating; the canonical rating is the table in the main document. -->

# LINK: "everything linked up" consistency audit

Repo `/home/user/ReleaseOS`, branch `reos-review-fable`, head 2026-12-20. Read-only; scripts and raw outputs are in `the reviewer's scratch area (not committed)` (`counts.py`, `statedcounts.py`, `chain.py`, `links.py`, `keys.py`, `questions.py`, `routes.py` and their `.out` files). `dotnet` and `docker` are not installed, so nothing .NET or container-side was executed.

## Numbers measured (the ground truth used below)

| Thing | Measured | How |
|---|---|---|
| Tables / triggers / indexes in `db/schema.sql` | **143 / 573 / 120** (0 views) | executed in in-memory SQLite, `sqlite_master` by type; regex count of `CREATE` statements agrees |
| Schema oracle | **1855 passed, 0 failed** | `python3 tests/reference/test_schema.py` (in-memory only, repo untouched) |
| Upgrade scripts | **38** (001..038, no gap) + baseline `schema-20260929.sql` | `db/upgrades/` |
| Baseline + 38 upgrades vs `schema.sql` | 143/573/120 on both; 0 objects only on one side; 1 DDL difference (`WebhookDestinations`, the documented app-converted table); **same-event trigger creation order identical in all 281 (table, timing, event) groups, 155 of them with more than one trigger**; final `__EFMigrationsHistory` = `20261219160955_Schema,20261219161027_Triggers` = the two migrations in `src/` | `link/chain.py` |
| `tests/reference/test_upgrades.py` / `tools/upgrade_audit.py` | 0 failures / "38 scripts chain in order; the 11 from 028 on are expand-only" | run |
| EF migrations | execute `SchemaSql.*`, which reads `db/schema.sql` as an `EmbeddedResource` (csproj line 33): no second copy exists, so it cannot drift | read |
| Entities | `Entities.g.cs` 143 classes, `ModelMap.g.cs` 143 `ToTable`; regenerating into a scratch copy gives byte-identical files; `UseSqlReturningClause(false)` applied to every entity type in a loop (`AppDbContext.cs:20`) | `gen_entities.py` in scratch copy + diff |
| Postgres schema | not committed by design; `gen_pg_schema.py --check` = 143 tables, 466 FKs, 120 indexes, 573 triggers, 0 TODO; `--check-rls` ok; `--check-embed docs/TENANCY.md` current | run |
| Analytics | `db/analytics.sql` 36 `-- name:` blocks = `db/analytics.pg.sql` 36, same names; `gen_pg_analytics.py --check` = current | run |
| `expected_metrics.json` | 15 workspace metrics + `executive`, `gates`, `cab` case groups; `seed_and_query.py` (no `--write`) runs clean; `fixtures/seed.db` has exactly 143/573/120 and DDL equal to `schema.sql` | run + diff |
| Decisions | D1..D66, no gaps, no duplicates; 15 open items | `docs/DECISIONS.md` |
| Markdown path references | 2365 checked, 111 unresolved by script, of which 0 are broken relative links and 0 are missing repo files after triage (shorthand paths, runtime files); 2 stale names (LINK-14) | `link/links.py` |
| API routes | 588 literal `Map*` routes + 4 interpolated; 424 URL literals in the web app; 0 dead calls; 0 routes without a test literal; 65 app-facing routes without a UI caller | `link/routes.py` |
| Public API | spec 40 operations = catalog 40; every catalog target maps to an existing internal route; contract test exists | script + `PublicApiContractTests.cs:13-41` |
| REOS keys | 228 distinct keys (REOS-1..228, none missing); table at `the reviewer's scratch table (not committed)` | `link/keys.py` |
| `docs/QUESTIONS.md` | 682 headings, 648 with a Q id; heuristic status: 146 answered, 382 "built to, say if wrong", 114 notes, 6 open; list at `link/questions.csv` | `link/questions.py` |

---

### LINK-01: The container image cannot build: the csproj embeds `db/analytics.pg.sql`, the Dockerfile and `.dockerignore` do not ship it
- Kind: schema-chain
- Evidence: `src/ReleaseMgmt.Infrastructure/ReleaseMgmt.Infrastructure.csproj:35` `<EmbeddedResource Include="..\..\db\analytics.pg.sql" .../>` (added 2026-12-19, 6cb858c/b8975b0). `Dockerfile:22` `COPY db/schema.sql db/analytics.sql db/` (last changed 2026-12-18, d33cdc9). `.dockerignore` allows back only `!db/schema.sql`, `!db/analytics.sql`, `!db/upgrades/**`, so the file is not even in the build context. `tests/tools/test_dockerfile.py:39-40` asserts the upgrades and schema copies only. No workflow builds the image (`grep "docker build|build_image" .github/workflows` = nothing); `regress.sh:48` builds it only when a docker daemon answers.
- Consequence: `dotnet publish` in the `publish` stage fails on the missing embedded resource (by inspection; not run, no docker here). The image REOS-223 delivered and that `infra/modules/region` runs has been unbuildable since the analytics port merged one day later, and nothing in CI would notice.
- Fix recommendation: add `db/analytics.pg.sql` to the `COPY` and to `.dockerignore`; make `test_dockerfile.py` derive the required `db/*` files from the csproj's `EmbeddedResource` list so the next embedded file cannot be forgotten; add a CI job that builds the image.
- Effort: S   - Schema change: no   - Needs human decision: no

### LINK-02: The deployable has no path to Postgres: the image carries no generated schema and no generator, and the regional stack never selects the provider
- Kind: postgres-track
- Evidence: `PgSchemaMigrator.cs:23-37`: the schema is `Db:Postgres:SchemaFile` if set, otherwise `tools/gen_pg_schema.py` run with `python3` found upward from the app directory, otherwise it throws. The runtime image (`Dockerfile:27-48`) is `aspnet:10.0` with `curl` only: no Python, no `tools/`, and no build step that pre-generates the file. `infra/modules/region/main.tf:483-490` sets six environment variables (`Residency__*`, `Tenancy__RequireTenantContext`, `Secrets__Kms__Provider`, `DEPLOY_COLOR`) and none of `Db__Provider`, `Db__Postgres__ConnectionString`, `Db__Postgres__SchemaFile`; the same file provisions a Multi-AZ Postgres (`main.tf:161-191`). The image default is `Db__Path=/app/data/releasemgmt.db` (`Dockerfile:42`).
- Consequence: the stack as written starts each Fargate task on SQLite on ephemeral task storage beside an unused managed Postgres; setting `Db__Provider=Postgres` by hand would fail at start for want of the schema file. The decision "generate at start or ship a file" is recorded only in `docs/reviews/REOS-198-finish.md:134`.
- Fix recommendation: generate `schema.pg.sql` in the Docker `publish` stage (Python is in the SDK image or add a small stage), copy it into the image and set `Db__Postgres__SchemaFile`; add `Db__Provider` and the connection string (from Secrets Manager) to the task definition; add an `infra_audit.py` rule that a stack with a database sets the provider.
- Effort: M   - Schema change: no   - Needs human decision: yes (generate at build time vs at start; when the regional stack switches to Postgres)

### LINK-03: The Q-198c binary-collation requirement exists only in one CI workflow; infra, runbook and the other Postgres workflows do not carry it
- Kind: postgres-track
- Evidence: `docs/QUESTIONS.md` Q-198c: text ordering equals SQLite's only on a C / POSIX database; "the oracle workflow's Postgres service is initialised with `--locale=C`". `.github/workflows/schema-oracle-postgres.yml:38` has `POSTGRES_INITDB_ARGS: "--locale=C --encoding=UTF8"`. `e2e-postgres.yml:34`, `ef-postgres-spike.yml:23` and `dotnet-postgres.yml:55` start `postgres:16` with the default locale. `infra/modules/region/main.tf:142-191`: parameter group and instance have no collation setting and `db_name = "releaseos"` is created with the engine default (en_US.UTF-8 on RDS). `docs/RUNBOOK_OPERATIONS.md`: `grep -i "locale|collat"` finds only line 502 ("a provider difference (collation and case ...)"). The app warns at every start instead (`docs/reviews/REOS-224.md:21`, Q-224e).
- Also: CI proves on **Postgres 16** (four workflows), infra provisions **Postgres 17** (`main.tf:144` `family = "postgres17"`, `:164` `engine_version = "17"`).
- Fix recommendation: decide the production collation (C database created from `template0`, or `COLLATE "C"` on the ordered keys), write it into the first-apply runbook (section 20) and the Terraform (the database must be created by a step, RDS cannot change it afterwards), and pin one major version for CI and infra.
- Effort: M   - Schema change: no (unless per-column collation is chosen)   - Needs human decision: yes

### LINK-04: Documents disagree on whether a Postgres provider exists and whether REOS-198 is done
- Kind: postgres-track
- Evidence, newest first:
  - `docs/QUESTIONS.md:3207` (Q-s15, 2026-12-20): "Sprint 14 (551) closed with REOS-198, 221, 224, 225, 226, 227 **Done**".
  - Code: `Db:Provider` switch in `DbSettings.cs:21-31`, `Program.cs:103,209,300`.
  - `docs/RESIDENCY.md:5`: "The runtime is still SQLite on one machine (**no Postgres provider yet, REOS-198 is partial**)" (file last changed 2026-12-18).
  - `docs/reviews/REOS-198.md:2` and `REOS-198-finish.md:2`: "**Story state:** not done" (2026-12-14 / 12-16, never updated).
  - `docs/reviews/REOS-226.md:3`: "REOS-198's open line ... is **not closed**"; lines 84-89 and 148 still say analytics "not ported ... 78 depend on `db/analytics.sql`" although b8975b0 ported it (Q-198e: "the endpoints no longer answer 501 on Postgres").
  - `docs/proposals/roadmap-stories.md:105`: "198 (... not done: the full .NET and Playwright regression on Postgres, the app has no Postgres provider yet)".
  - `CLAUDE.md:61`: "failures are REOS-226's list, see docs/reviews/REOS-225.md" while REOS-226 is recorded Done.
  - `PostgresSupport.cs:76`: exception text "REOS-198 step 1 covers the app seam; this feature is still SQLite-only".
- Fix recommendation: one "Postgres track status" paragraph (in `docs/TENANCY.md` or a new `docs/POSTGRES.md`) that the others link to; add a dated "superseded by" line at the top of `REOS-198.md`, `REOS-198-finish.md`, `REOS-226.md`, `REOS-227.md`; correct `RESIDENCY.md:5` and `CLAUDE.md:61`.
- Effort: S   - Schema change: no   - Needs human decision: no (the coordinator should confirm the Jira state of 198 and 226 first)

### LINK-05: Skip lists and counts in the Postgres documents no longer match the code
- Kind: postgres-track
- Evidence: measured today: `[SqliteOnlyFact|Theory]` attributes = **53** in Infrastructure.Tests, **24** in Api.Tests (AnalyticsTests 3, ExecutiveAnalyticsTests 9, ExecutiveCrossCheckTests 9, DeliveryOnQueue 1, OffboardingApi 1, UpgradePath 1); `sqliteOnly(` calls in `tests/e2e/specs` = **0** (only the definition in `tests/e2e/db-provider.ts:13`).
  - `docs/reviews/REOS-225.md:59`: "50 tests" in Infrastructure. `docs/reviews/REOS-226.md:87,132,148`: "81 tests, 90 skipped cases" in Api, "Infrastructure: 63 skipped cases".
  - `docs/reviews/REOS-227.md:9,24,51`: "38 tagged SQLite-only specs", "46 tagged".
  - `docs/RUNBOOK_OPERATIONS.md` section 21: specs needing tenant export or backup "are tagged with `sqliteOnly(test, reason)`": no spec is tagged.
  - Parity: `QUESTIONS.md:3188` "573 of 573"; committed `docs/proposals/postgres-parity-table.md:5` "572 of 576 ... 4 are listed as unproven"; `docs/reviews/REOS-198-finish.md:166` "572 of 576"; `tests/reference/parity_unproven.txt` is empty.
  - 21 analytics tests in Api.Tests are still `SqliteOnly` after the port (they read the SQLite `seed.db` fixture), so "analytics runs on both" is proven by `test_analytics_parity.py` only, not by the xUnit suites.
- Fix recommendation: stop writing counts into prose; have the docs point at `dotnet test --filter Category=SqliteOnly --list-tests` and the skip reporter. Either tag the offboarding and backup e2e specs or correct the runbook sentence (which is true depends on whether those specs pass on Postgres: see Unverified).
- Effort: S   - Schema change: no   - Needs human decision: no

### LINK-06: Committed "generated, do not edit" Postgres reports are stale against today's schema, and CI regenerates them without committing
- Kind: count
- Evidence: all dated 2026-12-14 or 12-18, before upgrade 038 (2026-12-19):
  - `docs/proposals/postgres-oracle-report.md:5,10,11`: "1842 of 1842 cases", "143 tables, 120 indexes, **576** triggers" (real 1855 / 573).
  - `docs/proposals/postgres-parity-table.md:5`: "576 triggers ... 572 of 576 ... 1878 cases".
  - `docs/proposals/postgres-migration-rehearsal.md:5` and `postgres-migration-seed-report.md:5`: "576 triggers; 340 indexes".
  - `.github/workflows/schema-oracle-postgres.yml:60-76` rewrites three of them on every run and only uploads them as an artifact (lines 77-86).
- Fix recommendation: either stop committing them (keep the artifact, link to it) or add `--check` modes like `gen_pg_analytics.py --check` so a stale committed copy fails CI.
- Effort: S   - Schema change: no   - Needs human decision: no

### LINK-07: Stated counts that disagree with reality in living documents and tools
- Kind: count
- Evidence (reality: 143 tables, 573 triggers, 120 indexes, 1855 cases, 36 metrics, 38 upgrades). Historical log entries in `docs/QUESTIONS.md` are excluded; these are present-tense statements:

| Where | Says | Real |
|---|---|---|
| `tools/schema_inventory.py:11,18` and its `--check` | asserts 72 / 152 / 41; `--check` and `--check-embed docs/proposals/postgres-port-plan.md` both exit with "COUNT MISMATCH" | 143 / 573 / 120 |
| `docs/DECISIONS.md` D59 | "re-proving the 152 rules" | 573 |
| `docs/proposals/postgres-port-plan.md:11,96,257` (inventory block) | 72 tables, 152 triggers, 41 indexes | 143 / 573 / 120 |
| `docs/LOAD_TEST.md:133`, `docs/reviews/REOS-225.md:21` | 576 triggers | 573 |
| `docs/REGRESSION.md:11` (the gate table) | "493 passed, 0 failed" | 1855 |
| `.github/workflows/schema-oracle-postgres.yml:57` step name, `tests/reference/test_parity.py:14`, `parity_cases.py:4` | "971 cases" | 1855 |
| `CLAUDE.md:59` | "runs all **24** metrics" | 36 in `analytics.sql`; `gen_pg_analytics.py:9`, `test_parity.py:22`, the workflow line 67 say 36 |
| `docs/HANDOFF.md:293` | "runs all 15 metrics" | 36 |
| `docs/HANDOFF.md:86`, `docs/PROJECT_SCOPE.md:48`, `src/ReleaseMgmt.Web/src/analyticsExport.ts:38` | "24 metrics" (HANDOFF and SCOPE then add M25-M28 and M29-M36 in the next sentence) | 36 |
| `src/ReleaseMgmt.Web/src/AnalyticsScreen.tsx:25` | "All 15 metrics load" | comment only |
| `docs/HANDOFF.md:195` | "Twenty-nine manual upgrade scripts" | 38 |
| `docs/HANDOFF.md:432` | "Jira ticket index (all 154)" | 228 keys in the repo |
| `docs/HANDOFF.md:453`, `docs/IMPLEMENTATION_PLAN.md:15` | "all 47 tables", "82-case suite" | historical ticket titles; fine if labelled as such |
| `docs/proposals/roadmap-stories.md:106` | "125 tables, 458 triggers, 98 indexes; 1475 cases" | dated 2026-12-04, never refreshed |

- Correct today: `CLAUDE.md` rule 1 and Commands (143/573/120, 1855), `README.md:14`, `docs/HANDOFF.md:26,195`, `docs/PROJECT_SCOPE.md:82`, the two migration summaries and `tools/patch_migrations.py`.
- Fix recommendation: fix `schema_inventory.py` to read its expected counts from `db/schema.sql` (or delete the tool if the port plan's inventory block is frozen history) and correct the table above; put a `tools/doc_counts.py --check` in CI that greps the five canonical files for the four numbers.
- Effort: S   - Schema change: no   - Needs human decision: no

### LINK-08: The upgrade table in the operations runbook is missing four of the 38 scripts and stops at 036
- Kind: doc-link
- Evidence: `docs/RUNBOOK_OPERATIONS.md` section 8 (lines 318-350) has a row for every script except `020_cab_scheduling.sql`, `028_tenant_model.sql`, `037_tenant_region.sql`, `038_drop_dead_rules.sql` (`grep` for the four names in the file returns nothing). The last migration pair named is `20261214015211/20261214015235` (036); the current pair is `20261219160955/20261219161027`. The same file has duplicate and out-of-order section numbers: "## 16." twice (432, 440), "## 10." twice (367, 467), "## 20." twice (504, 510), and 21 before 20.
- Consequence: an operator upgrading by the table would not know 028 (the tenant model, the largest script) or 038 (the only declared contract step) exist. `start.py` runs them anyway, so this is a documentation gap, not a runtime one.
- Fix recommendation: add the four rows; renumber the sections; add a check to `test_upgrades.py` that every script name appears in the runbook.
- Effort: S   - Schema change: no   - Needs human decision: no

### LINK-09: CI and the local regression gate each run checks the other does not, and the documented gate table describes neither
- Kind: config
- Evidence (grep of `ci.yml` and `tools/regress.sh`):

| Check | `ci.yml` | `regress.sh` |
|---|---|---|
| `tests/reference/seed_and_query.py` (metrics oracle, `CLAUDE.md` Commands) | **no** (in no workflow) | yes |
| `tests/tools/test_workflows.py` | **no** | yes |
| `tests/tools/test_dockerfile.py` | **no** | yes |
| `tools/infra_audit.py`, `tests/tools/test_infra.py`, `test_infra_cost.py`, `test_install_terraform.py` (`infra_audit.py:598` and `test_infra.py:186` are the only callers of `upgrade_audit.py`) | yes | **no** |
| `tools/gen_pg_analytics.py --check` | yes | **no** |
| `tools/gen_tokens.py --check` | yes | **no** |
| web unit tests (`npm test`) | yes | **no** |
| `tests/tools/test_webhook_samples.py` | yes | **no** |
| `tools/schema_inventory.py --check`, `tests/tools/contrast_matrix.py` | no | no |

  - `docs/REGRESSION.md:6-17` lists 8 checks (no upgrade scripts, no workflows, no infra, no web unit tests, "493 passed"); its sprint log stops at Sprint 4 (current: Sprint 15). The four Postgres workflows (`dotnet-postgres`, `e2e-postgres`, `ef-postgres-spike`, `schema-oracle-postgres`) are mentioned in neither `docs/REGRESSION.md` nor `CLAUDE.md` nor `README.md` (only in runbook sections 21-22, QUESTIONS and reviews); none is a required check.
  - `CLAUDE.md` says push "only when [`regress.sh`] is green": a green local gate therefore says nothing about the infra audit, the expand-only audit, token drift, stale `analytics.pg.sql` or the web unit tests.
- Fix recommendation: make `regress.sh` the superset (add the five missing steps; they are seconds each) and have `ci.yml` call the three it lacks; rewrite the REGRESSION.md table from `regress.sh`.
- Effort: S   - Schema change: no   - Needs human decision: no

### LINK-10: `CLAUDE.md` is stale against the decision record and the code in six places
- Kind: decision-drift
- Evidence:
  1. `CLAUDE.md:7` "D1-D30 (confirmed)"; `docs/DECISIONS.md` has D1 to D66 (no gaps or duplicates) and `CLAUDE.md:48` itself cites D41 and D44. No D number above 66 is referenced anywhere in the repo.
  2. `CLAUDE.md:77,79` "pushes `main` and `Team` together"; `docs/DECISIONS.md:41` **D33: "The `Team` branch is retired (2026-09-29 ...)"**. Practice follows CLAUDE.md: 12 of the last 182 commit subjects are "Merge ... into Team", `docs/HANDOFF.md:5,361` says "branches `main` and `Team`, kept identical". So D33 was reversed without a decision row. (This clone has only `origin/main`, so the branch itself was not inspected.)
  3. "Stack (locked)" names SQLite only; the code also ships `Npgsql.EntityFrameworkCore.PostgreSQL 10.0.4` (`Infrastructure.csproj:14`), `StackExchange.Redis 2.8.58` (`Api.csproj:14`, Redis backplane, REOS-201) and `Microsoft.IdentityModel.JsonWebTokens`; D59 and D66 cover Postgres, nothing covers Redis.
  4. "Tests: ... no Testcontainers: SQLite runs in-process" is still true literally (0 matches), but the suites now also run against a real Postgres server (`CLAUDE.md:61`), which `postgres-port-plan.md:123` said "must be amended when the plan is approved".
  5. Solution layout lists three test projects and `e2e`; the solution also has `ReleaseMgmt.DrDrill.Tests`, `ReleaseMgmt.LoadTests`, `ReleaseMgmt.PostgresSpike.Tests`, `tests/Shared`, `tests/tools`, plus `infra/`.
  6. Commands: "24 metrics" (LINK-07); "failures are REOS-226's list" (LINK-04).
- Also in `docs/DECISIONS.md`: header "Status as of 2026-09-28" (last decision 2026-11-29); D2/D3 ("SQLite", "single app instance") are not marked as scoped to the self-hosted edition although D59/D66, the job queue (multi-process, REOS-201) and blue/green (REOS-204) contradict them for SaaS; D11 ("ITSM is read-only in v1") and the rejected alternatives "Inbound Jira/ServiceNow webhooks in v1" and "Write-back to ServiceNow in v1" are reversed by D61 and built (upgrades 021, 022, 026) but the rows carry no "superseded by D61" note; D31 "Linux not in CI" while four workflows run on Ubuntu.
- Fix recommendation: edit `CLAUDE.md` (D1-D66; stack additions; layout; metrics count); add D67 for the `Team` branch and a row for Redis; annotate the superseded rows.
- Effort: S   - Schema change: no   - Needs human decision: yes (is `Team` retired or not; is Redis an accepted stack component)

### LINK-11: Time read from the system clock in three places (rule 4)
- Kind: decision-drift
- Evidence: `src/ReleaseMgmt.Infrastructure/Backup/BackupRunner.cs:49` `var deadline = DateTime.UtcNow + BusyWait;` and `:53` (retry filter); `src/ReleaseMgmt.Infrastructure/Persistence/Postgres/PgSchemaMigrator.cs:83` `DateTime.UtcNow.ToString(...)` written to the schema bookkeeping row (commented "not a business time"). No other `DateTime.UtcNow|Now|Today` or `DateTimeOffset.UtcNow|Now` in `src/` (Migrations excluded).
- Fix recommendation: `BackupRunner`: a `Stopwatch`/`TimeProvider.GetTimestamp()` deadline; `PgSchemaMigrator`: take the `TimeProvider` or use the database's `now()`. Add an architecture test that greps `src/` for the four patterns.
- Effort: S   - Schema change: no   - Needs human decision: no

### LINK-12: 47 empty catch bodies; 12 of them swallow a real failure without a log line or a `SyncAlerts` row (rule 8)
- Kind: decision-drift
- Evidence: no bare `catch {}` exists; every empty body has a typed exception and a comment (list in `link/` run of the multi-line scan). 35 are `OperationCanceledException` on shutdown or `SemaphoreFullException` ("one is already pending"): fine. The rest swallow silently:
  - best-effort file permission tightening, 7 sites: `Secrets/SecretFileStore.cs:131`, `Sync/DataProtectionControlSecrets.cs:58`, `Sso/TenantSsoCredentials.cs:59`, `Settings/RuntimeSettingsStore.cs:83`, `Webhooks/WebhookSeams.cs:101`, `Webhooks/InboundSecrets.cs:76`, `Email/EmailCore.cs:174` (`IOException|UnauthorizedAccessException|PlatformNotSupportedException`: a secrets file left world-readable is not reported anywhere);
  - `Offboarding/OffboardingService.cs:381` (`IOException`, "surfaced by the caller's failure record");
  - `Microsoft365/Microsoft365Service.cs:230` and `Jobs/JobQueueService.cs:362`, `Webhooks/InboundMapper.cs:92` (`JsonException`);
  - `Api/Slack/SlackActionRunner.cs:227` (`ConnectorException`, falls through to a refusal).
- Fix recommendation: a `LogDebug`/`LogWarning` in each of the 12 (the 7 permission sites share one helper, so one change), or an explicit written exemption in `CLAUDE.md` rule 8 for "typed, commented, best-effort".
- Effort: S   - Schema change: no   - Needs human decision: no

### LINK-13: Open item 9's config key `Governance:BlockOnChgMismatch` does not exist in code
- Kind: config
- Evidence: `docs/DECISIONS.md:113` "| 9 | Should an open ServiceNow mismatch block Gated→Executing? | No. Mismatch is shown, never blocks | `Governance:BlockOnChgMismatch=false` |" and the file's rule "build to the default behind the named config key". The only occurrence in `src/` or `tests/` is a doc comment, `src/ReleaseMgmt.Domain/Sync/MismatchRules.cs:13` ("Warnings only (OI-9, `Governance:BlockOnChgMismatch=false`): nothing here is ever consulted by a ..."). The default behaviour is hard-coded, so flipping the open item needs code, not configuration.
- The other named keys exist and are read: `Pdf:QuestPdfLicense`, `Connectors:ServiceNow:*`, `Connectors:Jira:*`, `Auth:Oidc:*`, `Auth:RoleMap`, `Notifications:Smtp:Enabled`, `Retention:AuditYears` (read only by `OffboardingOptions.cs:38`), `Connectors:Jira:Writeback:*` (item 15), plus `Display:TimeZone`, `Exports:RetentionDays`, `DataProtection:AllowUnprotectedKeys`, `Sync:AllowedHosts`, `Sync:Nat64Prefixes`, `App:PublicBaseUrl` from D24 to D52.
- Fix recommendation: either wire the key (a readiness guard that blocks when true) or change the open item's key column to "none (not configurable; needs a story)".
- Effort: S to M   - Schema change: no   - Needs human decision: yes

### LINK-14: Plan features sold on the price list but never checked in code
- Kind: orphan
- Evidence: `src/ReleaseMgmt.Domain/Billing/Plans.cs:18` defines `executive-analytics`, `audit-export`, `sso`, `scim`, `regional-data`, `siem-streaming`, `sla`; `Plans.cs:95,98` and `src/ReleaseMgmt.Api/appsettings.json:75-100` attach them to the Business and Enterprise plans. `CheckFeatureAsync` is called in exactly two places: `Infrastructure/Sso/TenantSsoService.cs:72` (`Sso`) and `:363` (`Scim`). `PlanFeatures.ExecutiveAnalytics`, `.AuditExport`, `.RegionalData`, `.SiemStreaming`, `.Sla` have 0 uses outside `Plans.cs`.
- Consequence: with `Billing:Enabled=true`, a Team-plan tenant gets executive analytics, audit export and region choice all the same; "siem-streaming" names a feature with no implementation at all.
- Module side is consistent: four module keys (`cab`, `ai`, `observability`, `deployment-gate`) each gate their API group with `RequireModule` (11 groups) and their nav entry or tab (`shell/nav.ts`, `integrationsLogic.ts`); every nav view is a route view and the reverse (38 views; only `plan` and `step`, the release workspace's own, are outside the nav); `ai-inventory` is deliberately core.
- Fix recommendation: either enforce the three implemented features at their endpoints (executive analytics scope, audit CSV export, tenant region at provisioning) or mark them "descriptive, not enforced" on the plan definition and `docs/PRICING.md`; drop or label `siem-streaming` and `sla`.
- Effort: M   - Schema change: no   - Needs human decision: yes (which features are really gated)

### LINK-15: 65 app-facing API routes have no caller in the web app (all are tested; most are recorded as "no screen")
- Kind: orphan
- Evidence (`link/orphans.out`; machine-facing prefixes such as `/api/public`, `/scim`, `/sso`, receivers, ICS feeds and unsubscribe links excluded). By endpoint file:
  - `ApprovalEndpoints.cs` 16: the whole policy engine (`/approval-policies*`, `/approval-requests*`, `/exceptions`, `/trains/{id}/approval-requests`, `/freezes/{id}/override-requests:decline`). The Approvals page does not call them; they are reachable through the public API only.
  - `JiraWritebackEndpoints.cs` 10: settings, queue, approve, retry, credentials, OAuth. No screen at all for Jira write-back (ServiceNow write-back has one, `src/ReleaseMgmt.Web/src/servicenow/`).
  - `InboundWebhookEndpoints.cs` 10: recorded in `QUESTIONS.md:1771` ("the Admin > Inbound webhooks screen is not built").
  - `DeploymentOpsEndpoints.cs` 4 (`/deployments/{id}/breaches|canary|control-actions|rollback`), `AiQueryEndpoints.cs` 2 (recorded, `QUESTIONS.md:2021`), `AiEndpoints.cs` 3 (`PUT|DELETE /ai/key`, `/ai/preflight`), `CabEndpoints.cs` 2 (`POST .../agenda`, `.../attendees`; recorded as Q-182b), `AiSummaryEndpoints.cs` 1 (`:batch`), and single routes: `GET /sync/health`, `PATCH /teams/{id}`, `PUT /products/{id}/service`, `GET /trains/{id}/environments`, `GET /trains/{id}/attachments/manifest`, `POST /gonogo/{id}/conditions`, `GET /github-protection/decisions`, `GET /analytics/{m}/csv`, `GET|DELETE /export-jobs/{id}`, `GET /email/messages/{id}`, `POST /email/events`.
- Not orphans: 0 routes lack a literal in `tests/` (strict orphans = 0); 0 front-end calls hit an unmapped route (the one script hit, `api.ts:131`, is the interpolated `RunEndpoints.cs:53` route); 0 method mismatches.
- Fix recommendation: no code change needed for correctness. Record the list once (a "built API, no screen" table in `docs/HANDOFF.md` section 9) so Jira write-back and the approval-policy editor are not assumed shipped; `PATCH /teams/{id}` and `PUT /products/{id}/service` look like genuinely dead internal routes to confirm and remove.
- Effort: S (doc) / L (screens)   - Schema change: no   - Needs human decision: yes (which get a screen)

### LINK-16: Story status across roadmap, reviews and QUESTIONS (no Jira)
- Kind: story-status
- Evidence: table of all 228 keys at `the reviewer's scratch table (not committed)` (columns: mentions per document group, commit count, last commit, review files, claimed status).
  - **The clone is shallow** (`git rev-parse --is-shallow-repository` = true; 182 commits, 2026-12-04 to 12-20). Commit counts are therefore valid only for work since 12-04; "no commits" for REOS-1..156 and most of 161..219 is an artefact, not a finding.
  - **REOS-229, 230, 231: not mentioned anywhere** in the repo (docs, code, tests, commit subjects). REOS-228: one commit (2026-12-18), code in `Jobs/JobHandlers.cs:53-69`, `JobQueueRegistration.cs:23`, two test files, `QUESTIONS.md:2550` (Q-201o); Q-s15 says carried to Sprint 15; no review file.
  - **Docs that still say "not done" for a story another doc calls Done:** REOS-198 and REOS-226 (LINK-04).
  - **Review says not done, no later doc says otherwise:** REOS-201 (`REOS-201.md`, `-finish-A/B/D`: "stays In Review"; last commit 12-16), REOS-204 (`REOS-204.md`, `-finish.md`: "not done", needs a cloud account; last commit 12-16), REOS-220 (`REOS-220.md` not done; carried to Sprint 15). Epic reviews REOS-157/158/159/160/9/90 are gap reports and say the epics read "To Do" in Jira.
  - **Stories with commits since 12-04 and no review file:** REOS-172, 173, 191, 192, 199, 200, 202, 203, 205, 206, 221, 222, 223, 228 (their write-ups are sections of `QUESTIONS.md` instead; 169, 170, 171 have independent reviews).
  - **`docs/proposals/roadmap-stories.md` stops at Sprint 13**: its last status paragraph is 2026-12-04 ("All thirteen stories ... In Review"); Sprint 13 has a plan table and no status; REOS-210, 211, 220 to 228 (Sprints 14 and 15) appear nowhere in it; the title says "Sprints 8 to 13". The only record of Sprint 14's outcome is Q-s15 in `QUESTIONS.md`.
  - **`docs/HANDOFF.md`** is headed "Prepared: 25 October 2026" and section 10 says "Nothing is in flight" and lists REOS-117..122, 154 "In Review", REOS-102 "Ready", REOS-142 and 149..153 "To Do", and its appendix indexes 154 tickets with epics REOS-3..9 "To Do"; the file was last touched 2026-12-19 and its sections 1 to 4 do carry current numbers. Mixed-age content with one date.
  - **Keys named in `CLAUDE.md` Commands:** REOS-198 (Done per Q-s15; reviews say not done), REOS-204 (not done per its reviews; no closing statement anywhere), REOS-225 (Done per Q-s15), REOS-226 (Done per Q-s15; its review header says the line is not closed).
- Fix recommendation: add Sprint 13/14/15 status to the roadmap (or retitle it as closed history and name the document that replaces it); date-stamp HANDOFF section 10 or regenerate it; adopt one rule for where a story's closing statement lives.
- Effort: S   - Schema change: no   - Needs human decision: no

### LINK-17: `docs/QUESTIONS.md` has no status field; duplicates and answered-but-unmarked entries
- Kind: story-status
- Evidence (3207 lines, 648 Q-headed sections; classification is a text heuristic, list in `link/questions.csv`):
  - **382 sections end "Built to ..., say if wrong"** with no later mark that anyone read them; 146 carry a decision mark; 6 read as open questions: Q-009 (line 65, in fact "Built (a)"), Q-050h (514), Q-082b (811), Q-085a (859, a real unanswered question: uppercase or sentence-case section heads), **Q-222d (3038, "Open (legal): are the connectors sub-processors?")**, and the template itself.
  - **Answered in `DECISIONS.md` but the question does not say so:** Q-102b (line 1326; D54 "resolves Q-102b"), Q-102c (1329 and 1450; D55), Q-SAAS-2 (1379; D64).
  - **Duplicate ids:** Q-001 (template at line 6 and the real one at 13), Q-102c (1329, 1450 "update"), Q-166-load (1778, 1964 "update"), Q-202 (2400, 2428, 2470: steps 1 to 3).
  - **Out of order:** Q-198d and Q-198e (3183, 3193) come before Q-198c (3199); Q-226i sits inside a `<<< REOS-226d <<<` block.
  - **References to ids with no heading or inline definition:** `Q-1003` (`src/ReleaseMgmt.Web/src/deploy/DeploymentMonitor.tsx:26`), `Q-98f` (`src/ReleaseMgmt.Web/src/orchestration/Orchestration.tsx:24`), `Q-204x` (`tests/tools/test_infra.py:137`), `Q-0846b/d/e` (`docs/proposals/release-types-and-executive-analytics.md:156,164,185`; only `Q-0846` exists). Family references that resolve to lettered children and are fine: Q-035, Q-039, Q-048, Q-051, Q-090, Q-172, Q-201, Q-212 (`DECISIONS.md:106`).
- Fix recommendation: add a one-line `Status: open | built-to (awaiting) | answered (Dnn / date)` under every heading and an index table at the top generated by a script; fix the four dangling ids.
- Effort: M   - Schema change: no   - Needs human decision: yes (the 382 "say if wrong" items need an owner pass, or a rule that silence after N days is acceptance, as Q-signoff-auto did for sign-off)

### LINK-18: Raw SQLite connections that set a subset of the three PRAGMAs (rule 1 says every connection)
- Kind: decision-drift
- Evidence: `SqliteConnectionInterceptor.cs:16` sets all three for EF connections. Hand-made connections: `ExpandOnlyMigrator.cs:170-172` (writes upgrade scripts with `busy_timeout` only: no `foreign_keys=ON`), `Comms/WebhookUrlProtectionUpgrade.cs:27-29` (`busy_timeout`, then FK off/on around the rebuild, intended), `Backup/BackupRunner.cs:19-24,90,100` (`busy_timeout`; restore sets WAL), read-only without any: `Services/AuditChainService.cs:221`, `Residency/TenantRegionReader.cs:31`, `ExpandOnlyMigrator.cs:158`. `AnalyticsConnectionFactory.cs:40` documents why it omits WAL.
- Consequence: low. The only writer of consequence is the expand-only migrator; the scripts are DDL plus bookkeeping, and `upgrade_audit.py` runs the FK check itself.
- Fix recommendation: one `SqliteRaw.Open(path, readOnly)` helper that applies the documented set; add `foreign_keys=ON` in `ExpandOnlyMigrator.Execute`.
- Effort: S   - Schema change: no   - Needs human decision: no

### LINK-19: Runtime Postgres configuration keys are documented only in question logs and reviews
- Kind: config
- Evidence: `Db:Provider`, `Db:Postgres:ConnectionString`, `Db:Postgres:SchemaFile`, `Db:Postgres:Python` (`DbSettings.cs:9-31`, `PgSchemaMigrator.cs:21-29`). `grep "Db:Provider|Db__Provider|Db:Postgres|Db__Postgres"` over `docs/`, `infra/`, `README.md`, `CLAUDE.md`, `start.py`: hits only in `QUESTIONS.md` (3084, 3136, 3195), `reviews/REOS-198-finish.md`, `reviews/REOS-227.md`, and one sentence of runbook section 21. Not in the runbook's configuration section (4), not in `docs/TENANCY.md`, `docs/RESIDENCY.md` or `docs/HANDOFF.md`. Test-side variables (`REOS_TEST_PROVIDER`, `REOS_PG_DSN`, `E2E_DB`, `E2E_PG_DSN`) are documented consistently (`CLAUDE.md:60-61`, runbook 21-22, workflows).
- Per-tenant database vs shared: consistent. `docs/TENANCY.md:54-56` (pooled, shared database with RLS; a per-tenant database is a designed-not-built option via `Tenants.DatabaseRef`), `infra/` (one instance per region), `RESIDENCY.md:47`.
- Which database production runs: `RESIDENCY.md:5,54` "SQLite now; managed Postgres ... in the stack code", D66 "self-hosted stays on SQLite; the SaaS adds Postgres": consistent with each other, and with LINK-02 (the stack code does not yet switch).
- Fix recommendation: add the four keys to runbook section 4 and a "Running on Postgres" section (schema file, collation, backups by `pg_dump`, the SQLite-only CLI verbs from Q-224).
- Effort: S   - Schema change: no   - Needs human decision: no

### LINK-20: Two stale file names in proposals
- Kind: doc-link
- Evidence: `LiveRun.tsx` is named 12 times (`docs/proposals/redesign-coverage.md:140,144-149,171`, `docs/proposals/release-guide-gap-analysis.md:79,147,148`, `docs/QUESTIONS.md:1110`); no such file is tracked (the code is `src/ReleaseMgmt.Web/src/orchestration/RunPanels.tsx` and `Runbook.tsx`). `schema.pg.sql` (`docs/proposals/postgres-port-plan.md:102,156`, `QUESTIONS.md:1577`) describes a committed file; `tools/gen_pg_schema.py:4` says "The Postgres schema is never committed".
- Everything else the link script flagged resolves: shorthand paths (`Api/...`, `Infrastructure/...`), runtime files (`app.db`, `manifest.csv`, `appsettings.Production.json`), recommendations (`.github/dependabot.yml`, rejected by D39). 0 broken markdown relative links. Every file named in `CLAUDE.md` exists (all Commands targets, `.claude/commands/start-sprint.md`, `.claude/skills/start-sprint/SKILL.md`, `tools/regress.sh`, `docs/ui/tokens.css`, `docs/ui/mockups/`, the four "read before" docs, `docs/reviews/REOS-225.md`). Every workflow file named in a doc exists (6 of 6).
- Fix recommendation: replace the two names, or mark the two proposals as historical at the top.
- Effort: S   - Schema change: no   - Needs human decision: no

---

## Checked and fine
- Counts 143 / 573 / 120 / 1855 in `CLAUDE.md`, `README.md`, `HANDOFF.md:26,195`, `PROJECT_SCOPE.md:82`, both migrations, `patch_migrations.py`.
- Baseline + 001..038 reaches `schema.sql` exactly, including same-event trigger creation order (the property `CLAUDE.md` rule 1 cares about); upgrade 038's result pair equals the migrations in `src/`.
- EF migrations embed `db/schema.sql` by reference (no copy to drift); entities and model map are reproducible byte-for-byte from `gen_entities.py`; 143 = 143; no `DateTimeOffset` or `decimal` in `Entities.g.cs`.
- `analytics.pg.sql` is reproducible (`--check` current, run in CI in two workflows); metric names identical on both sides; `seed.db` is at the current schema.
- RLS policy table in `docs/TENANCY.md` is current.
- Stack: `net10.0` in all 9 projects; EF Core Sqlite 10.0.12; QuestPDF 2026.9.1; Sep 0.17.1; ClosedXML 0.105.1; Ical.Net 5.2.3; xUnit; no Testcontainers; ECharts ^6.1.0 through `echarts/core` + `SVGRenderer` only (`AnalyticsChart.tsx:2-10`), no `CanvasRenderer`.
- Ids: `Guid.NewGuid()` appears 7 times, none for a row id (temp files, worker and host ids, dev tag).
- No font files tracked; no `@font-face`; `SF Pro Text` appears only as a CSS family name in `tokens.css:6`.
- 0 hex / `rgb()` colours in `src/ReleaseMgmt.Web/src` outside the token files; 0 `type="checkbox|radio"`, 0 `role="switch|checkbox"`.
- 27 `MapPatch` routes: no body record has a `Status` property (`PatchGateBody` has `RequiredBeforeStatus`, a plan field).
- No secret values in `appsettings*.json`; schema columns are hashes (`TokenSha256`), prefixes, or timestamps (`SecretSetAt`, `SecretRotatedAt`).
- Vite proxy targets `127.0.0.1:6080`, as `CLAUDE.md` says.
- Public API: spec = catalog (40 operations), every catalog target is a mapped internal route, `PublicApiContractTests` fails on a stale committed spec.
- Nav, routes and module keys agree (LINK-14).

## Done well
- One definition of the schema everywhere: the migrations, the entity generator, the Postgres generator, the oracle and the upgrade test all read `db/schema.sql`; three of the derived artefacts have `--check` modes wired into CI.
- The upgrade chain is guarded twice (CHAIN 1-3 in every script, `upgrade_audit.py` plus `ExpandOnlyFrom` equality test) and really does reproduce file-order trigger creation.
- Every mapped route has a test literal; the public OpenAPI document is generated and pinned by a test.
- Empty catches are all typed and commented; there is no bare `catch {}` in `src/`.
- `parity_unproven.txt` may only shrink, and is empty.

## Unverified / needs runtime check
- LINK-01: that `dotnet publish` fails on the missing embedded file (inspection only; no dotnet or docker here). If MSBuild tolerated it, the host would still throw at the first Postgres analytics call.
- Whether the offboarding and backup e2e specs pass or fail on Postgres now that no spec is tagged `sqliteOnly` (LINK-05); needs the `e2e-postgres` run of the head commit.
- Whether a `Team` branch exists on the remote and equals `main` (this clone fetched `origin/main` only).
- Jira states for every key (out of scope here; the CSV is for the coordinator's comparison).
- Commit-based flags before 2026-12-04 (shallow clone).
- The QUESTIONS.md status column is a regex heuristic; the 6 "open" and the 3 "answered but unmarked" were read by hand, the other 639 were not.
