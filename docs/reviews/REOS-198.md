# REOS-198 review: Postgres trigger contract, parity and migration (second pass)

**Story state:** not done. Jira status is In Review; this pass does **not** close the open acceptance line. **Written:** 2026-12-14, branch `reos-review-198`. **Mode:** build what can be built without a hosted database or money.
**Scope kept:** no change to `db/schema.sql`, `db/upgrades/`, any shipped project, `Program.cs`, the EF migrations, the workflows or `docs/QUESTIONS.md`. Everything changed is under `tests/ReleaseMgmt.PostgresSpike.Tests` (the REOS-196 spike project) plus this file.
**Evidence marks:** **[V]** ran in this session; **[R]** reasoned, not run; **[J]** judgement.

## 1. What blocks the unmet acceptance line

The line is "full regression (build, .NET tests, oracle, Playwright) green on Postgres". The parts, honestly:

| Part | State on Postgres | Why |
|---|---|---|
| Build | n/a | The solution builds once; it is not provider-specific. [V] |
| Oracle (SQL contract) | **green** [V] | `test_schema.py --dialect postgres --report`: 1792 cases agree with SQLite; `test_parity.py`: 138 tables, 115 indexes, **542 triggers** identical, 538 proven, 4 listed in `parity_unproven.txt`, "PARITY OK". |
| EF Core + real services | **partly green** [V] | The spike runs the real services on Npgsql: **94 of 94 tests pass** (was 37), see section 3. The shipped app cannot start on Postgres: `DbRegistration.UseSqlite` is the only provider path. |
| .NET suite (`Infrastructure.Tests` 738 tests, `Api.Tests` 1272 tests) | **not runnable** | 52 of the 68 Infrastructure test files bind the SQLite harness (`TriggerSuiteFixture`, `OpsKit`, `UseSqlite`); the Api tests build the host through `Program.cs`, which has no provider switch. [V by count] |
| Playwright | **not runnable** | Needs the host on Postgres. |

So the single thing standing between "oracle green" and "regression green" is a **provider seam in the app** (REOS-196 condition 4, plan stage B3), which has no story and which the spike was told not to touch. Behind it sit the concurrency fixes of REOS-197 (the `Version` race, the child-side parent lock, the audit sealer): running the suites on Postgres before those land would show red for reasons that are real defects, not harness noise (spike findings section 3).

## 2. Findings from this pass (new; not in the REOS-196 findings)

1. **`EF.Functions.Glob` is SQLite-only and has seven call sites** (FreezeService ×3, OverviewService, ReleaseRiskService, ChangeRequestService, ChangeConflictService). On Npgsql it throws `InvalidOperationException … Translation of method 'SqliteDbFunctionsExtensions.Glob' failed` at query time. It sits on the **run path**: `RunService.StartStepAsync` calls `FreezeService.FindBlockingAsync`, so no runbook run can start on Postgres until this is mapped. [V: the scenario failed here first]
   - **Fix proven in the spike, no shipped code touched:** an `IQueryExpressionInterceptor` (`PgGlobRewriter`) rewrites `EF.Functions.Glob(a, b)` to a mapped static method, which `PgReleaseDbContext` maps to `app_glob(val, pat)`. `app_glob` is the helper `tools/gen_pg_schema.py` **already emits** (the translated triggers use it), so nothing new was added to the schema. A plugin-based translator (`IMethodCallTranslatorPlugin`) was tried first and failed inside EF's service-provider setup; the interceptor is plain public API and is the recommended shape. [V]
   - **`app_glob` agrees with SQLite's own `glob()` on all 44 cases** of `PgGlobTests` (case sensitivity, `*`, `?`, sets, negation, ranges, a literal `]`, regex metacharacters, newlines, non-ASCII, NULL). The SQLite side of that test is the real engine. This closes a gap the oracle left: the oracle proves the triggers' use of GLOB, not the helper's semantics in general. [V]
