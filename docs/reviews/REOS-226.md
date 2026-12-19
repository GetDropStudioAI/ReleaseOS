# REOS-226: the Api suite on Postgres, triaged by root cause

**Written:** 2026-12-18, branch `reos-s14-226` (starts from `reos-finish-198a` + `origin/main`). **Story state:** REOS-198's open line ("full app regression green on Postgres") is **not closed**; this pass cuts the failures and names what is left.
**Evidence marks:** **[V]** ran in this session; **[J]** judgement. Postgres 16 local cluster, `REOS_PG_DSN=postgresql://postgres@localhost:5432/reos_test`, `REOS_TEST_PROVIDER=Postgres`, `dotnet test tests/ReleaseMgmt.Api.Tests` (1,707 tests, one process).

## 1. Counts

| Run | Passed | Failed | Note |
|---|---:|---:|---|
| 0. as merged (no environment change) | 292 | 1,415 | 1,209 were `inotify` instance exhaustion in the container, not the app [V] |
| 1. `fs.inotify.max_user_instances=8192` | 438 | 1,269 | 867+30 were Postgres `too many clients` (default `max_connections=100`; one cloned database per host) [V] |
| 2. `max_connections=3000`, test-side SQL shim (3 central helpers, section 3) | **1,450** | **257** | 2 h 42 m [V] |
| 3. + `EF.Functions.Like` becomes `ILIKE` on Postgres (product fix) | **1,453+** | **254 or fewer** | the 3 `AuditTests` it fixes re-run green; the rest of the suite was not re-run (2 h 42 m per run) [V for the 3, J for the total] |

The "619" of `REOS-198.md` does not reproduce: the first run in this session had two environment causes (above) that hid everything else. SQLite (`dotnet test`, whole solution) stays green: see section 5.

## 2. Triage of the 257 failures of run 2 (grouped by root cause)

| # | Root cause | Tests | Where it lives | Fixed here? |
|---|---|---:|---|---|
| 1 | Test SQL uses `INSERT OR IGNORE/REPLACE` and `PRAGMA`/`BEGIN` (SQLite statements) | ~53 + 3 + 2 | test helpers | no: test-side (REOS-225 harness) |
| 2 | Test SQL concatenates with `\|\|` inside a helper that the shim does not rewrite (`ImportExportTests`) | ~50 | test helper | no: test-side |
| 3 | Tests that still open the SQLite file (`SqliteConnection(f.DbPath)`, `ReleaseIdentityTests`, `SessionEndAndSignInTests`, `SecretsTests`, ...) | ~30 | test helpers | no: test-side |
| 4 | `CommDispatchTests` fake renderer reads the SQLite file, so the host answers 500 | ~41 (22 + 19) | test fake (`FakeRenderer`) | no: test-side |
| 5 | Analytics (`db/analytics.sql` is SQLite SQL) answers 501 `NotSupportedOnProvider` on purpose | ~25 (`ScheduledReport`, `CabMinutes`, `ExecDigest`, `Leadership`, `EndpointRoleMatrix` 2, `Mcp`, `Secrets` 1) | product | no: REOS-198 step 3, a port of 24 metrics, not a fix |
| 6 | Tests assert a `SqliteException` for a trigger abort; Postgres raises `PostgresException` (`Assert.Throws<SqliteException>`) | ~14 | test assertions | no: test-side |
| 7 | SQLite-only SQL functions in test SQL: `group_concat` (one-arg), `json_extract`, `json_array_length`, `ifnull`, `printf`, `strftime` | ~28 | test SQL | no: test-side |
| 8 | **`EF.Functions.Like` is case-insensitive on SQLite, case-sensitive on Postgres** (audit `action` filter, service-catalog search) | 3 | **product** (`AuditQueryService`, `ServiceCatalogService`) | **yes** |
| 9 | `collation "nocase" does not exist` in one test's SQL | 1 | test SQL | no |
| 10 | Remaining one-offs (workbook of the module-on metrics, `OffboardingApiTests` tenant export, a job-queue reopen, a sealer race count) | ~6 | mixed, not yet separated | no |

