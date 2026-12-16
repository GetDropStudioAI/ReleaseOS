# REOS-198 finish, step 1: the B3 app-layer seam

**Story state:** not done. Jira stays In Review; this pass does **not** close the open acceptance line ("full app regression green on Postgres"). **Written:** 2026-12-16, branch `reos-finish-198a`. **Mode:** step 1 of the estimate in `REOS-198.md` section 5: the app runs on Postgres behind a config switch, SQLite stays the default.
**Scope kept:** no change to `db/schema.sql` or `db/upgrades/`; no change to SQLite behaviour; no full-suite harness switch (step 2) and none of the REOS-197 concurrency items. Findings and "Built to ..., say if wrong" calls are here, not in `docs/QUESTIONS.md`.
**Evidence marks:** **[V]** ran in this session; **[R]** reasoned, not run; **[J]** judgement.

## 1. What was built

| Work-order item | Built | Where |
|---|---|---|
| 1. Provider switch | `Db:Provider` = `Sqlite` (default) or `Postgres`. Postgres reads `Db:Postgres:ConnectionString` (a `postgresql://` URL or an Npgsql string, from the environment or a secret store, never a committed file). A missing string or an unknown provider stops the start. `DbRegistration.AddReleaseMgmtDb(DbSettings)` registers `UseNpgsql` plus the Glob rewriter, or the SQLite path as before. | `Persistence/DbSettings.cs`, `Persistence/DbRegistration.cs`, `Program.cs` |
| 1. Postgres schema path | `PgSchemaMigrator` applies the schema that `tools/gen_pg_schema.py` derives from `db/schema.sql` (tables, indexes, one function and trigger per rule, seed rows) to an empty database, in one transaction, under an advisory lock, and records its SHA-256 in a one-row `__ReosSchema` table. The same schema again is a no-op; a different one, or tables with no marker, refuses to start with the reason. On Postgres it replaces `MigrateAsync` and the SQLite-only webhook-address upgrade. | `Persistence/Postgres/PgSchemaMigrator.cs` |
| 2. DbRules / ServiceBase seam | `DbRules` now maps `PostgresException`: SQLSTATE `RE001` (every trigger RAISE) gives the rule text exactly as SQLite does; class 23 gives "UNIQUE / FOREIGN KEY / NOT NULL / CHECK constraint failed: Table.Name". `ServiceBase.RunAsync` and `DbRuleExceptionHandler` needed no change: a trigger abort is `GuardFailed` / `DbRule` (422) on both providers. New helpers `IsUniqueViolation`, `IsConstraint`, `IsBusy` replace the hand-written SQLite error-code checks at eight catch sites in services and endpoints. | `Services/DbRules.cs` and the catch sites |
| 3. Glob seam | `PgGlobRewriter` (an `IQueryExpressionInterceptor`) turns every `EF.Functions.Glob(a, b)` into the mapped `PgFunctions.Glob`, which is the schema's own `app_glob`. The seven services keep one spelling. | `Persistence/Postgres/PostgresSupport.cs` |
| 3. Raw SQL | `ReleaseKeyAllocator` and `AiAllowanceService` quote their identifiers (valid SQLite too). `AuditQueryService.IntegrityAsync` reads `pg_trigger` on Postgres (and strips the `t<order>_` prefix the generator adds). `AuditChainService` uses `@parameters`, quoted names, and on Postgres a real transaction whose first statement is a transaction advisory lock (the stand-in for `BEGIN IMMEDIATE`). `CommHydrationService` and `ExportModelLoader` share `ReadSnapshot` (SQLite deferred read; Postgres `REPEATABLE READ`). | files named in the diff |
| 3. Sqlite-referencing files that cannot work yet | Made to fail **loudly and readably** (501 `NotSupportedOnProvider`, a failed job, or an alert), never silently: analytics (`db/analytics.sql` is SQLite SQL), tenant export, tenant deletion and audit purge (read `sqlite_master`, PRAGMAs, an in-memory SQLite archive), and the built-in backup (copies a SQLite file). See section 5. | `UnsupportedAnalyticsConnectionFactory`, `ProviderNotSupportedException`, `BackupService`, `OffboardingService` |
| 4. Prove it | Section 3. | `tests/ReleaseMgmt.PostgresSpike.Tests/AppSeamTests.cs`; `PgTestDb.cs` in `Api.Tests` |

