# Tenancy (REOS-199, D45, D66)

One deployment, many customers, no way to see each other's data. **A tenant sits above workspaces**: a tenant is a customer of the SaaS edition; workspaces stay the tenant's internal structure (D45). A self-hosted install has exactly one tenant, `default`, which holds every workspace, person and row it ever had (upgrade 028 puts them there; nothing changes meaning).

```
Tenant  1 ── n  Workspace  1 ── n  root rows (train, team, template, connector, ...)  1 ── n  child rows (gate, step, decision, ...)
   └────────── n  Users (an account belongs to one tenant; it is a member only of that tenant's workspaces)
```

## Where the tenant is stored

`TenantId TEXT NOT NULL DEFAULT 'default' REFERENCES Tenants(Id)` is on `Users`, `Workspaces` and every table that carries `WorkspaceId` (the **root** tables, 65; 66 with the secret access log, REOS-202). The two tenant-secret tables (`TenantKeys` and `SecretAccessLog`, upgrade 030, `docs/TENANT_SECRETS_DESIGN.md`) carry `TenantId` with **no default**: a key or log row must name its tenant. A **child** table has none of its own: it belongs to the tenant of its parent, exactly as it belongs to its parent's workspace (Q-105b). The column is the last column of its table, marked `UPGRADE 028` in `db/schema.sql`.

## How the app knows the tenant

**From the signed-in session, never from the request.** `WorkspaceResolution` reads the person's account row (`Users.TenantId`) after authentication, admits only that tenant's workspaces, and enters `TenantScope` for the rest of the request. No header, query value, cookie or route segment names a tenant (`X-Tenant`, `?tenant=` and a `tenant` cookie are ignored: `TenantIsolationTests`). `X-Workspace` and `/w/<slug>` still choose a workspace, but only among the person's own tenant's; another tenant's workspace answers the same 404 `WorkspaceNotFound` as one that does not exist. A suspended tenant (`Tenants.Status = 'Suspended'`) answers 403 `TenantSuspended`. `GET /me` reports `tenantId`.

Key-authenticated entry points (ingest keys, API tokens, calendar feeds) and background services have no signed-in person: they enter a *workspace*, and the tenant follows from it (`WorkspaceTenants`): every row they write takes its workspace's tenant.

## Layers (each refuses on its own)

| Layer | What it does | Engine |
|---|---|---|
| Query filters (`ReleaseDbContext`) | A context built inside a tenant shows only that tenant's roots, children (through their parent), workspaces, people and tenant row. | app |
| Write stamping and boundary | A new row takes the tenant (inside a tenant) or its workspace's tenant (outside); a row written for another tenant, or one whose `TenantId` is changed, is refused before the database: `TenantBoundaryException`, answered 404. | app |
| `trg_Tn_*` triggers (132, and 5 more for the tenant-secret tables, upgrade 030) | A root row carries its workspace's tenant (`Insert`) and keeps it (`Update`); a workspace and a person never change tenant; a member's account is of the workspace's tenant; the default tenant cannot be deleted. The five triggers that write audit rows now stamp the train's tenant. | SQLite and Postgres |
| Row-level security | The same boundary at the database, for reads too, with `FORCE ROW LEVEL SECURITY` so the table owner is held to it. | Postgres only |
| Strict mode (`Tenancy:RequireTenantContext`) | A context created with no tenant, no workspace and no `TenantScope.HostWide()` / `WorkspaceScope.HostWide()` declaration throws `TenantContextMissingException`: a query that forgot its tenant fails loudly. On for the SaaS edition, off for self-hosted. | app |

SQLite has no row-level security, so on SQLite the tenant is held by the filters, the stamping and the triggers; a person who can open the `.db` file can read all of it, which is true of a self-hosted install anyway. Isolation that does not depend on the application being right is the Postgres edition.

## Postgres row-level security

Generated from `db/schema.sql` on every run (`python3 tools/gen_pg_schema.py --rls`), never run against SQLite, never hand-written. One policy per table family (a table that fits none stops the generator: a new table must be classified in `CHILD_PARENT` or given a `TenantId`):