Reading of the table: **of 257 failures, the product defects found are rows 5 (known, deliberate 501) and 8 (fixed)**. Everything else fails inside test code that was written against SQLite, which is the step-2 harness work, not the app. [J: groups 1 to 4, 6, 7 and 9 are assigned by their failing frame, not each re-run.]

## 3. What changed

- `src/ReleaseMgmt.Infrastructure/Persistence/Postgres/PostgresSupport.cs`: `PgGlobRewriter` also rewrites `EF.Functions.Like` (2 and 3 arguments) to Npgsql's `ILike`, so the two services that filter by `LIKE` keep one spelling and behave as on SQLite. Case-insensitivity is ASCII-only on SQLite and full on Postgres: a superset, not a regression.
- Merge of `origin/main` (conflicts in `Program.cs`, `BackupService.cs` resolved as the work order says; `Microsoft.Bcl.Cryptography` 10.0.16 pinned in Infrastructure).
- Test harness, minimum to get past the first line of test code: `ApiFactory.PgDb`, and `PgTestDb.Rewrite/Scalar/NonQuery` (quotes PascalCase identifiers, `$p` to `@p`, `INSERT OR IGNORE` to `ON CONFLICT DO NOTHING`, `group_concat`/`ifnull`), used by `LifecycleContractTests.UserId/Sql/Scalar`. **This overlaps the REOS-225 harness work and can be dropped in favour of it**: it is 60 lines in two test files.

## 4. Environment findings (not code)

- Container `fs.inotify.max_user_instances` was too low for 1,700 hosts: 1,209 false failures. `sysctl -w fs.inotify.max_user_instances=8192`.
- Postgres `max_connections` must exceed hosts in flight times the pool (`MaxPoolSize=12` in `PgTestDb`): used 3000, `fsync=off` for speed. CI should do the same or lower `MaxPoolSize`.
- One Api-suite run on Postgres takes 2 h 42 m locally (cloned database per host); chunking by class is advisable.

## 5. What remains

1. REOS-225's harness: the ~180 test-side failures above (rows 1 to 4, 6, 7, 9).
2. Row 5, analytics on Postgres (REOS-198 step 3).
3. A full re-run after (1) to see what the SQLite-spelled tests hide; product-side causes beyond the `LIKE` one may still be behind them.
4. Open: string `Contains/StartsWith` filters translate to case-sensitive `LIKE`/`strpos` on Postgres; not audited here (they pass in the 1,453 that ran, so no test covers a case-difference).

Verification [V]: `dotnet build` 0 warnings; whole-solution `dotnet test` on SQLite green (Api 1,707, Infrastructure 1,000, Domain 736, DrDrill 8, PostgresSpike 1 run + 58 skipped without `REOS_PG_DSN`).


---

# Round 2 (2026-12-19, branch `reos-s14-226b`): the Api suite on Postgres, to zero failures

**Evidence marks:** **[V]** ran in this session. Local Postgres 16 (`max_connections=3000`, `fsync=off`), `fs.inotify.max_user_instances=8192`, `REOS_TEST_PROVIDER=Postgres`, the Api project run in 4 slices of classes (+1 small slice of 4 classes the slicer missed). No `db/schema.sql` change, **no shipped-code change**: every failure of this round was test-side or a documented by-design 501.

## Counts per slice [V]

| Slice (classes) | Round-1 reference | First run of this round | Final run |
|---|---|---|---|
| 1 `AdvisoryTests` to `CloseoutTests` (476 cases) | not split | 441 pass, 23 fail, 12 skip | **449 pass, 0 fail, 27 skip** |
| 2 `CommDispatchTests` to `ImportExportTests` (397) | not split | 331 pass, 33 fail, 33 skip | **359 pass, 0 fail, 38 skip** |
| 3 `InboundWebhookTests` to `ReleaseIdentityTests` (363) | not split | 340 pass, 10 fail, 13 skip | **341 pass, 0 fail, 22 skip** |
| 4 `ReleaseModelExchangeTests` to `WorkspaceTests` (435) | not split | 431 pass, 3 fail, 1 skip | **432 pass, 0 fail, 3 skip** |
| 5 `SamlResponseValidatorTests`, `ScimTests`, `TenantOidcSignInTests`, `TenantSamlSignInTests` (93) | not split | n/a | **93 pass, 0 fail, 0 skip** |
| **Api total** | 1,450 pass, 257 fail (115 more were `SqliteOnly`-skipped) | | **1,674 pass, 0 fail, 90 skip** |