**One defect found by running it, fixed.** `COLLATE NOCASE` columns are `citext` in the generated schema, but Npgsql sends a string parameter as `text`, and `citext = text` is the **case-sensitive** text comparison. So a service pre-check such as "a client called `ACME` already exists" (`Name == x`) found nothing, the request fell through to the UNIQUE constraint and answered `DbRule` instead of `ClientNameTaken` (also `HandleTaken`, `ReleaseTypeNameTaken`, `VersionNameTaken`). The Postgres model now types those 22 columns `citext` (`SchemaSql.NoCaseColumns`, parsed from `db/schema.sql`), and a test asserts the list equals the set of citext columns in the generated database. [V]

## 2. How to run it

```bash
export Db__Provider=Postgres
export Db__Postgres__ConnectionString='postgresql://postgres@localhost:5432/reos_app'
# the schema generator runs from the repository (python3); or ship it pre-generated:
#   python3 tools/gen_pg_schema.py --out schema.pg.sql ; export Db__Postgres__SchemaFile=schema.pg.sql
dotnet run --project src/ReleaseMgmt.Api

# Api tests on Postgres (each ApiFactory host gets its own database cloned from a schema template):
REOS_PG_DSN=postgresql://postgres@localhost:5432/reos_oracle REOS_TEST_PROVIDER=Postgres dotnet test tests/ReleaseMgmt.Api.Tests --filter ...
# the spike project, now also the proof of the shipped seam:
REOS_PG_DSN=... dotnet test tests/ReleaseMgmt.PostgresSpike.Tests
```

## 3. Evidence

### 3.1 The app starts on Postgres [V]
Throwaway cluster (Postgres 16.15, `initdb` as the postgres user, `pg_ctl -o '-p 5432 -k /tmp'`), empty database, `Db__Provider=Postgres`, `Seed__Demo=true`: the host built the schema (576 rules as triggers), seeded the reference data **and the three demo trains through the real services** (3 trains, 3 release keys allocated, 18 audit rows), and `GET /healthz` answered `Healthy`, `db: ok`, poller and watchdog `running`. An unauthenticated `GET /api/v1/analytics/M1` answered 401 (the pipeline runs). No error or exception in the host's output.

### 3.2 The spike project: 100 of 100 [V]
`dotnet test tests/ReleaseMgmt.PostgresSpike.Tests` with `REOS_PG_DSN`: **100 passed, 0 failed, 0 skipped** (was 94). It now builds its contexts and factory from the **shipped** classes (`PostgresReleaseDbContext`, `PostgresContextFactory`, `PgGlobRewriter`), so the earlier service scenarios and the 44-case `app_glob` comparison now prove the shipped code. The three pinned gaps are gone, replaced by normal twins:
- `A_trigger_abort_becomes_a_DbRule_guard_failure_not_an_exception` (twin of the SQLite `ServiceTests` fact; was "pinned as escaping") and the same through `ReturningAndRuleTests`.
- `Release_key_allocation_runs_on_Postgres`, `Audit_integrity_finds_the_append_only_triggers_on_Postgres` (were the `KnownGapTests` pins).
- New in `AppSeamTests`: config parsing (no server needed), `AddReleaseMgmtDb` with Postgres settings, the generated schema applying once and then being a no-op (refusing a different schema, and refusing tables with no marker), the audit chain sealing in batches and verifying (host chain and workspace chain), the allowance upsert, citext equality through EF, and the citext column list.

