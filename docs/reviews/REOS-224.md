# REOS-224: SQLite-isms in shipped code (src/), found and fixed or made loud

**Written:** 2026-12-18, branch `reos-s14-224b`. **Evidence marks:** **[V]** ran in this session; **[J]** judgement. Judgement calls are in `docs/QUESTIONS.md` Q-224a to Q-224f.
Scope: `src/` only. `db/schema.sql` and `db/analytics.sql` are untouched (analytics is REOS-198 step 3).

## 1. Method

1. Grep of `src/` (Migrations excluded) for `sqlite_master`, `PRAGMA`, `datetime('now')`, `strftime`, `json_extract`, `json_array_length`, `group_concat`, `printf`, `ifnull`, `GLOB`, `COLLATE NOCASE`, `INSERT OR IGNORE/REPLACE`, `last_insert_rowid`, `rowid`, `SqliteException`, `Microsoft.Data.Sqlite`, plus raw-SQL entry points (`FromSql`, `ExecuteSql`, `SqlQuery`, `CreateCommand`) and exception-text tests (`Message.Contains("UNIQUE")`). 94 + about 60 lines, each read. [V]
2. The Infrastructure suite on Postgres (1,040 tests, one minute): it finds what a grep cannot (code that is correct SQL but relies on SQLite's single writer). [V]

## 2. Findings

| # | Where | SQLite-ism | Result |
|---|---|---|---|
| 1 | `GitHubProtectionDecisionService`, `EmailDelivery` (+ `WorkspaceMembersService`, `SubscriptionService`) | a UNIQUE race decided by `Message.Contains("UNIQUE")`; Postgres says "duplicate key value violates unique constraint" | **fixed**: `DbRules.IsUniqueViolation`; test fails if the text test returns |
| 2 | `AiAllowanceService`, `AiActionService.SettleAsync` | cap check relied on `BEGIN IMMEDIATE`; on Postgres 21 calls passed a 10-call allowance | **fixed**: advisory lock per workspace (reserve, release, settle, grant) |
| 3 | `JobQueueService.ReclaimExpiredAsync` | "reclaimed once" relied on the single writer; 4 hosts wrote 4 `LeaseExpired` audit rows | **fixed**: same advisory lock as the claim |
| 4 | `ExportService.ClaimNextAsync`, `CompleteAsync`, `FailAsync` | read oldest Queued then start it: two workers started one job | **fixed**: advisory lock (claim; per job for finish) |
| 5 | `Program.cs` `residency-audit` | read a SQLite file; on Postgres it found none and **skipped the tenant check silently** | **fixed**: `TenantRegionReader` reads the database the host runs on; unreadable is a finding |
| 6 | `Program.cs` `restore`, `verify-audit`, `migrate --expand-only` | SQLite-file verbs run against a Postgres host reported "no database" | **loud**: say why, exit 2 |
| 7 | `PgSchemaMigrator` | text ordering differs by database collation (SQLite is bytes) | **loud**: warning at every start (Q-224e) |
| 8 | `OffboardingService` export, deletion, purge; `TenantArchive`, `TenantDataMap` (`sqlite_master`, PRAGMA, in-memory SQLite) | SQLite catalog | already `ProviderNotSupportedException`; **test added** on both providers |
| 9 | `BackupService`/`BackupRunner` | file copy | already a SyncAlert per start, no backup taken; unchanged |
| 10 | `WebhookUrlProtectionUpgrade`, `UpgradeGuard`, `ExpandOnlyMigrator` | SQLite upgrade scripts | not run on Postgres (it starts from the generated schema); unchanged |
| 11 | `AnalyticsSql`, `AnalyticsService`, `GateAgeMap`, `PirDueMap` (`strftime`, `Microsoft.Data.Sqlite`) | db/analytics.sql | **not touched** (REOS-198 step 3); 501 on Postgres; an evidence pack is a Failed job + alert, test added |
| 12 | `AuditQueryService` (`sqlite_master`), `JobQueueService` (`FOR UPDATE`), `ReadSnapshot`, `Health` | already branch on `IsNpgsql()` | none |
| 13 | `COLLATE NOCASE` columns (Email, Slug, Handle) | case-insensitive equality | already `citext` + typed parameters (REOS-198); none |
| 14 | `EF.Functions.Glob`, `EF.Functions.Like` | SQLite functions | already rewritten (`app_glob`, `ILike`); none |
| 15 | `string.Contains`/`StartsWith` in queries | case sensitivity | the same on both (`instr`/`strpos`); none |

## 3. Counts [V]

| Suite | Provider | Passed | Failed | Skipped |
|---|---|---:|---:|---:|
| Domain | SQLite | 736 | 0 | 0 |
| Infrastructure | SQLite | 1,060 | 0 | 0 |
| Api | SQLite | 1,712 | 0 | 0 |
| `tests/reference/test_schema.py` | | 1,855 | 0 | |
| Build `-c Release --no-incremental` | | 0 warnings, 0 errors | | |
| Infrastructure | Postgres, before (base `de234a5`, first run of this session) | 884 | 104 | 50 |
| Infrastructure | Postgres, after | 891 + the fixes below (last full run, before the last 3 test additions) | 88 | 61 |
| Api | Postgres, after (2 h 45 m) | 1,301 | 272 | 115 (SqliteOnly) |
| Api | Postgres, before | **not measured as a full run**: it was killed by a worker restart at about 1 h 50 m. Instead the 272 failing tests were re-run on base `de234a5`: **the same 272 fail** (0 regressions, 0 fixed by this branch in the Api suite) | | |

The Api suite's 272 are all outside shipped code: about 195 are SQLite spelled in test SQL (`INSERT OR IGNORE`, `||`, `group_concat`, `ifnull`, `json_*`, `printf`, `PRAGMA`, `BEGIN`), about 25 are the deliberate analytics 501, the rest are test fakes that open the SQLite file (comm dispatch renderer, ExecDigest). Not comparable with REOS-226's 1,450 of 1,707: that run carried a test-side SQL shim that main does not have, and REOS-225 has since marked 115 to 125 tests SqliteOnly. The product fixes of this story show in the Infrastructure suite (AI allowance concurrency, lease reclaim once, export claim once, all red on Postgres before and green after) and in the 20 new `ProviderPortabilityTests`/offboarding/export tests that run on both providers.

## 4. Not done

- No line-by-line audit of the other ~80 services for the single-writer assumption of findings 2 to 4; no entity has a concurrency token (Q-224a asks which general fix).
- Test-side SQLite SQL (REOS-225/226): 88 Infrastructure tests on Postgres.
- Analytics (REOS-198 step 3).