"First run" is the first full slice run after the harness work below and before the iteration on what it exposed (the 115 file-opening tests were already un-skipped then, which is why a few more tests run than in round 1). The 90 skips are the by-design set below, **nothing else**. On SQLite the same build: Api **1,775 pass, 0 fail, 0 skip**; Infrastructure 1,065; Domain 736; `test_schema.py` 1,855 [V].

## What the 257 + 115 were, and what fixed them

| Round-1 cause | Fix |
|---|---|
| 1, 2, 7, 9: SQLite-only SQL in test helpers (`INSERT OR IGNORE/REPLACE`, `PRAGMA`, `group_concat`, `json_extract`, `json_array_length`, `ifnull`, `printf`, `strftime`, `char`, `hex(CAST AS BLOB)`, `COLLATE NOCASE`, `DROP TRIGGER`, test `CREATE TRIGGER`) | one translator in `tests/Shared/RawSql.cs`, used by every raw-SQL helper; pure function, proved by `RawSqlTranslatorTests` |
| 3: tests that opened the SQLite file (115 were skipped, not failing) | `ApiFactory.OpenDb()`, `RawSql.Tables/Columns/ForeignKeyTargets/Rows`, `ApiFactory.DatabaseHolds(...)` ("no byte of the database holds the secret": the file and WAL on SQLite, every value of every table on Postgres) |
| 4: `CommDispatchTests`/`AuthzScanTests` fake renderer read the SQLite file | the fake takes the host and uses `OpenDb()` |
| 6: `Assert.Throws<SqliteException>` | `DbAssert.Throws` (any `DbException`, message also carries the SQLite wording of the constraint kind) |
| 8: `EF.Functions.Like` case | already fixed in round 1 |
| 5: analytics 501 | not ported (see below); crawls that touch it accept the 501, features built on it are `SqliteOnly` by design |
| 10: one-offs | trigger names carry a `tNNN_` prefix on Postgres (`DROP TRIGGER` finds them); `Holidays` upsert key is `(WorkspaceId, Day)`; `IFNULL(int,'')` rewritten as `COALESCE(CAST(.. AS TEXT),'')`; `json_extract(..)=1234` as `CAST(.. AS INTEGER)`; row-order-dependent fingerprints sort their rows; the audit-chain CLI leg asserts the REOS-224 refusal on Postgres; the dev-copy-restored-in-production test points both hosts at one Postgres database |

## What stays `SqliteOnly`, by design (81 tests, 90 skipped cases) [V]

Listed with `dotnet test --filter "Category=SqliteOnly"`; each attribute carries its reason. **78 depend on `db/analytics.sql`**, which is not ported (instruction: do not port it): `ExecutiveAnalyticsTests` 9, `ExecutiveCrossCheckTests` 9, `AnalyticsTests` 3 (the SQLite seed fixture); `ExecDigestApiTests` 14, `LeadershipApiTests` 5, `CabMinutesAndMetricsTests` 14, `CabQaTests` 1, `ScheduledReportApiTests` 1, `ReportExportTests` 1, `OverviewTests` 1, `PilotDressRehearsalTests` 1 (they call a metric endpoint or build a digest/page/report from the metrics); the **evidence-pack** cases, which embed the metric snapshot: `PdfExportTests` 9, `ReleaseIdentityTests` 5 (3 evidence pack + 2 workbook), `GitHubApiTests` 3, `ExportQualityTests` 2 (theory cases split into their own fact so the other kinds keep running). **3 are not analytics:** `UpgradePathTests` (applies the SQLite upgrade scripts), `OffboardingApiTests` end to end (the tenant export, Q-224d), `DeliveryOnQueueTests` backup job (the built-in backup copies the SQLite file; Postgres takes none). Tests that touch analytics only in one assertion (role matrix, isolation crawl, secrets crawl, public read surface, MCP tool call, CAB-module-off) are **not** skipped: on Postgres they assert the 501. Porting `analytics.sql` removes the 78; this does not meet the story's "no test skipped" for them until then (Q-226a).

