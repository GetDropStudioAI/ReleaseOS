# REOS-225: the xUnit suites run on SQLite or Postgres, chosen by one environment variable

Mode: test harness only. **No `db/schema.sql` change, no product code changed except two merge resolutions and one package pin (section 5).** The Postgres failures this exposes are **not fixed here**: they are REOS-226's list (section 3). Judgement calls are in `docs/QUESTIONS.md` Q-225 as "Built to ..., say if wrong".

## 1. What changed
| Piece | Where | What it does |
|---|---|---|
| The switch | `tests/Shared/TestProvider.cs` | `REOS_TEST_PROVIDER=Postgres` plus `REOS_PG_DSN` selects Postgres; anything else is SQLite, unchanged. Postgres without a DSN throws at start (no silent fall back). Linked into Infrastructure.Tests and Api.Tests. |
| `[SqliteOnlyFact("reason")]`, `[SqliteOnlyTheory("reason")]` | same file | Trait `Category=SqliteOnly`. On Postgres the test is reported **Skipped with `SqliteOnly: <reason> (skipped on Postgres, REOS_TEST_PROVIDER=Postgres)`**; the runner prints each one. Select them with `--filter "Category=SqliteOnly"`. |
| Raw SQL helper | `tests/Shared/RawSql.cs` | `?` to `@pN`, and on Postgres quotes the bare words that are schema identifiers (the first step of `tests/reference/dialect.py`). Nothing else is translated. |
| `TestDb` | `tests/ReleaseMgmt.Infrastructure.Tests/TestDb.cs` | One handle per isolated database (SQLite: file path; Postgres: database name): `Context`, `Factory`, `Settings`, `Open`, `Run`, `CreateMigrated`, `CloneTemplate`, `Drop`, `ThrowsRule`, `IsRuleViolation` (uses the host's own `DbRules`). |
| Fixtures | `TriggerSuiteFixture`, `SecretsKit`, `RunScenarioAcceptanceTests`, and the 26 places that built a context by hand | Migrate or generate once, seed once, clone per test. |
| Api host | `ApiFactory.OpenDb()`, `PgTestDb.RawConnectionString`, `LifecycleContractTests.UserId/Sql/Scalar` | The step-1 seam (`PgTestDb`, template database per process) is kept; the three helpers that hundreds of tests share now work on either provider. |
| Docs | `CLAUDE.md` (one command line), `docs/QUESTIONS.md` Q-225, this file | |

How a test gets its database: the fixture builds one **template** (migrated or generated schema plus the seed rows), and each test gets a copy. SQLite: a file copy, as before. Postgres: `CREATE DATABASE ... TEMPLATE`. Databases are dropped when the fixture is disposed and again at process exit.

## 2. Cost of isolation (measured on this container: 4 cores, local Postgres 16, `fsync=off`)
| Step | Postgres | SQLite |
|---|---|---|
| Template: generate schema (`tools/gen_pg_schema.py`) and apply 143 tables, 576 triggers | about 0.5 s, **once per test process** (the generated text is cached) | EF `Migrate()`, once per fixture, as before |
| One test's database | **about 30 to 40 ms** (`CREATE DATABASE ... TEMPLATE`, 17 MB template, measured with `\timing`) | a file copy |
| Dropping it | about 15 to 20 ms (`WITH (FORCE)`) | the folder goes with the fixture |
| Whole Infrastructure.Tests run | **54 to 56 s** | 6 m 52 s to 9 m 48 s (this container spends more kernel than user time on the SQLite run, 15 m against 12 m of CPU in a 9 m 49 s wall run; the Postgres run does not write the same files) |
Schema-per-test was not built: it would re-run the 576-trigger DDL for every test (hundreds of milliseconds against tens). With `fsync=off` the clone is cheaper than on a durable server; expect more on CI.

## 3. First full run on Postgres: Infrastructure.Tests
Command: `REOS_TEST_PROVIDER=Postgres REOS_PG_DSN=postgresql://postgres@localhost:5432/reos_test dotnet test tests/ReleaseMgmt.Infrastructure.Tests -c Release`.

| Run | Failed | Passed | Skipped (SqliteOnly) | Total |
|---|---|---|---|---|
| SQLite (default), run alone (also after the last change) | **0** | 1000 | 0 | 1000 |
| SQLite, in the full solution run (parallel with Api.Tests) | 1 (`JobQueueTests.The_heartbeat_extends_the_lease...`, a 5 s wait under CPU load; passes alone, 27 of 27 in the class) | 999 | 0 | 1000 |
| Postgres, raw SQL unquoted (the very first run) | 649 | 295 | 45 | 989 |
| Postgres, identifiers quoted by the harness | 126, then 103 | | 45 | 989 |
| **Postgres, final harness** (two runs) | **98 and 99** (one job-queue test is timing dependent) | **841 and 840** | **50** | **989** |

(989 against 1000: a skipped Theory is one case, not one per row.)

The first run was 100 % failure of anything that touches a raw statement: Postgres folds `Users` to `users`, and the generated schema quotes `"Users"`. The harness now quotes schema identifiers; everything below is a genuine difference.

**The 98 failures by area** (test classes in parentheses):
| Area | Failed | Cause |
|---|---|---|
| Deployment control and telemetry (`DeploymentControlTests`, `TelemetryTests`) | 29 | `printf('%064d', n)` in the seeding SQL: 45 of the failing statements across the suite (it also drives `ApprovalTests`, `AuditChainTests`) |
| Sync (`SyncPollerTests`, `WritebackOnQueueTests`, `ServiceNowWritebackTests`) | 16 | 13 are Npgsql `could not determine data type of parameter` (untyped parameter in a `COALESCE`/`||`), 8 `group_concat`, a few `syntax error at end of input` |
| Rule triggers (`ApprovalTests`) | 13 | `printf` |
| Rule triggers, the oracle port (`TriggerSuiteTests`, 12 of its scenarios) | 12 | `sqlite_master` (5: the "triggers exist" probes), `printf` (2), `syntax error at or near 'default'` (2), `PRAGMA` (1), and **one real rule difference**: `Versions_link_releases_one_place_per_type...` expects the message to contain `UNIQUE`; Postgres reports `23505 duplicate key value violates unique constraint "UX_Trains_VersionSlot"` for a unique **index** (the host maps this through `DbRules`; the raw-SQL check in the port does not) |
| Offboarding, exports, PDF (`OffboardingTests`, `ExportRetentionTests`, `PdfExportWorkerTests`) | 11 | `sqlite_master` (7), `group_concat` (7 across), one `ExportNotDownloadable`, one string difference |
| Job queue (`JobQueueMultiWorkerTests`) | 5 | **Real**: `Could not claim a job: A finished job cannot be reopened` (4) and `Assert.All` on the claimed ids (1) when several workers race: the claim/finish trigger ordering or the claim statement behaves differently under concurrent Postgres sessions. Needs a look, not a translation |
| AI allowance (`AiAllowanceTests`, `AiAuditTests`) | 4 | `syntax error at end of input`, two value differences (a 10 against 35 count, one `InRange`) |
| PIR after rollback | 3 | `json_extract` |
| Webhook URL protection | 2 | `PRAGMA` and one count difference |
| Audit chain | 2 | `printf` |
| CAB | 1 | syntax |

Causes across the 98: SQLite functions or syntax in test SQL (`printf` 45, `group_concat` 8, `sqlite_master` 7, `json_extract` 3, `PRAGMA` 2) about 65; untyped parameters 13; real behaviour differences 8 (the five job-queue races, the unique-index message, an allowance count, a webhook count); the rest unclassified syntax. Most of the first group are the tests' SQL, not the product; REOS-226 decides which.

**Skipped, loudly (`SqliteOnly`)** in Infrastructure.Tests: 50 tests in `ExpandOnlyMigratorTests` (7), `SchemaContractTests` (6), `ExportOnQueueTests` (6), `BackupTests` (5), `PersistenceConventionTests` (4), `AuditChainTests` (4), `AuditQueryPlanTests` (2), `DbRulesTests` (2), `TenantSecretsTests` (2), `RestoredDatabaseStartupTests` (2), `UpgradeScriptTests` (2), `OnlineMigrationGuardTests` (2), `BackupBusyTests` (1), `PdfExportWorkerTests` (2), `SyncServiceTests`, `Microsoft365Tests`, `GitHubAppTests` (1 each). Each carries its reason (SQLite file copy or backup, PRAGMA, EXPLAIN QUERY PLAN, the SQLite migrations and upgrade scripts, `db/analytics.sql`, reading the database file to prove no secret is in it).

## 4. Api.Tests
SQLite (default): **1707 passed, 0 failed** (1 h 18 m in this container, run before the helper change); after it, a 84-test sample of the files touched (lifecycle contract, audit, seed and admin, release identity, upgrade path, plan structure) passed 84 of 84.

On Postgres the host starts on its own cloned database (`PgTestDb`, step 1). Helpers that opened `ApiFactory.DbPath` directly could not work: `UserId`, `Sql`, `Scalar` in `LifecycleContractTests` are used by about 300 tests and are now provider neutral through `ApiFactory.OpenDb()`. A static scan marked the tests that still open the file directly as `SqliteOnly` (about 115). **The Api run on Postgres is not complete**: see the result block at the end of this section.

**Result of the time-boxed run** (45 minutes, then stopped: the host start on Postgres plus the volume does not fit; no summary line was printed, the counts are from the per-test lines): **709 passed, 98 failed, 38 skipped (`SqliteOnly`) of the 845 tests that had finished**; about half of the 1707 had not run. Causes of those 98: `syntax error at or near ...` 47 (SQLite syntax in test SQL, for example `INSERT OR`, `datetime(...)`), `group_concat` 17, `ProviderNotSupportedException: Analytics (db/analytics.sql) is not available on Postgres yet` 7 (the host's own answer, correct), value differences 9, `json_extract` 4, `ifnull` 2, a collation (`NOCASE`) 2. An earlier run (before the shared helpers were made neutral and before the inotify limit was raised) was 1205 failed, 353 passed, 125 skipped in 12 m 33 s, almost all harness: do not use it.

Marking of Api tests is by static scan plus the evidence of those runs, so it can still miss a test that reaches the file through a helper in another file (`Sso/SsoWorld.Dump` is one); such a test fails on Postgres with `SqliteException ... no such table`, which is how to find it.

## 5. Merge and pins
- `git merge origin/main` into `reos-finish-198a`: conflicts in `src/ReleaseMgmt.Api/Program.cs` (kept both: the Postgres schema path when `dbSettings.IsPostgres`, else `UpgradeGuard` with the `AheadOfThisBuild` branch, then `MigrateAsync`) and `src/ReleaseMgmt.Infrastructure/Backup/BackupService.cs` (the Postgres "not supported" alert added before main's bare block; `BackupOrThrowAsync` is now `async`).
- `Microsoft.Bcl.Cryptography` 10.0.16 pinned in `Infrastructure.csproj` (NU1903), as `Api.csproj` already does.
- `dotnet build ReleaseMgmt.sln -c Release --no-incremental`: 0 warnings, 0 errors.

## 6. Not done
- **The failures in section 3** (REOS-226). Nothing in the product was changed to make a Postgres test pass.
- A clean Api.Tests run on Postgres (section 4), and making the remaining `SqliteOnly` Api tests neutral (they need `RawSql` in their own file-local helpers).
- A CI job for the Postgres track. The command is in `CLAUDE.md`.
- Crash cleanup: a killed test process leaves `reos_it_<pid>_*` and `reos_api_<pid>_*` databases; drop them with `psql -c "drop database ... with (force)"`. Not swept automatically (it could drop a concurrent run's database). The test host did not always run the process-exit drop in this container (about a dozen per Infrastructure run were left), so clean up between runs.
- This container's `fs.inotify.max_user_instances` is 128: the Api host on Postgres keeps more hosts alive at once and failed with `The configured user limit (128) on the number of inotify instances has been reached` (1025 of the first run's 1205 failures). It was raised to 2048 for the later run (`sysctl`, container only, not part of the repository). CI runners have a higher default.