### 3.3 The Api tests on Postgres: what ran, what passed, why the rest did not [V]
Method: `PgTestDb` lets `ApiFactory` start a host on Postgres when `REOS_TEST_PROVIDER=Postgres` (each host a database cloned from a schema template). That is the **only** harness change (a few lines in `ApiFactory`; SQLite stays the default and untouched). The suite was run in ten chunks of test classes, one process each (one 1,675-test process on Postgres ran out of memory after 1,277 tests; see 5.4).

**Totals: 1,675 tests in 132 classes. 547 passed, 1,126 failed at a SQLite test helper, 2 failed otherwise (explained below).**

- **113 classes build their host with `ApiFactory`, so their tests ran on a Postgres host: 1,358 tests, 300 passed.** The other 1,058 failed at the **first line of test code that opens the SQLite file directly** (`new SqliteConnection(f.DbPath)`, `DumpDatabase`, SQL helpers; "no such table: Users", "no such table: AuditEvents", ...). None of those is a defect in the app: the host worked, then the test looked for its data in a SQLite file that does not exist on a Postgres host. They are **unproven**, not failed: what the test would have asserted after that line was never reached. That is step 2 (make the harness provider-switchable), and it is the bulk of the work left.
- **2 failures that are not "no such table", both explained:** `SecretsTests.A_webhook_address_is_never_stored_in_clear...` reads the database through `DumpDatabase(f.DbPath)` (same cause; it shows as an empty collection). `EndpointRoleMatrixTests.Each_endpoint_allows_and_denies_exactly_the_roles...` reports **26 of 2,995 role checks failed, and every one is an analytics endpoint answering the intended 501 `NotSupportedOnProvider`**; the other 2,969 role checks (every other route, four roles) agree with the role matrix on Postgres.
- 247 further tests passed in classes that do **not** use `ApiFactory` (their own SQLite fixtures, or no host: `AnalyticsTests` 50, `ReportAnalyticsCrossCheckTests` 38, `SamlResponseValidatorTests` 34, `ExecutiveAnalyticsTests` 32, ...). They ran on SQLite whatever the switch says, so they are **not** Postgres evidence and are not in the 300. [V by reading the classes]
- Four classes with their own `WebApplicationFactory` (`GitHubApiTests`, `ScimTests`, `TenantOidcSignInTests`, `TenantSamlSignInTests`: 70 tests) also fail in this mode because they query the SQLite file; they need the same step-2 treatment.

Classes with **no** pass on a Postgres host (every test reached a SQLite helper first): AdvisoryTests (2), AiPirApiTests (9), AiReadinessSummaryApiTests (11), AiRiskApiTests (9), ApprovalApiTests (4), AttachmentHeaderTests (19), AuditChainApiTests (2), CabMinutesAndMetricsTests (19), CabSchedulingTests (12), ChatMarkupInjectionTests (3), CloseoutTests (12), CommsTests (13), DeploymentOpsApiTests (8), EmailOnQueueTests (3), EnvironmentAndCatalogTests (4), ExecDigestApiTests (20), ExportQualityTests (7), ExternalLinksScreenTests (2), FreezeTests (11), GitHubProtectionApiTests (17), GovernanceTests (9), ImportExportTests (50), IngestApiTests (10), JobEndpointsTests (2), LeadershipApiTests (5), MilestoneSlipApiTests (6), MilestoneTests (8), OffboardingApiTests (5), OverviewTests (4), ParserTests (6), PdfExportTests (22), PilotDressRehearsalTests (1), PlanStructureTests (19), PlanningWorkspaceTests (5), ReleaseIdentityTests (15), ReleaseModelExchangeTests (4), ReleaseModelTests (7), ReportExportTests (15), ResourceInjectionTests (10), RunTests (12), RunbookDraftApiTests (14), RunbookTests (8), ScheduledReportApiTests (20), SecurityEventLogTests (1), ServiceNowWritebackApiTests (4), SlackApiTests (19), TelemetryOnQueueTests (3), TenantIsolationTests (6), TrainCreationTests (5), UpgradePathTests (1), UserCreationTests (11), WorkspaceIsolationTests (9).

