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
