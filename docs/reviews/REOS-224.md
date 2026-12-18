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

(filled in section 5 when the Api runs end)

## 4. Not done

- No line-by-line audit of the other ~80 services for the single-writer assumption of findings 2 to 4; no entity has a concurrency token (Q-224a asks which general fix).
- Test-side SQLite SQL (REOS-225/226): 88 Infrastructure tests on Postgres.
- Analytics (REOS-198 step 3).
