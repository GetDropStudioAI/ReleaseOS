# REOS-229: tenant row-level security wired into the Postgres runtime

Mode: product code (connection layer, start-up, sign-in paths, background loops), test harness, CI, docs. **No `db/schema.sql` change** (no upgrade 039). Judgement calls are in `docs/QUESTIONS.md` Q-229 as "Built to ..., say if wrong".

## 1. What changed
| Piece | Where | What it does |
|---|---|---|
| Per-transaction tenant | `Infrastructure/Persistence/Postgres/PgTenantSession.cs` | `PgTenantTransactionInterceptor` runs `set_config('app.tenant_id', t, true)` at the start of every transaction; `PgTenantConnectionInterceptor` sets it for the lease of a connection that runs statements outside a transaction. The tenant is the context's, else its workspace's (`PgTenantResolver`, host role, cached). None: `RE002`. |
| Routing | `PostgresContextFactory` (same file) | application role for every flow; host role only for a flow that declared `TenantScope.HostWide()` / `WorkspaceScope.HostWide()` and entered no tenant and no workspace |
| Roles | `tools/pg_roles.sql`, `DbSettings` | `Db:Postgres:ConnectionString` = application role (NOBYPASSRLS), new `Db:Postgres:HostConnectionString` = host role (BYPASSRLS, owns the tables; required), `Db:Postgres:ApplicationRole` |
| Schema + grants | `PgSchemaMigrator`, `tools/gen_pg_schema.py --with-rls` | the policies are applied with the schema, as the host role; the host role then grants the application role table and sequence rights every start |
| Sign-in lookup and start-up | `WorkspaceResolution`, `SessionValidator`, `SessionLifetime`, `IdpIdentityBinder`, `UserProvisioner`, `HubSessionMonitor`, `Program.cs` | declare `TenantScope.HostWide()` (host role on Postgres, a no-op on SQLite) |
| Background services | all 22 `BackgroundService.ExecuteAsync` loops, `WorkspaceLoop.ActiveAsync` | outer loop host-wide; each per-workspace pass runs as the application role in that workspace's tenant |
| Cross-tenant "is this email taken" | `CrossTenantLookup.EmailTakenAsync`, used by `SsoIdentityResolver` and `ScimService` | host role, yes/no only (the application role cannot see another tenant's accounts) |
| Two real bugs the policies found | `WorkspaceMembersService.CreateCoreAsync`, `ModuleService.IsEnabledAsync` | audit rows of a new workspace were inserted before the workspace (the AuditEvents policy needs the workspace visible), now saved in two steps in one transaction; a module check by workspace id outside any scope now enters that workspace |
| Tests | `tests/ReleaseMgmt.Infrastructure.Tests/TenantRlsRuntimeTests.cs` (7), harness (`TestProvider`, `TestDb`, `PgTestDb`, `ApiFactory`, `PostgresTestThread`) | see section 3 |
| CI | `.github/workflows/dotnet-postgres.yml`, `e2e-postgres.yml`, `tests/e2e/run-app.mjs` | roles created in the Postgres container; suites run as the application role |
| Docs | `docs/TENANCY.md`, `docs/QUESTIONS.md` Q-229, `CLAUDE.md` | |

## 2. Roles
See `docs/TENANCY.md`, "Postgres row-level security": two roles, one script, two connection strings from the environment.

## 3. Results (local Postgres 16, `--locale=C`, `max_connections=3000`, `fs.inotify.max_user_instances=8192`; roles from `tools/pg_roles.sql`)
| Run | Before (baseline, superuser) | After (application role) |
|---|---|---|
| Infrastructure.Tests on Postgres | 18 failed (all `Microsoft365Tests`), 989 passed, 53 skipped | **18 failed (the same 18), 996 passed**, 53 skipped (+7 new `TenantRlsRuntimeTests`) |
| Infrastructure.Tests on SQLite | | 1077 passed, 1 failed (`JobQueueMultiWorkerTests.The_type_and_tenant_ceilings...`, a worker race under CPU load; 5 of 5 in the class alone) |
| Api.Tests on Postgres, 3 chunks (full suite) | not re-measured (REOS-226's list) | **2 failed, 1676 passed, 24 skipped** of 1702; both failures fixed afterwards (analytics read of a host-wide flow; a log-tenant probe that must not inherit the test method's host-wide scope) and their classes re-run green (115 and 24 passed) |
| Playwright on Postgres (E2E_DB=postgres, chromium, shards 1/3 to 3/3) | | **558 passed, 0 failed**, 1 skipped (SQLite-only spec, with its reason) |
| `test_schema.py` | 1855 | 1855 passed |
| `test_rls.py` against Postgres | | 36 passed |
| `tests/tools/test_workflows.py` | | OK |
| `dotnet build ReleaseMgmt.sln -c Release` | | 0 warnings, 0 errors |

How the first Api run on the application role went (it is the evidence of what the policies catch): 119 failures in the first full pass. Product causes, all fixed: the sign-in and session paths and start-up read before a tenant is known (declared host-wide); background loops had no scope (22 loops declared); a new workspace's audit rows were inserted before the workspace (AuditEvents policy); `ModuleService.IsEnabledAsync(workspaceId)` outside a scope; "email taken by another tenant" checks that the application role cannot see (`CrossTenantLookup`). The rest were tests calling a service from the test method with nothing entered (SQLite's "no scope, no filter"): the Api assembly declares the test method host-wide on Postgres (`PostgresTestThread.cs`), the Infrastructure harness gives a flow that entered nothing the host role (`unscopedAsHost`, Q-229g).

## 4. Not done
- CI itself was not run (these were local runs on the same commands); the two workflows stay non-required.
- Suites where the harness (not the product) uses the host role for unscoped test code are listed in Q-229g; the product never does.
- `Microsoft365Tests` (18) are the baseline failures on Postgres, unchanged (REOS-226).
- Strict mode on by default, per-tenant background loops, role rotation procedure: Q-229j.
