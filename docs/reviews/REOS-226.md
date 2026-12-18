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