<!-- RLS-POLICIES:BEGIN (python3 tools/gen_pg_schema.py --embed docs/TENANCY.md) -->
| Family | Tables | Policy (USING, and WITH CHECK the same) |
|---|---|---|
| **tenant** (1) | `Tenants` | the row is the current tenant: `"Id" = app_tenant()`; writes only by the host |
| **direct** (97) | `Users`, `Workspaces`, `WorkspaceMembers`, `WorkspaceModules`, `Teams`, `Holidays`, `TrainTemplates`, `CommTemplateLibrary`, `ReleaseTrains`, `FreezeWindows`, `SyncAlerts`, `WebhookDestinations`, `Notifications`, `ImportJobs`, `ExportJobs`, `IcsTokens`, `ConnectorState`, `AuditEvents`, `ReleaseTypes`, `ReleaseVersions`, `Environments`, `Clients`, `ReleaseClientDates`, `CatalogServices`, `IngestKeys`, `ApiTokens`, `IdempotencyKeys`, `Deployments`, `MetricSamples`, `MetricRollups`, `ThresholdBreaches`, `DeploymentControlActions`, `ApprovalPolicies`, `Approvals`, `WebhookSubscriptions`, `WebhookDeliveries`, `WebhookDeliveryAttempts`, `ChangeRequests`, `CabMeetings`, `AiActions`, `AiWorkspaceSettings`, `AiAllowancePeriods`, `AiUsageLedger`, `AiCreditPacks`, `EmailOutbox`, `EmailSuppressions`, `NotificationPreferences`, `CabMeetingSeries`, `InboundWebhookEndpoints`, `InboundWebhookDeliveries`, `JiraWritebackSettings`, `JiraWritebacks`, `ExecDigestSettings`, `ExecDigestRecipients`, `ExecDigestSends`, `ScheduledReports`, `ScheduledReportRecipients`, `ScheduledReportSends`, `ServiceNowWritebackSettings`, `ServiceNowChanges`, `ServiceNowCabObservations`, `GitHubInstallations`, `GitHubRepositories`, `GitHubPullRequests`, `GitHubTags`, `GitHubManifests`, `GitHubManifestItems`, `TenantIdentityProviders`, `TenantIdpCertificates`, `TenantGroupRoleMappings`, `ScimTokens`, `ScimUsers`, `ScimGroups`, `ScimGroupMembers`, `SsoAssertionReplays`, `TenantKeys`, `SecretAccessLog`, `Jobs`, `JobSchedules`, `Microsoft365Settings`, `Microsoft365Items`, `SlackConnections`, `SlackUserLinks`, `SlackMessages`, `SlackEvents`, `GitHubProtectionApps`, `GitHubProtectionRules`, `GitHubProtectionDecisions`, `TenantSubscriptions`, `TenantAddOns`, `BillingInvoices`, `BillingEvents`, `TenantOffboardings`, `OffboardingChecklistItems`, `TenantExports`, `TenantLegalHolds`, `TenantDeletionCertificates` | `"TenantId" = app_tenant()`, and for a table with `WorkspaceId` the workspace named is visible (the tenant's own); `WorkspaceMembers` also needs a visible person |
| **child** (44) | `TeamMembers` (via TeamId->Teams), `TemplateGates` (via TemplateId->TrainTemplates), `TemplateSteps` (via TemplateId->TrainTemplates), `TemplateTasks` (via TemplateId->TrainTemplates), `TemplateMilestones` (via TemplateId->TrainTemplates), `TemplateCommSchedule` (via TemplateId->TrainTemplates), `ChangeRecords` (via ReleaseTrainId->ReleaseTrains), `AffectedCIs` (via ReleaseTrainId->ReleaseTrains), `DeploymentWindows` (via ReleaseTrainId->ReleaseTrains), `BundledProducts` (via ReleaseTrainId->ReleaseTrains), `StageGates` (via ReleaseTrainId->ReleaseTrains), `GateTransitions` (via StageGateId->StageGates), `GateWaivers` (via StageGateId->StageGates), `ChecklistTasks` (via StageGateId->StageGates), `Attachments` (via ReleaseTrainId->ReleaseTrains), `RunbookSteps` (via ReleaseTrainId->ReleaseTrains), `StepDependencies` (via StepId->RunbookSteps), `RunbookRuns` (via ReleaseTrainId->ReleaseTrains), `StepExecutions` (via RunId->RunbookRuns), `Blockers` (via ReleaseTrainId->ReleaseTrains), `KnownIssues` (via ReleaseTrainId->ReleaseTrains), `GoNoGoDecisions` (via ReleaseTrainId->ReleaseTrains), `GoNoGoConditions` (via DecisionId->GoNoGoDecisions), `PostImplementationReviews` (via ReleaseTrainId->ReleaseTrains), `PirActions` (via PirId->PostImplementationReviews), `FreezeOverrides` (via ReleaseTrainId->ReleaseTrains), `Baselines` (via ReleaseTrainId->ReleaseTrains), `ExternalLinks` (via ReleaseTrainId->ReleaseTrains), `CommTemplates` (via ReleaseTrainId->ReleaseTrains), `CommSchedule` (via ReleaseTrainId->ReleaseTrains), `CommDispatches` (via CommTemplateId->CommTemplates), `UserSessionState` (via UserId->Users), `MetricSnapshots` (via ExportJobId->ExportJobs), `SessionRevocations` (via UserId->Users), `ParsePreviews` (via ReleaseTrainId->ReleaseTrains), `TrainMilestones` (via ReleaseTrainId->ReleaseTrains), `TrainEnvironments` (via ReleaseTrainId->ReleaseTrains), `DeploymentEvents` (via DeploymentId->Deployments), `ApprovalPolicyRequirements` (via PolicyId->ApprovalPolicies), `ApprovalDecisions` (via ApprovalId->Approvals), `CabAgendaItems` (via MeetingId->CabMeetings), `CabAttendees` (via MeetingId->CabMeetings), `CabDecisions` (via ChangeRequestId->ChangeRequests), `MilestoneDependencies` (via MilestoneId->TrainMilestones) | the parent row is visible: `EXISTS (SELECT 1 FROM <parent> p WHERE p."Id" = <child>."<parent column>")` |
| **chain** (1) | `AuditChainHeads` | the chain is a visible workspace, or `'*'` (host-wide rows) for the default tenant |
<!-- RLS-POLICIES:END -->

How it is wired:

- **The tenant is the transaction's.** Every transaction the app opens on Postgres starts with `SELECT set_config('app.tenant_id', '<tenant id>', true)` (transaction-local, so a pooled connection never carries a tenant to the next request): `PgTenantTransactionInterceptor`, next to `SqliteConnectionInterceptor` in `src/ReleaseMgmt.Infrastructure/Persistence/Postgres/PgTenantSession.cs`. A statement outside an explicit transaction is its own transaction, where a transaction-local setting would be gone before the statement ran, so `PgTenantConnectionInterceptor` also sets it for the connection's lease (`set_config(..., false)`); Npgsql resets session state when the connection returns to the pool, and a test proves no tenant leaks to the next flow. `app_tenant()` reads it and **raises SQLSTATE `RE002` when none is set**: a query that runs without a tenant fails, it does not quietly return nothing. REOS-229 wired this in; before it the policies were generated and proven in the oracle but the app ran as a role that was not held by them.
- **Where the tenant comes from.** The context's own (`ReleaseDbContext.TenantId`: the signed-in person's, `TenantScope.Enter`, set by `WorkspaceResolution` after it has read the account), else the tenant of the workspace the flow entered (a background pass inside `WorkspaceScope.Enter(ws)`: read once through the host role and remembered, because a workspace never changes tenant). Neither: none is set and the first query fails `RE002`. No header, query value or cookie ever names a tenant. A background service's outer loop is host-wide and lists tenants and workspaces as the host role; each pass then enters one workspace and so one tenant, per transaction.
- **Roles (REOS-229).** Two Postgres roles, made once per server by `tools/pg_roles.sql` (run by a superuser, passwords from your secret store through `psql -v`, never a file in git):

  | Role | Attributes | Connection string | Used for |
  |---|---|---|---|
  | application (`reos_app`) | `LOGIN NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE`, owns nothing | `Db:Postgres:ConnectionString` | every request and every per-workspace background pass: held by the policies |
  | host (`reos_host`) | `LOGIN NOSUPERUSER BYPASSRLS`, owns the database and its tables | `Db:Postgres:HostConnectionString` (required: the host does not start without it) | applying the schema and the policies at start, the sign-in lookup (an account is found by email or identity-provider subject *before* its tenant is known), start-up seeding, and the outer loop of background services: any flow that declared `TenantScope.HostWide()` / `WorkspaceScope.HostWide()` with no tenant and no workspace entered |

  `Db:Postgres:ApplicationRole` names the role the host grants rights to (default `reos_app`). At every start the host role grants it `SELECT, INSERT, UPDATE, DELETE` on the tables and `USAGE, SELECT` on the sequences in the schema and withholds the schema marker table, so the application role can use the data but cannot change the schema; a role that does not exist stops the start. Both connection strings come from the environment (`Db__Postgres__ConnectionString`, `Db__Postgres__HostConnectionString`) or the host's secret store, never a committed file (rule 11). `FORCE ROW LEVEL SECURITY` means even the table owner is under the policies; only a superuser or a `BYPASSRLS` role passes, which is why the host role says so (`HostWide`) wherever it is used.