The slice that ran green on a Postgres host (classes with at least one pass; "SQLite helper" counts are the tests that are unproven, not failed in the app):

| Class | Passed | Failed at a SQLite helper | Failed otherwise |
|---|---:|---:|---:|
| SsrfTests | 37 | 2 | 0 |
| SecurityDecisionsTests | 25 | 1 | 0 |
| AuthnSecurityTests | 18 | 11 | 0 |
| ControlWebhookSenderTests | 18 | 0 | 0 |
| HostTests | 18 | 0 | 0 |
| SyncHealthTests | 15 | 44 | 0 |
| HostFilteringTests | 11 | 0 | 0 |
| ObservabilityTests | 11 | 13 | 0 |
| CalendarTypesVersionsClientsTests | 10 | 0 | 0 |
| CsrfTests | 10 | 3 | 0 |
| AiArchitectureTests | 9 | 0 | 0 |
| SessionEndAndSignInTests | 8 | 7 | 0 |
| AiPlatformTests | 7 | 1 | 0 |
| ProxyAndBrowserHardeningTests | 6 | 0 | 0 |
| AiAllowanceApiTests | 5 | 0 | 0 |
| PublicApiContractTests | 5 | 0 | 0 |
| AiAuditApiTests | 4 | 3 | 0 |
| BillingApiTests | 4 | 2 | 0 |
| ClientScheduleTests | 4 | 12 | 0 |
| ConnectorTests | 4 | 7 | 0 |
| DataQualityTests | 4 | 12 | 0 |
| LifecycleContractTests | 4 | 11 | 0 |
| OutboundWebhookTests | 4 | 26 | 0 |
| AuditTests | 3 | 24 | 0 |
| EndpointRoleMatrixTests | 3 | 2 | 1 |
| ReleaseVersionTests | 3 | 6 | 0 |
| AiSafetyApiTests | 2 | 0 | 0 |
| AuthnLogRedactionTests | 2 | 0 | 0 |
| EmailDeliveryTests | 2 | 20 | 0 |
| HealthzTests | 2 | 1 | 0 |
| InboundWebhookTests | 2 | 19 | 0 |
| ModuleTests | 2 | 8 | 0 |
| NotificationTests | 2 | 29 | 0 |
| PublicApiTests | 2 | 27 | 0 |
| RealtimeTests | 2 | 3 | 0 |
| ReleaseDraftApiTests | 2 | 10 | 0 |
| ReleaseTypeRuleTests | 2 | 9 | 0 |
| RuntimeSettingsApiTests | 2 | 9 | 0 |
| SeedAndAdminTests | 2 | 5 | 0 |
| SessionTests | 2 | 4 | 0 |
| TemplateGovernanceTests | 2 | 14 | 0 |
| ApprovalQueueTests | 1 | 1 | 0 |
| AttachmentTests | 1 | 20 | 0 |
| AuthzScanTests | 1 | 6 | 0 |
| CabApiTests | 1 | 9 | 0 |
| CabConflictApiTests | 1 | 10 | 0 |
| CabQaTests | 1 | 36 | 0 |
| CabWorkbenchApiTests | 1 | 4 | 0 |
| CalendarTests | 1 | 23 | 0 |
| ClientTests | 1 | 10 | 0 |
| CommDispatchTests | 1 | 34 | 0 |
| FieldLimitTests | 1 | 2 | 0 |
| JiraWritebackApiTests | 1 | 6 | 0 |
| LogInjectionTests | 1 | 1 | 0 |
| McpQueryApiTests | 1 | 13 | 0 |
| Microsoft365ApiTests | 1 | 3 | 0 |
| SecretsTests | 1 | 2 | 1 |
| TemplateTests | 1 | 8 | 0 |
| TenantSecretsApiTests | 1 | 6 | 0 |
| WorkspaceMembersTests | 1 | 11 | 0 |
| WorkspaceTests | 1 | 3 | 0 |