## What is not done

- The **Infrastructure** suite on Postgres (88 failing for test-side SQL per Q-224f) was not worked in this round; the order named the Api suite. `RawSql` is shared, so most of it should now be one run away, but it is **not run or claimed**.
- Analytics on Postgres (the 78 above).
- Concurrency-sensitive tests ran once per slice here, not repeatedly: a flake hunt on Postgres has not been done.

---

# Round 3 (2026-12-19, branch `reos-s14-226c`): the Infrastructure suite on Postgres, the CI workflow, the skip list

**Evidence marks:** **[V]** ran in this session. Local Postgres 16 (`max_connections=3000`), `fs.inotify.max_user_instances=8192`, `REOS_TEST_PROVIDER=Postgres`. No `db/schema.sql` change; no shipped code changed (test helpers and one workflow only), so the Api project was not re-run on SQLite; it was re-run on Postgres because the shared `RawSql` changed.

## Counts per project on Postgres [V]

| Project | Before (this session's first run, base `8835a5c`) | After |
|---|---|---|
| Infrastructure (1,055 listed) | 960 pass, **33 fail**, 61 skip (REOS-224's note said about 88) | **992 pass, 0 fail, 63 skip** |
| Api (non-Load, 1,702) | 1,674 pass, 0 fail, 90 skip (round 2, different slicing) | **1,621 pass, 0 fail, 81 skip** (one process, 2 h 5 m) |
| Domain (736) | no database | 736 pass, 0 fail, 0 skip (same on both providers) |
| DrDrill (8) | takes no provider (rehearses SQLite file recovery) | 8 pass, 0 fail, 0 skip, same with the variable set |

SQLite, unchanged and green: Infrastructure 1,066, Domain 736; `dotnet build ReleaseMgmt.sln -c Release --no-incremental` 0 warnings. (Listing counts differ by provider only because a skipped theory is listed as one test.)

## The 33 Infrastructure failures and what fixed them

| Cause | Tests | Fix (all test-side; none was a shipped-code defect) |
|---|---:|---|
| `sqlite_master` read in trigger-suite assertions (trigger counts, table lists) | 7 | `RawSql.ToPostgres` rewrites `sqlite_master` into a catalog view over `information_schema.tables`, `pg_trigger` (the `tN_` prefix stripped: one Postgres trigger per `db/schema.sql` trigger, 577) and `pg_indexes` |
| `pragma_table_info(...)` (name, type, notnull, dflt_value, pk) and `pragma_index_info(...)` | 2 | rewritten to subqueries over `information_schema.columns` / `pg_index`; the "fill a row by column type" tenant-move case also drops CHECKs, sets `session_replication_role=replica` and `ENABLE ALWAYS` on the tenant-move triggers (the three PRAGMAs it needs on SQLite) |
| `x IS NOT 'default'` (SQLite's null-safe compare) | 2 | `IS [NOT] <value>` becomes `IS [NOT] DISTINCT FROM` |
| UNIQUE violation text: Postgres says "duplicate key value ...", the test expects SQLite's "UNIQUE" | 1 | `TestDb.IsRuleViolation` runs the message through `DbAssert.Normalise` |
| `(? IS NULL OR Kind=?)`: Postgres cannot type a bare parameter | 13 (`SyncPollerTests`) | the test spells `CAST(? AS TEXT) IS NULL` (valid on both) |
| `TenantProvisioningTests` built its own SQLite context and read it with raw unquoted SQL | 8 | the factory is `TestDb.Context(path)`, the scalar helper binds through the provider-aware `Bind` |
| `WebhookUrlProtectionUpgrade` is the SQLite startup upgrade of a legacy table | 2 | `SqliteOnly`, by design (below) |

## A product defect the first CI run found: the audit sealer on Postgres [V]

`AuditChainTests.Writers_are_not_held_up_and_the_chain_is_whole_when_sealing_runs_beside_them` failed once on the GitHub runner (one row left unsealed) and never locally. Cause: Postgres draws an audit `Id` when the INSERT runs and commits later, so a row with a lower Id can still be in flight when a higher one is committed and sealed. The sealer reads `Id > head`, so it never seals the slow row, and verification reports it as "added behind the chain" for good. SQLite cannot do this (one writer). Fix, Postgres only: after its advisory lock the sealer takes `LOCK TABLE "AuditEvents" IN SHARE ROW EXCLUSIVE MODE NOWAIT`; if a writer is mid-transaction it looks again up to 4 more times 25 ms apart and otherwise skips the pass (the timer and the commit signal come back). Cost: a new audit INSERT waits for the sealer's one short batch. A new deterministic test (`A_row_still_in_flight_holds_back_the_rows_after_it_and_the_chain_stays_whole`) holds a slow transaction open and fails without the fix. An xid-snapshot version of the fix was tried and dropped: the snapshot's xmin is cluster-wide, so a transaction in any other database held sealing back.

## Every remaining skip on Postgres, with its reason [V]

**Infrastructure: 63 skipped cases, all by design** (the SQLite file, SQLite SQL or SQLite's catalog is the thing under test; Postgres has its own oracle or answers `NotSupportedOnProvider`):

| Cases | Reason | By design? |
|---:|---|---|
| 8 + 1 + 1 | analytics (`db/analytics.sql`, SQLite SQL, not ported by instruction): `SqliteAnalyticsConnectionFactory`, evidence pack render, report render | **by design until REOS-198 step 3** |
| 7 | the expand/contract migrator rewrites the SQLite schema | by design |
| 7 + 2 | tenant deletion, purge, archive and export read the SQLite catalog; on Postgres they stop with `NotSupportedOnProvider` (covered by `The_export_the_deletion_and_the_purge_are_provider_aware`) | by design (Q-224d) |
| 6 | the EF-migrated SQLite database is compared with `db/schema.sql` (Postgres: `tests/reference/test_parity.py`) | by design |
| 5 + 4 + 2 + 2 + 1 | the SQLite file backup (`BackupRunner`, online backup, restored file, locks and WAL) | by design |
| 4 | the model is built on SQLite in memory | by design |
| 3 | reads the SQLite file's bytes to prove no secret is in it | by design here; the Api suite proves the same on Postgres (`DatabaseHolds`) |
| 2 + 2 | online-migration guard reads the SQLite migration history; the SQLite `db/upgrades` scripts | by design |
| 2 | SQLite exception mapping on an in-memory database | by design (the Postgres mapping is `DbRules`, covered by the trigger suite) |
| 2 | `EXPLAIN QUERY PLAN` is SQLite syntax | by design (Postgres plan: the REOS-198 oracle) |
| 2 | `WebhookUrlProtectionUpgrade`, the SQLite startup upgrade of a legacy table | by design |

**Api: 81 skipped cases (non-Load run).** 78 are analytics (the 24 metrics, executive and leadership pages, digest, scheduled reports, evidence pack, workbook, CAB metrics): **by design, and the only skips that are a real gap in the product on Postgres**, because `db/analytics.sql` answers 501 `NotSupportedOnProvider` until it is ported (not ported here, by instruction). 3 are by design: the SQLite upgrade scripts, the built-in SQLite backup, the tenant export.

**Not by design (to be removed, not defended):** none in Infrastructure or Api other than the 78 + 9 analytics cases above, which are by design only while the port is outstanding. Nothing is quarantined; no test was skipped to get green except the two webhook-upgrade tests, whose subject does not exist on Postgres.

## Not done

- Analytics on Postgres (the 78 Api and 10 Infrastructure cases above).
- The new CI workflow (`.github/workflows/dotnet-postgres.yml`) is written and passes `tests/tools/test_workflows.py` but has **not run on GitHub**; its first run may show runner-specific problems (Postgres start-up, timing). It is non-gating.
- Flake hunt on Postgres beyond the audit sealer (each suite ran once per provider; the Api counts above were measured locally **before** the sealer change; the CI run of this branch re-ran them in chunks: api-1 and api-3 green, api-2 showed 3 failures, all from this round's own `IS [NOT]` translation rewriting text inside SQL string literals (fixed: it now skips literals). SQLite after the sealer change: Api 1,711 pass, Infrastructure 1,066 pass).