- **Routing in code.** `PostgresContextFactory` hands the application role's context to every flow except one that is host-wide with nothing narrower entered (host role). A flow that entered nothing and declared nothing gets the application role and no tenant: `RE002`, which is the fail-fast the strict mode (`Tenancy:RequireTenantContext`) does earlier, at context creation, on any provider. A new background service or sign-in path therefore declares itself: `HostWide()` for the outer loop, `WorkspaceScope.Enter` per workspace.
- **Triggers run as the invoker**, so the policies apply inside them too: the audit rows a trigger writes carry the tenant (they are stamped from the workspace) and satisfy `WITH CHECK`.
- **The proof in the app** (REOS-229): `tests/ReleaseMgmt.Infrastructure.Tests/TenantRlsRuntimeTests.cs` (a request with no tenant fails `RE002`; a cross-tenant read returns nothing even with `IgnoreQueryFilters()`; a row cannot be written for another tenant; the tenant is per transaction and does not leak through the pool; a workspace pass resolves its tenant; the sign-in lookup needs the host role), and the CI jobs `dotnet-postgres` and `e2e-postgres`, which run the whole .NET and Playwright suites as the application role (`REOS_PG_APP_DSN`, `E2E_PG_APP_*`).
- **The proof in the oracle** is `python3 tests/reference/test_rls.py` (CI: `schema-oracle-postgres.yml`): as a non-bypass application role and as the table owner, with no `WHERE` naming the tenant anywhere, no tenant fails (`RE002`), each tenant sees only its own rows in every family, another tenant's row cannot be read, updated, deleted, moved to or added under, and every table is enabled and forced.