Fully green on a Postgres host (no failures at all): `AiAllowanceApiTests` 5, `AiArchitectureTests` 9, `AiSafetyApiTests` 2, `AuthnLogRedactionTests` 2, `CalendarTypesVersionsClientsTests` 10 (release types, versions and clients over HTTP, including the citext name checks), `ControlWebhookSenderTests` 18, `HostFilteringTests` 11, `HostTests` 18, `ProxyAndBrowserHardeningTests` 6, `PublicApiContractTests` 5: 96 tests.

### 3.4 SQLite behaviour unchanged [V]
See section 6.

## 4. Judgement calls (Built to ..., say if wrong)

- **Built to: the Postgres context is a subclass (`PostgresReleaseDbContext`) chosen by `DbRegistration`, not provider checks inside `ReleaseDbContext`.** SQLite runs `ReleaseDbContext` exactly as before; the Postgres conventions (0/1 bigint booleans, citext parameters, the `app_glob` mapping) live in the subclass. The services only ever see `IDbContextFactory<ReleaseDbContext>`.
- **Built to: `Db:Provider` (`Sqlite` | `Postgres`) and `Db:Postgres:ConnectionString`.** The work order named `Db:Provider`; the connection-string key is mine. The string comes from the configuration sources the host already has (environment, user secrets). CLAUDE.md rule 11 (credentials via Data Protection or the OS store) is not met for the database password itself; say if you want it read from the secret store.
- **Built to: the Postgres schema is generated at start by running `tools/gen_pg_schema.py` from the repository (Python on the host), or read from `Db:Postgres:SchemaFile`.** A packaged deployment has no Python, so shipping the generated file (a publish step) is the real answer; the build does not do it yet, and the generated schema is still never committed.
- **Built to: forward-only, empty-database-only Postgres schema.** A database whose schema differs from what the build generates stops the start. There is no Postgres equivalent of `db/upgrades/*.sql`; whether upgrades become generated or hand-written Postgres scripts is a decision for the owner.
- **Built to: the audit sealer takes a transaction advisory lock where SQLite has `BEGIN IMMEDIATE`.** That keeps two sealers from running together. It does **not** fix the Id-order versus commit-order hazard the spike measured (a lower Id committing after a higher one was sealed reads as "added behind the chain"); that is REOS-197's, and its candidate fix (`LOCK TABLE "AuditEvents" IN SHARE ROW EXCLUSIVE MODE`) is in the spike's `AuditChainTests`.
- **Built to: a not-yet-ported feature answers 501 `NotSupportedOnProvider` (or fails its job, or raises an alert) instead of being disabled.** Analytics endpoints, tenant export, deletion and audit purge, and backups. Say if you would rather the host refuse to start with them enabled.
- **Built to: the Api-test switch is an environment variable read by `ApiFactory` (`REOS_TEST_PROVIDER=Postgres` plus `REOS_PG_DSN`), off by default.** The smallest change that lets the slice run; step 2 should replace it with a provider-switchable harness.
- **Built to: `DbRules` words Postgres constraint failures like SQLite's** ("UNIQUE constraint failed: Table.X") so callers and the `UX_Trains_VersionSlot` special case keep working. For a unique **index**, X is the index name on Postgres and the column on SQLite; no caller depends on the difference today. [R]

## 5. What is not done