2. **Four raw-SQL spots in shipped code are written in SQLite dialect** and fail on Postgres: `ReleaseKeyAllocator` (`UPDATE Workspaces …`, unquoted identifiers: Postgres folds to `workspaces`, 42P01), `AuditQueryService.IntegrityAsync` (`sqlite_master`, 42P01), `AuditChainService` (raw `Microsoft.Data.Sqlite`, plus `SqlQueryRaw`), `AiAllowanceService.EnsurePeriodAsync` (`ON CONFLICT … DO NOTHING` is valid on both, but identifiers are unquoted, so it fails the same way [R, not run]). The first two are pinned by `KnownGapTests` [V]. Release keys are allocated on **every train creation**, so this one blocks the first write of a new workspace, not a corner case.
3. **A trigger `RAISE` still escapes `ServiceBase.RunAsync` as a 500 on Postgres** (spike finding 2.5, re-verified through the real `StageGates` update): `DbUpdateException` ← `PostgresException` SQLSTATE `RE001`, message "Illegal gate status transition". `PgDbRules.TryGetMessage` (the spike's mapper) recognises it, so the information is there; the seam is missing. Pinned by `ServiceRemainderTests.A_trigger_abort_is_not_yet_a_DbRule_guard_failure_on_Postgres`. [V]
4. **The runbook run, forecast, escalations and deployment state machine behave identically on Postgres** once `Glob` is mapped: the M3 acceptance block (`r26-24-scenario.json`) matches to the minute, the nine `StepLate` and the `RollbackDeadline` notifications carry the fake clock, audit rows carry the service time, and all 30 ordered pairs of the six deployment states agree between `DeploymentStates.CanMove` (11 allowed) and the trigger. [V]
5. **The spike's own numbers are stale.** `postgres-ef-spike-findings.md` says 85 tables and 188 triggers; the schema is now 138 tables and 542 triggers (and the Jira description says 152 rules). The spike project still passes against the current generated schema (the EF model is a subset of the tables), so nothing broke, but the finding's figures should not be quoted. [V]
6. **Environment: this container had no .NET SDK and no psycopg2**, contrary to the task note. I installed SDK 10.0.405 to `/root/.dotnet` and `psycopg2-binary` into a venv outside the repo; nothing in the repo records either. CI is unaffected.
7. **`dotnet build` shows 14 warnings, all `NU1903`** (a NuGet advisory on `Microsoft.Bcl.Cryptography` 10.0.2, referenced from the existing project files). Zero compiler warnings. The instruction says "0 warnings"; I did not touch package references (not this story's files). Someone should bump that package.

## 3. What passes and what does not, on Postgres 16.15 (local cluster) [V]

`dotnet test tests/ReleaseMgmt.PostgresSpike.Tests` with `REOS_PG_DSN` set: **94 passed, 0 failed, 0 skipped.** Without the variable every test skips itself (unchanged behaviour).

| Class | Tests | What it proves |
|---|---:|---|
| `ProviderTests`, `ConverterAndIdTests`, `MigrationTests`, `ReturningAndRuleTests`, `ConcurrencyTests`, `AuditChainTests`, `MeasurementTests` | 25 | REOS-196, unchanged: converters, ids, migration, RETURNING, the three concurrency hazards and their fixes. |
| `SliceServiceTests` | 12 | REOS-196: train, gate, task, waiver services (twin of 12 `ServiceTests` facts). |
| **`ServiceRemainderTests`** (new) | 7 | The 7 other `ServiceTests` facts: expired condition on the service clock, baseline once-only and immutable, business-day `DueOn` across a holiday, the three readiness scenarios, and the trigger-abort probe (pinned, see below). With the slice, **every database-touching fact of `ServiceTests.cs` has a Postgres twin**; the two pure business-day tests need no database. |
| **`RunAndDeploymentTests`** (new) | 3 | The M3 acceptance scenario (RunService, ForecastService, Notifier), the deployment state machine, and the freeze-window pattern through the real `FreezeService`. |
| **`PgGlobTests`** (new) | 45 | `app_glob` against SQLite's `glob()`, 44 cases plus a NULL check. |
| **`KnownGapTests`** (new) | 2 | Shipped code that fails on Postgres today, with the exact refusal (finding 2). |

**Pinned, not passing-by-ignoring:** three tests assert today's *failure* so the gap is executable. `A_trigger_abort_is_not_yet_a_DbRule_guard_failure_on_Postgres`, `Release_key_allocation_uses_unquoted_identifiers_and_fails_on_Postgres` and `Audit_integrity_reads_sqlite_master_and_fails_on_Postgres`. When the seam story fixes each, its test **must go red** and be replaced by the normal twin of the SQLite test. That is deliberate; it is also why "94 pass" overstates readiness. **The honest count: 21 real service scenarios green on Postgres (12 + 6 + 3), 3 known failures pinned, and about 700 Infrastructure and 1,270 Api tests never run on Postgres.**

## 4. Judgement calls (Built to …, say if wrong)

- **Built to: extend the spike project, not a second one.** New files only (`ServiceRemainderTests`, `RunAndDeploymentTests`, `PgGlobTests`, `KnownGapTests`); `PgFixture.cs` changed to add a schema-only template database (`NewEmptyEnvAsync`), the `Glob` mapping, `PgTheory`, and a per-instance database-name tag (a static tag I first wrote collided across test classes; fixed). The spike's `ef-postgres-spike.yml` is not edited. Say if you would rather have a separate project.
- **Built to: port scenarios by copy, not by making the SQLite tests provider-switchable.** The SQLite twins in `Infrastructure.Tests` are the source of truth and are untouched (other sessions own them). Cost: two copies per scenario, and drift is possible. The honest alternative is a provider-switchable `TriggerSuiteFixture`/`OpsKit` (see section 5, step 2); it is a bigger change in files this story does not own.
- **Built to: pin known failures as passing characterisations instead of `Skip` or red tests.** Rule: never push failing tests, and `Skip` hides the gap. Say if you prefer `[Fact(Skip=…)]` with the reason.
- **Built to: reuse `app_glob` from the generated schema, not a second helper.** I first wrote my own `reos_glob`; the generator already had one, so mine was deleted.
- **Built to: the `Glob` rewrite lives in the spike's context and options (an interceptor), not in `FreezeService`.** The app-layer story decides the final home (for example one `Glob` seam in `ReleaseDbContext` options, chosen by provider).
- **Not decided here, needs the owner:** `DbRegistration`/`Program.cs` selecting the provider by config (`Database:Provider`?) is a decision with a key name; it belongs to the B3 story, which does not exist yet.

## 5. What is not done, and an estimate

Not done: the acceptance line. Remaining, in order (person-days **[J]**, one engineer who knows the repository; calibrated by this pass and by the REOS-196 table, not measured):

| Step | Work | Estimate |
|---|---|---:|
| 1 | **B3 app-layer seam** (the story that does not exist): provider switch in `DbRegistration` and `Program.cs`; `DbRules`/`ServiceBase` seam with the Postgres mapper; the `Glob` seam; the four raw-SQL spots; `AuditChainService` and `BackupRunner` off raw Sqlite; the ~20 other `Sqlite*`-referencing files (list in findings, section 2) | 8 – 15 |
| 2 | Make the harness provider-switchable: `TriggerSuiteFixture`/`OpsKit` (52 of 68 Infrastructure files) and the Api `WebApplicationFactory`, so the **same** tests run on both, replacing the copies | 5 – 8 |
| 3 | Triage the first full runs on Postgres (every new failure is either a harness gap, a SQLite-ism, or a real defect); the concurrency items (`Version` token, child-side parent locks, sealer) are REOS-197 and must be in first or they dominate the red | 5 – 10 |
| 4 | Playwright against the Postgres-backed host, plus the CI job (needs the Linux Postgres service job, PG-6) | 2 – 3 |
| **Total for REOS-198's open line** | excluding REOS-197's own 17 – 28 | **20 – 36** |

The wide range is step 3, which cannot be sized until step 2 lets the suites run. The oracle, parity, migration tool and trigger proofs (the part of the story that is about the **contract**) are complete and gating in CI as of Sprint 12.

## 6. Reproduce

```bash
# Postgres 16 on localhost; any cluster will do (the tests create and drop their own databases)
export REOS_PG_DSN=postgresql://postgres@localhost:5432/reos_oracle
pip install -r tests/reference/requirements-postgres.txt
python3 tests/reference/test_schema.py --dialect postgres --report   # 1792 cases
python3 tests/reference/test_parity.py                               # PARITY OK, 538 of 542 proven, 4 listed
dotnet test tests/ReleaseMgmt.PostgresSpike.Tests                    # 94 passed
```