## Silo option (designed, not built)

A large or regulated customer may need its own database rather than rows in a shared one. The design, so the pooled model does not close the door:

1. `Tenants` gains a `DatabaseRef` (a name resolved through configuration, never a connection string in the table: credentials only through Data Protection, rule 11). A tenant with none is pooled.
2. One `IDbContextFactory` per database; the request's tenant (already known from the session, before any query) picks the factory. Everything below the factory is unchanged, so a silo tenant keeps `TenantId` on its rows and RLS stays on: the silo is a second line, not a replacement.
3. Migrations run per database (the existing startup migration, once per silo); the host role connects to each. A silo database is restored on its own (backup/restore and the DR drill take a database as their unit already).
4. What it costs: connection pools per silo, a migration roll-out that is no longer one transaction, cross-tenant reporting by the operator needs a fan-out, and an upgrade window per silo. That is why it is for the few customers who need it.

## Upgrade 028

`db/upgrades/028_tenant_model.sql`: `Tenants` and its `default` row; `TenantId` added in place to `Users`, `Workspaces` and the 65 root tables (the column DEFAULT puts every existing row in the default tenant; nothing is rebuilt); all triggers dropped and re-created in file order (132 new, 5 changed); 2 indexes. `tests/reference/test_upgrades.py` upgrades a populated database and proves every column of every row of every table is identical afterwards, every workspace is inside `default`, and the new rules are live. Running it twice is refused and changes nothing (the guard).

## Single sign-on and SCIM (REOS-200, upgrade 029)

A tenant's identity-provider connection, its SAML certificates, its group-to-role table, its SCIM tokens, people and groups and its replay cache are tables **of the tenant** (`TenantId`, no `WorkspaceId`): `docs/SSO_SCIM.md`. Triggers keep them inside the tenant and refuse an identity of one tenant on an account of another; sign-in entry points name the tenant by address (`/sso/<tenant>/...`), SCIM by token, and neither ever by a header, cookie or body.

## Background jobs (REOS-201, upgrade 031)

`Jobs` and `JobSchedules` are tables **of the tenant** (`TenantId`, no `WorkspaceId`): a job belongs to one tenant (host-wide work to `default`), a trigger keeps it there, the claim gives each tenant its turn and its own ceiling on jobs running at once (`docs/JOB_QUEUE.md`), and the operations screen and `/api/v1/jobs` show only the signed-in person's tenant (another tenant's job answers 404).

## Not done

See `docs/QUESTIONS.md`, Q-199.

## Regions and data residency (REOS-204)

A tenant is pinned to a region (`us` or `eu`) by configuration, and a stack only writes the tenants of its own region; every data, backup, log and support location is resolved through `ResidencyPolicy` and refused outside the region. No schema change: `docs/RESIDENCY.md` (policy, scope, sub-processors, the per-region restore drill) and Q-204.

## Export, deletion and offboarding (REOS-205, upgrade 036)

A tenant can take a full export and leave: `TenantOffboardings`, `OffboardingChecklistItems`, `TenantExports`, `TenantLegalHolds` and `TenantDeletionCertificates` are tables **of the tenant** (`TenantId`, no `WorkspaceId`, no key to a person or workspace: they outlive both). The deletion purges every other table's rows of the tenant (classified by `TenantDataMap`, which a test keeps equal to the RLS generator's `CHILD_PARENT`), keeps the audit log for `Retention:AuditYears`, and issues an immutable certificate. `docs/OFFBOARDING.md`.