1. **The acceptance line.** The 1,058 Api tests that stop at a SQLite helper, the 738 `Infrastructure.Tests` (52 of 68 files bind the SQLite harness), Playwright and the CI job belong to step 2 onwards.
2. **Features still SQLite-only** (loud, not silent): analytics (`db/analytics.sql`, `AnalyticsService`, `PirDueMap`, `GateAgeMap`: 501), tenant export, deletion and audit purge (the job fails with `NotSupportedOnProvider`), the built-in backup (alert `Backup/NotSupportedOnPostgres`; use `pg_dump` or the database service), the `verify-audit <file>` CLI (SQLite file only; the in-app verification works on both) and `tools/verify_audit_chain.py`.
3. **Likely parity differences not yet exercised** [R, not run]: `EF.Functions.Like` is case-sensitive on Postgres and case-insensitive for ASCII on SQLite (the audit action filter, the service catalog search); `ORDER BY` on text follows the database collation on Postgres and byte order on SQLite (check the CI cluster's collation); `ReadSnapshot` on Postgres (`REPEATABLE READ`) has not been run under load; no connection-pool tuning.
4. **Test-process memory:** one process running the whole Api suite on Postgres grew to about 9 GB and was killed after 1,277 of 1,675 tests, because every `ApiFactory` host keeps its own Npgsql pool and background services until it is disposed. The harness step should keep the small `MaxPoolSize` the slice uses (12) and dispose hosts per class. SQLite does not show it. [V]
5. **REOS-197** (the `Version` race, child-side parent locks, the sealer's ordering) is untouched and will show as real red once the suites run in bulk.
6. **Warnings:** `dotnet build` still reports the 14 `NU1903` advisories on `Microsoft.Bcl.Cryptography` 10.0.2 that `REOS-198.md` section 2.7 already listed (0 compiler warnings). I did not change package references.

### 5.1 Environment notes (not in the repository)
The container had no .NET SDK and no `psycopg2`: SDK 10.0.405 went to `/root/.dotnet`, `psycopg2-binary` was pip-installed. The container's `fs.inotify.max_user_instances` is 128; a test process with hundreds of hosts exhausts it ("The configured user limit (128) on the number of inotify instances has been reached": 1,106 failures in my first run). I raised it with `sysctl -w fs.inotify.max_user_instances=4096` (`DOTNET_USE_POLLING_FILE_WATCHER=true` also avoids it but made the run roughly ten times slower). The throwaway Postgres cluster ran with `fsync=off` and `max_connections=600`; none of that is a repository setting.

## 6. Verification record

All on the final tree unless stated; SQLite is the default provider, Postgres 16.15 on localhost for the rest. [V]

| Check | Result |
|---|---|
| `dotnet build` | 0 errors, 0 compiler warnings; 14 × `NU1903` (`Microsoft.Bcl.Cryptography` 10.0.2), the same 14 as before this change (see 5.6) |
| `ReleaseMgmt.Domain.Tests` | 736 passed |
| `ReleaseMgmt.Infrastructure.Tests` (SQLite) | **963 passed, 0 failed** (final tree) |
| `ReleaseMgmt.Api.Tests` (SQLite, the whole suite) | **1,675 passed, 0 failed** (1 h 19 m). Run before the last two edits (the three `RequireSqliteAsync` guards in `OffboardingService`, a comment); after them the offboarding, audit-chain, host, comms and export classes (45 tests) were run again: 45 passed |
| `ReleaseMgmt.PostgresSpike.Tests` (Postgres) | **102 passed, 0 failed, 0 skipped** (final tree) |
| Api tests on Postgres (`REOS_TEST_PROVIDER=Postgres`) | 547 passed / 1,126 failed at a SQLite helper / 2 explained; section 3.3 |
| `python3 tests/reference/test_schema.py` | 1842 passed, 0 failed |
| `python3 tests/reference/test_parity.py` (Postgres) | PARITY OK, 572 of 576 triggers proven, 4 listed |
| `python3 tests/tools/test_workflows.py` | OK |
| `seed_and_query.py`, `test_migration.py` | not run: neither touches code or schema changed here |

`db/schema.sql`, `db/upgrades/` and the workflows are untouched (`git diff --stat` lists none of them).
