<!-- Appendix to docs/reviews/FABLE-REVIEW-2026-12.md. Area reviewer's full notes, verbatim apart from path clean-up. Severities here are the area reviewer's first rating; the canonical rating is the table in the main document. -->

# GAP review: promised vs built, tested and operable

Reviewed at `0c317c1` (2026-12-20), read-only. `dotnet` is not installed, so nothing .NET was built or run; every .NET claim is from reading code. Python tools that do not write to the repo were run (`tests/reference/test_upgrades.py`: 0 failures; `tests/tools/test_dockerfile.py`: 9 OK, 1 skipped). The web app was built on a scratch copy to measure the bundle.

Method notes
- Endpoints: the 599 routes in `tests/ReleaseMgmt.Api.Tests/EndpointRoleMatrixTests.cs` (which fails on any unmapped route) were each turned into a regex and searched for in all `tests/ReleaseMgmt.*/**/*.cs` except the matrix, `AuthzScanTests.cs` and `PublicApiContractTests.cs`, then in `tests/e2e/specs`. The 39 misses were re-checked by hand (tests build URLs with helpers and loops).
- Screens: every `View` in `src/ReleaseMgmt.Web/src/route.ts` was searched for in `tests/e2e/specs/*.ts` as a path literal.
- "Not done" promises: every `### Not done (...)` / `not done, not pretended` block in `docs/QUESTIONS.md` (33 blocks) was read and the important ones re-checked against `src/`.

---

## A. Promised, not built (or stubbed)

### GAP-01: The container image cannot be built since `analytics.pg.sql` was embedded, and cannot start on Postgres
- Category: A/E   - Rank: value High, risk High
- Evidence: `src/ReleaseMgmt.Infrastructure/ReleaseMgmt.Infrastructure.csproj:35` embeds `..\..\db\analytics.pg.sql` (added by `6cb858c`). `Dockerfile:22` copies only `db/schema.sql db/analytics.sql`; `.dockerignore:9-10` re-admits only those two, so the file is not even in the build context. `dotnet publish` in the `publish` stage will fail on the missing embedded resource (not run: no dotnet, no docker daemon; high confidence from the three files). Separately, `PgSchemaMigrator.LoadSchema` (`src/ReleaseMgmt.Infrastructure/Persistence/Postgres/PgSchemaMigrator.cs:23-36`) needs either `Db:Postgres:SchemaFile` or `tools/gen_pg_schema.py` plus a `python3` interpreter found "upward from the application directory"; the runtime stage (`Dockerfile:29-49`) has neither Python, nor `tools/`, nor a pre-generated schema file. `tests/tools/test_dockerfile.py` passes (lint only, `test_image_builds` skipped) and no workflow builds the image (`grep "docker build\|build_image" .github/workflows` = 0). `docs/RUNBOOK_OPERATIONS.md` §20 already says "the image has never been built or run".
- Recommendation: copy `db/analytics.pg.sql` (and allow it in `.dockerignore`); generate the Postgres schema at image build (`python3 tools/gen_pg_schema.py > /app/db/schema.pg.sql` in a build stage) and set `Db__Postgres__SchemaFile`; add a CI job that runs `tools/build_image.py --smoke` on ubuntu, once on SQLite and once against a Postgres service. Extend `test_copied_sources_exist` to cover every `EmbeddedResource`.
- Effort: S   - Schema change: no   - Needs human decision: no

### GAP-02: Postgres has no schema upgrade path: the next schema change strands every Postgres database
- Category: A/C/E   - Rank: value High, risk High
- Evidence: `PgSchemaMigrator.cs:11-14`: "forward-only and for an empty database: a database whose marker differs from the schema this build generates ... stops the start ... the Postgres upgrade path is a later story". `Program.cs:300-301` calls it at every start. `db/upgrades/001..038` are SQLite DDL; `migrate --expand-only` refuses Postgres (`Program.cs:76`, `SqliteOnlyVerbRefusal`). `docs/BLUE_GREEN.md` §5 says the Postgres counterpart is not built. D59 makes Postgres the SaaS database; D66 keeps SQLite self-hosted.
- Recommendation: before any tenant data lives on Postgres, build a Postgres migration chain (numbered `db/upgrades-pg/NNN.sql` generated from the same schema diff, a marker table with the chain position, and a parity test "baseline + pg upgrades == generated schema", as `tests/reference/test_upgrades.py` does for SQLite). Add a Postgres mode to `tools/upgrade_audit.py` (e.g. `CREATE INDEX CONCURRENTLY`, no rewrite).
- Effort: L   - Schema change: no (tooling)   - Needs human decision: yes (strategy: generated diffs vs hand-written)

### GAP-03: Row-level security is generated and proven in an oracle, but the application never applies or uses it
- Category: A/C   - Rank: value High, risk High
- Evidence: `docs/TENANCY.md:30` promises "Isolation that does not depend on the application being right is the Postgres edition" and `:47` "The app opens each transaction with `SELECT set_config('app.tenant_id', ...)`". `grep -rn "set_config\|app_tenant\|app.tenant" src --include=*.cs` = 0 hits. `PgSchemaMigrator.LoadSchema` runs `gen_pg_schema.py` with no argument, and the policies are only emitted by `--rls` (`tools/gen_pg_schema.py:762-788`), so the runtime schema has no RLS. `docs/QUESTIONS.md:2347` (Q-199f) lists it as not done; still open. On Postgres tenant isolation is the EF query filters and triggers only, the same as SQLite.
- Recommendation: a `DbConnectionInterceptor`/transaction hook that sets `app.tenant_id` from `TenantScope` (and a `BYPASSRLS` host role for `HostWide`), apply `rls_statements()` in `PgSchemaMigrator`, connect as a non-owner role, and run the Api suite with RLS on in `dotnet-postgres.yml`.
- Effort: L   - Schema change: no (generated policies)   - Needs human decision: no

### GAP-04: The regional Terraform stack does not run the app the way the app needs to run
- Category: A/E   - Rank: value High, risk High (when REOS-220 is funded)
- Evidence: `infra/modules/region/main.tf:478-498` task definition sets only residency, tenancy and KMS variables: no `Db__Provider=Postgres`, no connection string secret, no `Db__Postgres__SchemaFile`, no `Realtime__Backplane=Redis`, no `Jobs__Queue__*` keys, no volume. Result as written: each Fargate task opens its own empty SQLite file at `/app/data/releasemgmt.db` on ephemeral storage, the RDS instance and ElastiCache are created and unused, every host runs every in-process loop, and a SignalR push reaches only its own host. The `migrate` task (`main.tf:578-582`) runs `migrate --expand-only`, a SQLite-only verb, against its own empty file. Logs: the app has one Serilog sink, a file (`Program.cs:95`), while the task uses the `awslogs` driver (stdout only), so CloudWatch receives nothing from the application. `docs/reviews/REOS-220.md` F13 (no NAT/route tables) is also still open. Nothing has ever been planned or applied (Q-220i).
- Recommendation: treat `infra/` as a sketch until GAP-01..03 are done; then add the env/secrets wiring, a console (JSON) log sink switched by config, the queue keys, the backplane, and fix F13. Add `tools/infra_audit.py` rules: "task definition sets Db provider", "log driver matches a sink".
- Effort: M   - Schema change: no   - Needs human decision: yes (spend, NAT vs endpoints)

### GAP-05: Optimistic concurrency (rule 3, `If-Match` -> 409) is not atomic on Postgres
- Category: A/C   - Rank: value High, risk High
- Evidence: CLAUDE.md rule 3. `ServiceBase.VersionMismatch` (`src/ReleaseMgmt.Infrastructure/Services/ServiceBase.cs:80`) compares in memory; `grep -rn "IsConcurrencyToken\|DbUpdateConcurrencyException" src` = 0. SQLite serialises writers with `BEGIN IMMEDIATE`; Postgres runs READ COMMITTED, so two requests with the same `If-Match` can both pass and the second silently overwrites. `docs/QUESTIONS.md:3130` (Q-224a) records it as "Built to, not decided ... the other ~80 services were not audited"; advisory locks were added only where a test failed (allowance, job lease, export claim). Previously noted in `docs/reviews/REOS-224.md` §4, still open.
- Recommendation: make `Version` an EF concurrency token on every versioned entity and map `DbUpdateConcurrencyException` to the existing 409-with-current-row (option 2 of Q-224a). Add a Postgres-only test that races two `If-Match` writes on a gate and a task.
- Effort: M-L   - Schema change: no   - Needs human decision: yes (Q-224a asks which option)

### GAP-06: Tenant export, tenant deletion and the audit purge answer 501 on Postgres; the built-in backup takes none
- Category: A/C/E   - Rank: value High, risk High (GDPR / D59)
- Evidence: `OffboardingService.cs:304-314, 508, 692` (`RequireSqliteAsync` -> `ProviderNotSupportedException` -> 501 in `DbRuleExceptionHandler.cs:42-45`). `BackupService.cs:50-57` raises one `Backup/NotSupportedOnPostgres` alert and backs nothing up. `restore`, `verify-audit` and `migrate` CLI verbs refuse Postgres (`Program.cs:30,40,76`). The SaaS edition (the one that needs offboarding, `docs/OFFBOARDING.md`) is the Postgres one.
- Recommendation: port export/deletion to provider-neutral catalog reads (`information_schema`) and a neutral archive format; document and test the managed-Postgres backup/PITR path (a restore drill job against a Postgres service in CI); a Postgres `verify-audit`.
- Effort: L   - Schema change: no   - Needs human decision: no

### GAP-07: The pilot (M8 "Done when") has not happened; every external integration is proven only against recorded fakes
- Category: A   - Rank: value High, risk High
- Evidence: `docs/MILESTONES.md:69` ("the pilot RTE runs a real release without a spreadsheet and a Governance Officer accepts its evidence pack"); REOS-208 open. Unticked human checklists: `JIRA_WRITEBACK_CHECKLIST.md` 30/30, `MICROSOFT365_CHECKLIST.md` 24/24, `SERVICENOW_WRITEBACK_CHECKLIST.md` 21/21, `SSO_IDP_CHECKLIST.md` 3 prerequisites + trial, `PILOT_GUIDE.md` 11, `HANDOFF.md` §11 17; Slack and GitHub (App and protection rule) trials in `docs/SLACK.md`, `docs/GITHUB_APP.md`, `docs/GITHUB_PROTECTION.md` not run; real KMS (AWS/GCP clients are interfaces, `CloudKmsProviders.cs`), real email clients, a real AI key (Q-212), a real billing provider (only `SandboxBillingProvider`). `SAFARI_CHECKLIST.md` has an owner "Pass" with no per-line results.
- Recommendation: one integration trial week with throwaway tenants (Jira Cloud free, ServiceNow PDI, Entra + Keycloak, GitHub free org, Slack dev workspace, M365 dev tenant); record wire captures back into the `Recorded*` fakes; then the pilot.
- Effort: L (human)   - Schema change: no   - Needs human decision: yes

### GAP-08: Features with a complete API and no screen
- Category: A   - Rank: value Med, risk Low
- Evidence (grep of `src/ReleaseMgmt.Web/src` for the route literal = 0 hits each):
  - Jira write-back settings, approval queue, OAuth consent (`JiraWritebackEndpoints.cs`; `grep -rl writeback` in Web finds only servicenow and microsoft365). QUESTIONS:1843 "A screen" not done, still open.
  - Inbound webhook receivers (`InboundWebhookEndpoints.cs:58-83`, `grep inbound-webhooks` = 0). QUESTIONS:1771.
  - Ingest keys (`grep ingest-keys` = 0) although the Service catalog and Deployments screens tell people to use "the ingest API".
  - Approval policies (`/approval-policies*`, 7 routes, `grep approval-policies` = 0): policies can only be created over the API.
  - AI natural-language query / MCP (`/ai/query`, `grep ai/query` = 0). QUESTIONS:2014, 2020.
  - Tenant onboarding/suspend/rename (only "create in region" in `Admin.tsx:366`; Q-199c, Q-221e).
- Recommendation: Jira write-back and approval policies first (they gate features the product advertises); the others can be Integrations sub-pages.
- Effort: M each (S for ingest keys)   - Schema change: no   - Needs human decision: no

### GAP-09: The Audit screen still tells users the log is "Not hash-chained or signed yet" although the chain is built and verified hourly
- Category: A/D   - Rank: value Med, risk Med (a Governance Officer is told the control does not exist)
- Evidence: `src/ReleaseMgmt.Web/src/AuditViewer.tsx:38, 51, 104`; server returns `hashChained, status, sealedRows, pendingRows, firstBad, verifiedAt, headHash` (`AuditEndpoints.cs:36-40`) and the UI reads none of them beyond the type (`grep "sealedRows\|firstBad\|recheck" src/ReleaseMgmt.Web/src` = type line only). `tests/e2e/specs/audit.spec.ts` asserts the stale copy. Previously noted in QUESTIONS Q-1118, still open.
- Recommendation: show chain state (Verified/Failed, verifiedAt, first bad row, "Re-check now"), drop the per-event "Not signed" line or reword, update the spec.
- Effort: S   - Schema change: no   - Needs human decision: no

### GAP-10: "AI assistant" sidebar entry opens a page saying nothing is built
- Category: A/D   - Rank: value Low, risk Low
- Evidence: `shell/nav.ts:40` (`placeholder: 'ai'`), `shell/Placeholder.tsx:12-16` ("nothing is built behind it yet") while risk score, readiness summary, release/runbook/PIR drafting and the AI inventory are all shipped.
- Recommendation: make it the AI hub (links to the built features, allowance, kill switch) or host the query box of GAP-08.
- Effort: S   - Schema change: no   - Needs human decision: no

### GAP-11: Scheduled work that exists only as an endpoint nobody calls
- Category: A   - Rank: value Med, risk Med
- Evidence: `POST /ai/summary:batch` (`AiSummaryEndpoints.cs:31-32`, "The scheduled path") has no caller in `src` (QUESTIONS:2043). `POST /tenant-secrets/keys:rewrap` and `:sweep` (`TenantSecretsEndpoints.cs:39-40`): `RewrapAllAsync` is referenced only by the endpoint (QUESTIONS:2464, 2497), so a KEK rotation is not followed by a rewrap unless a person clicks. No train archive: `ReleaseTrains.ArchivedAt` is filtered on (`TrainQueryEndpoints.cs:49`) but never set anywhere in `src` (Q-038t3 ":archive is still not built").
- Recommendation: register `ai.summary.batch` and `secrets.rewrap` as `JobSchedules`; build `POST /trains/{id}:archive` (service + audit) or drop the column.
- Effort: S-M   - Schema change: no   - Needs human decision: yes (cadence for the batch)

### GAP-12: Durable queue and backplane exist but are off by default; multi-host is opt-in key by key
- Category: A/E   - Rank: value Med, risk Med
- Evidence: `docs/JOB_QUEUE.md:95-105`: each service moves to the queue behind its own key, "default `false`"; `Realtime:Backplane` must be set to `Redis` (`Program.cs:120`). `docs/HANDOFF.md` §6 still says only email and export are on the queue. Two real OS processes on one database were tested for the queue (`MultiProcessJobQueueTests`) but not for the in-process loops.
- Recommendation: a single `Hosting:Mode=MultiHost` switch that turns all queue keys and the backplane on and refuses to start without them; a start-up warning when two hosts heartbeat on one database with loops in-process.
- Effort: S   - Schema change: no   - Needs human decision: no

### GAP-13: Billing is a sandbox; seat limits are not enforced on SCIM provisioning; plan gating is partial
- Category: A   - Rank: value Med, risk Med
- Evidence: only `SandboxBillingProvider` implements `IBillingProvider`; `Billing:Enabled=false` in `appsettings.json`. QUESTIONS:2939: no real provider, no invoices/tax/dunning mail, SCIM not refused at a seat limit (Q-203d), executive analytics and audit export not gated (Q-203g), AI allowance not tied to plan.
- Recommendation: decide the provider (owner), then one adapter + reconciliation against its sandbox; enforce the seat limit in `ScimService`.
- Effort: L   - Schema change: no   - Needs human decision: yes

### GAP-14: Observability stops at in-memory counters and in-app alerts
- Category: A/E   - Rank: value High, risk Med
- Evidence: `docs/OBSERVABILITY.md` and QUESTIONS:2831: meter `ReleaseMgmt` and a `tenant.id` trace tag are emitted but `grep -rn "OpenTelemetry\|AddOtlp\|Prometheus" src` = 0, so nothing leaves the process; counters reset on restart (Q-206b, no history); integration calls from write-back, Slack, M365, email and GitHub are not counted; the public API is not counted; SLO targets are provisional (Q-206a). All alerts are `SyncAlerts` rows + SignalR: when the host is down or nobody is signed in, nobody is told. Logs are plain-text files only.
- Recommendation: add the OTLP exporter behind `Observability:Otlp:Endpoint`, a JSON console sink, and an outbound "operator alert" webhook/email for host-wide alerts (`Backup`, `SyncEngine/Stalled`, `Telemetry/Stalled`, audit chain Failed). Persist one row per tenant per hour for a 30-day SLO window.
- Effort: M   - Schema change: yes (one small table for SLO history) or no (exporter only)   - Needs human decision: yes (targets)

### GAP-15: Gap-analysis proposals accepted in principle and still unbuilt
- Category: A/G   - Rank: value Med, risk Low
- Evidence: `docs/proposals/release-guide-gap-analysis.md` §3. Checked by grep in `src` and `db/schema.sql`: P5 bridge/dashboard reference links (`Bridge` = 0), P8 immutable artifact reference (`ArtifactRef` = 0), P9 time-to-restore metric (`M16`/`TimeToRestore` = 0), per-train roster with backups (`Roster` = 0). Built: P1 (`MinContingencyPct` present), P3 (`RollbackPerformed`), P4 (collision items in `OverviewService`), P2 (`TemplateTasks`). `saas-market-and-gap-analysis.md` §4: G9 (Datadog/PagerDuty/LaunchDarkly = 0), G10 (Jenkins/Argo connectors), G19 SIEM streaming (`siem` = 0), G24 cross-train dependencies (milestone dependencies only), GitLab/Azure DevOps = 0.
- Recommendation: see section G.
- Effort: varies   - Schema change: P5/P8 yes   - Needs human decision: yes

### GAP-16: US holidays are seeded for 2026 and 2027 only
- Category: A   - Rank: value Med, risk Med (silent wrong `DueOn` from January 2028)
- Evidence: `src/ReleaseMgmt.Infrastructure/Services/SeedService.cs:32` (`new[] { 2026, 2027 }`); business-day due dates and the "24 business hours" PIR rule read `Holidays`. Nothing warns when the calendar runs out.
- Recommendation: seed `now.Year .. now.Year+2` at every start (idempotent already) and add a Data quality finding "no holidays defined for next year".
- Effort: S   - Schema change: no   - Needs human decision: no

### GAP-17: `docs/HANDOFF.md` and the runbook are out of date
- Category: A/E   - Rank: value Med, risk Low
- Evidence: `HANDOFF.md` is dated 25 October 2026: §9 says the Service catalog is a placeholder (it is built, `catalog/ServiceCatalog.tsx`), lists SMTP, ServiceNow write-back and "high availability" as out of v1, indexes 154 tickets (now past REOS-228), and names no CAB, AI, SSO, billing or Postgres work. `IMPLEMENTATION_PLAN.md:30` says "the `Team` branch is retired" while CLAUDE.md pushes `main` and `Team` together. `RUNBOOK_OPERATIONS.md` has duplicate section numbers (two §10, two §16, three §20, §21 before §20).
- Recommendation: regenerate the handoff from the repo; renumber the runbook; add a doc-lint to `tests/tools` (unique heading numbers, no dead file references).
- Effort: S   - Schema change: no   - Needs human decision: no

---

## B. Built, not tested (or tested only at one layer)

Overall: endpoint coverage is unusually complete. Every one of the 599 mapped routes is in the role matrix (allow/deny per role, never 5xx), and all but the ones below are also exercised by a behavioural test. Every screen in `route.ts` has at least one Playwright spec.

### GAP-18: Twelve endpoints have only the role-matrix probe at the HTTP layer
- Category: B   - Rank: value Low, risk Low-Med
- Evidence (grep of tests excluding the matrix; service-level coverage noted where found):
  - `POST /gates/{id}:waive` (`LifecycleEndpoints.cs:66`): `grep -rnE ":waive|WaiveAsync|\.Waive\(" tests` = 0 outside the matrix. The waiver request/approve/decline flow is tested; the direct waive action is not. Worth a look: it is a Governance Officer status change.
  - `POST /trains/{id}/pir:schedule` (service `ScheduleAsync` tested once in `PirAfterRollbackTests.cs:118`; no HTTP test).
  - `PATCH /teams/{id}` (`AdminEndpoints.cs:32`; only `POST /teams` is tested).
  - `POST /connectors/Jira/writeback:run`, `POST /jira-writebacks/{id}:retry`, `POST /servicenow-changes/{id}:retry`.
  - `POST /github/installations/{id}:refresh`.
  - `POST /freezes/{id}/override-requests:decline` (`ApprovalEndpoints.cs:76`; the waiver decline is tested, the override decline only at service level, `ApprovalTests`).
  - `GET /scheduled-reports/catalog`, `DELETE /scheduled-reports/{id}/recipients/{recipientId}`.
  - `POST /release-types/{id}:unarchive`, `POST /services/{id}:unarchive`, `POST /approval-policies/{id}:unarchive`.
  - Billing over HTTP: `subscription:cancel`, `PUT /billing/seats`, `credit-packs`, `billing:reconcile`, `add-ons/{key}:cancel` (services are covered in `Infrastructure.Tests/BillingTests.cs`; `BillingApiTests.cs` calls only `/billing`, `/prices`, `/subscription`, `:change-plan`, `/trial`, `add-ons/ai:add`, the webhook).
- Recommendation: one contract test each (happy path + guard); the `:waive` one first.
- Effort: S   - Schema change: no   - Needs human decision: no

### GAP-19: Newer screens are browser-tested against stubbed APIs, so the screen-to-server contract is not exercised end to end
- Category: B   - Rank: value Med, risk Med
- Evidence: `route.fulfill` counts per spec: `sso.spec.ts` 16, `github.spec.ts` 11, `webhooks.spec.ts` 11, `deployment-gate.spec.ts` 10, `slack.spec.ts` 9, `billing.spec.ts` 7, `jobs.spec.ts` 6, `microsoft365.spec.ts` 5, `api-tokens.spec.ts` 5, `offboarding.spec.ts` 4. QUESTIONS confirms by design for billing, offboarding (Q-205h: "answers `/api/v1/offboarding` with a stateful fake"), exec digest and scheduled reports (email off in the e2e host). A field rename on the server passes both the API tests and the spec.
- Recommendation: a typed contract shared by both sides (generate TS types from an OpenAPI document of `/api/v1`, as already exists for the public API) or one unstubbed smoke test per screen with the feature switched on in the e2e host (`Billing:Enabled`, `Offboarding:Enabled`, fake email provider).
- Effort: M   - Schema change: no   - Needs human decision: no

### GAP-20: Data-dependent skips can silently hide chart tests
- Category: B   - Rank: value Low, risk Med
- Evidence: `tests/e2e/specs/analytics.spec.ts:84, 96, 109, 188, 204, 213` (`test.skip(count === 0, 'the demo seed has no chart data in this window')`), `gate-analytics.spec.ts:77`, `redesign-qa.spec.ts:340`, `approvals.spec.ts:130`, `exports.spec.ts:44` (needs a PDF licence). The skip reporter prints only `[sqlite-only]` skips.
- Recommendation: seed relative to the clock so the data always exists and turn these into failures; let the skip reporter fail the run when a non-provider skip count rises above a committed baseline.
- Effort: S   - Schema change: no   - Needs human decision: no

### GAP-21: No coverage measurement, no lint, no dependency audit in CI; SQLite track never runs on Linux
- Category: B/E   - Rank: value Med, risk Low
- Evidence: `coverlet.collector` is referenced in five test projects but no workflow or `tools/regress.sh` passes `--collect`; `oxlint` is a script in `package.json` and `grep -ri oxlint .github tools/regress.sh` = 0; no `dependabot.yml`, CodeQL, `npm audit` or `dotnet list package --vulnerable` (`ls .github` = `workflows` only). `ci.yml` runs the SQLite suites on `windows-latest` and `macos-latest`; ubuntu is used only for the Postgres provider, yet the production image is Linux + (today) SQLite.
- Recommendation: add an ubuntu SQLite leg (nightly is enough), `npm run lint`, a weekly vulnerable-package job, and publish coverage as an artifact without gating.
- Effort: S   - Schema change: no   - Needs human decision: no

### GAP-22: Load, soak and SignalR fan-out are untested in CI and unmeasured on target hardware
- Category: B/E/F   - Rank: value Med, risk Med
- Evidence: `docs/LOAD_TEST.md:15` ("not part of `dotnet test` or CI"), `:102-103` (no SignalR, exports, polling; no soak; 60 s runs), `:88` (100 users fails the per-read limit: Calendar 353 ms, Stream 310 ms). Never run on Postgres. Only `Category=Load` Api tests run in CI (`ci.yml:61`).
- Recommendation: a weekly `run_load_test.py` job that fails on a >25% p95 regression against a committed baseline; a 1-hour soak with the poller, backups and 50 SignalR clients; one Postgres run.
- Effort: M   - Schema change: no   - Needs human decision: no

---

## C. Tested only on SQLite / unproven on Postgres

State today (after `6cb858c`, `4fd9efd`): analytics IS ported (`db/analytics.pg.sql`, generated, `--check` in CI, parity over 36 metrics). The Api and Infrastructure suites run on Postgres per PR (`dotnet-postgres.yml`: PR on `src/** tests/** db/**`, push to main, nightly) and Playwright runs on Postgres (`e2e-postgres.yml`, 3 shards, chromium). The schema oracle, trigger order, parity, RLS policies and the migration rehearsal run in `schema-oracle-postgres.yml`. `ef-postgres-spike.yml` runs on main and nightly. None of the Postgres workflows is a required check (REOS-227 "Not done").

Still SQLite-only (72 `[SqliteOnly*]` attributes; counted with `grep -rn "SqliteOnlyFact(\|SqliteOnlyTheory("`):

| Area | Tests skipped on Postgres | Product consequence on Postgres |
|---|---|---|
| Tenant export, deletion, audit purge | `OffboardingTests` 9, `OffboardingApiTests` 1 | 501 `NotSupportedOnProvider` (GAP-06) |
| Backup, restore, restored-database start | `BackupTests` 5, `BackupBusyTests` 1, `RestoredDatabaseStartupTests` 2, `TenantSecretsTests` 2, `AuditChainTests` 4, `DeliveryOnQueueTests` 1 | no application backup; DR drill (`DrDrill.Tests`) rehearses SQLite files only; RPO/RTO unmeasured |
| Upgrade chain, expand-only migrator, online-migration guard | `UpgradeScriptTests` 2, `UpgradePathTests` 1, `ExpandOnlyMigratorTests` 7, `OnlineMigrationGuardTests` 2 | no upgrade path at all (GAP-02) |
| EF model vs `schema.sql` | `SchemaContractTests` 6, `PersistenceConventionTests` 4 | covered differently (`test_parity.py`), acceptable |
| Analytics against the committed seed fixture | `AnalyticsTests` 3, `ExecutiveAnalyticsTests` 9, `ExecutiveCrossCheckTests` 9 | figures proven by `test_analytics_parity.py` instead; text ordering follows the database collation (Q-198c: needs a `C`-collation database or `COLLATE "C"`) |
| "No secret in the database bytes" | `GitHubAppTests`, `Microsoft365Tests`, `SyncServiceTests` 1 each | proven in the Api suite via `DatabaseHolds` |
| Query plans | `AuditQueryPlanTests` 2 | no Postgres plan test for the audit viewer at 100k rows |
| Legacy webhook URL upgrade, SQLite exception mapping | 2 + 2 | not applicable |

### GAP-23: Postgres claims that have never been exercised
- Category: C   - Rank: value High, risk High
- Evidence: besides GAP-02/03/05/06: (a) no load test, DR drill or blue/green rehearsal on Postgres (`BLUE_GREEN.md` §5, `LOAD_TEST.md`); (b) the audit sealer needed a Postgres-only fix found by one flaky CI run (`REOS-226.md` round 3) and "a flake hunt on Postgres has not been done"; (c) `string.Contains/StartsWith` filters are case-sensitive on both engines but `ORDER BY` text differs by collation (`PgSchemaMigrator.cs:50-53` only warns); (d) cross-browser lanes run SQLite only; (e) `EndpointRoleMatrixTests.cs:754` still accepts a 501 from any non-analytics endpoint on Postgres, so a new SQLite-only feature would pass silently.
- Recommendation: make `dotnet-postgres` and `e2e-postgres` required checks; replace the blanket 501 allowance with an explicit list of the three known routes; add a nightly "repeat the concurrency classes 20x on Postgres" job; fail start-up (not warn) on a non-`C` collation unless a config key accepts it.
- Effort: M   - Schema change: no   - Needs human decision: yes (Q-198c)

---

## D. UI quality

Sampled 40 page components for loading / error / empty handling (grep for `LoadingState|ErrorState|EmptyState|role="alert"`): all redesigned pages have all three. The shared kit (`ui/states.tsx`) also has NoPermission, ReadOnly, Conflict, Stale and SaveFailure states. `grep type="checkbox"|role="switch"` = 0. `grep -E "#[0-9a-fA-F]{3,8}"` and `rgba?(|hsl(` over `src/ReleaseMgmt.Web/src` (css/ts/tsx) = 0: tokens only. 81 of 90 spec files import axe; `a11y-screens.spec.ts` does a keyboard-only tour of every view in both themes. Of the 67 findings in `docs/review/ACCESSIBILITY_AUDIT.md` the ones re-checked are fixed: #1/#11/#12 (`grep "<tr[^>]*onClick"` = 0), #2 (focus-visible rules at `app.css:68-69`), #7/#8 (`App.tsx` title + focus effect), #9/#10 (`rowNav.ts` scoped, moves DOM focus), #16/#47 (`announce.tsx` single live region), #40 (`href="#"` = 0), #53 (skip link).

### GAP-24: No React error boundary: one render exception blanks the whole app
- Category: D   - Rank: value High, risk Med
- Evidence: `grep -rn "ErrorBoundary\|componentDidCatch\|getDerivedStateFromError" src/ReleaseMgmt.Web/src` = 0. `App.tsx` renders ~40 eagerly imported screens under one root; an undefined field in any panel during a live run unmounts everything, including the runbook.
- Recommendation: a boundary around `<main>` and one per Inspector/drawer that shows `ErrorState` with "Reload this page", reports to `/api/v1/client-errors` (a `SyncAlerts`-style log line), and keeps the shell.
- Effort: S   - Schema change: no   - Needs human decision: no

### GAP-25: Everything ships in one 1.39 MB script; the host neither compresses nor sets cache headers
- Category: D/F   - Rank: value Med, risk Low
- Evidence: scratch build of the current tree (`vite build`): `index-*.js` 1,387.55 kB (382.32 kB gzip), `index-*.css` 132.60 kB, `AnalyticsChart` 556.90 kB (lazy). Only the Gallery and the analytics chart are `lazy()` (`App.tsx:64`, `Analytics.tsx:6`); the other ~38 screens (CAB, billing, SSO, offboarding, tenant secrets ...) are static imports (`App.tsx:2-56`), including module screens the workspace may have switched off. `grep "ResponseCompression\|Cache-Control\|OnPrepareResponse" src/ReleaseMgmt.Api` = 0, so Kestrel serves 1.39 MB uncompressed and hashed assets without `immutable` unless a proxy adds both.
- Recommendation: `lazy()` per route (module screens first), `UseResponseCompression` (brotli) and `Cache-Control: public,max-age=31536000,immutable` for `/assets/*`, `no-cache` for `index.html`.
- Effort: S-M   - Schema change: no   - Needs human decision: no

### GAP-26: Remaining small UI defects
- Category: D   - Rank: value Low, risk Low
- Evidence: (a) `release/ReleaseDetail.tsx:94-95` `getChangeRecord(...).catch(() => null)`: a failed load reads as "no change record"; same pattern `Links.tsx:35`. (b) `CommsDrawer.tsx:132, 182` still put `aria-selected` on `<tr>` in a plain table (audit #37). (c) Legacy train panels (`Freezes.tsx:51`, `Governance.tsx:56`, `Closeout.tsx:88-218`) fetch in `useEffect` with no cancellation and no `LoadingState`, so a fast switch between releases can paint the previous release's rows. (d) No i18n layer: all copy is inline English (acceptable for now; noted because Q-214 mentions per-recipient language). (e) The accessibility audit document has no "status" column, so nobody can tell which of the 67 are closed without re-checking.
- Recommendation: fix (a)-(c) in one pass; add a status column to the audit file.
- Effort: S   - Schema change: no   - Needs human decision: no

### GAP-27: No screen-reader or real-device pass; cross-browser sign-off is thin
- Category: D   - Rank: value Med, risk Low
- Evidence: `ACCESSIBILITY_AUDIT.md` header: "no runtime testing with a screen reader"; phone width is a 390 px Chromium viewport (QUESTIONS:2072); `SAFARI_CHECKLIST.md` run record has no per-line results; `tests/tools/contrast_matrix.py` exists but is not in `ci.yml` or `regress.sh` (grep).
- Recommendation: one VoiceOver + NVDA walkthrough of the five core flows; wire `contrast_matrix.py --check` into the `fast` CI part.
- Effort: S (human)   - Schema change: no   - Needs human decision: no

---

## E. Operations

### GAP-28: Backups are plain files on the same disk; keys, secrets, attachments, exports and runtime settings are not backed up by the app
- Category: E   - Rank: value High, risk High
- Evidence: `docs/RUNBOOK_OPERATIONS.md` §6 "What you must add" (off-box copy and the other folders are the operator's job); `grep -n "Encrypt\|Aes\|S3\|Upload" src/ReleaseMgmt.Infrastructure/Backup/*.cs` = 0; `runtime-settings.json` is outside the backup (QUESTIONS:1875, still open); `DR_DRILL.md:109` (attachments uploaded after the last off-box copy are lost while their rows survive). `/healthz` reports `backup = LastSuccessUtc` but a stale backup never makes it unhealthy (`Health.cs`). RPO 15 min is the design interval, "not measured".
- Recommendation: a `Backup:Offsite` target (S3-compatible, client-side encrypted with a key from the KMS provider) that ships the database backup plus a tar of `keys/ secrets/ attachments/ exports/ runtime-settings.json` and verifies by restore weekly; unhealthy when the last success is older than 3 intervals.
- Effort: M   - Schema change: no   - Needs human decision: yes (storage target)

### GAP-29: Missing runbooks: incident response, per-tenant restore, region failover, operator alerting
- Category: E   - Rank: value Med, risk Med
- Evidence: `grep -in "incident\|failover\|on-call\|point-in-time" docs/RUNBOOK_OPERATIONS.md` finds only a budget line (`:292`), credential-leak one-liners (`:361, :365`) and a never-run step (`:533`). No procedure for: a Failed audit chain, a tenant asking for its data as of last Tuesday (the database is shared by all tenants of a stack, so a restore is all-or-nothing), losing a region (`docs/RESIDENCY.md` forbids cross-region copies, so "failover" is restore-in-region only and that is not written down as the answer), or a suspected cross-tenant leak.
- Recommendation: four one-page runbooks; decide and state the per-tenant restore position (restore to a side database, export the tenant, re-import).
- Effort: S-M   - Schema change: no   - Needs human decision: yes

### GAP-30: One `/healthz` for liveness and readiness; no in-app rate limit for signed-in traffic
- Category: E   - Rank: value Med, risk Med
- Evidence: `Health.cs`: 503 when the sync poller or watchdog stalls, so an orchestrator using it as a liveness probe (the `Dockerfile` HEALTHCHECK and the ALB target group both do) restarts or drains a host that can still serve users; job runner, audit sealer and email loops are not in it. `grep -rn "AddRateLimiter\|UseRateLimiter" src` = 0: only the public API gateway and ingest keys are limited; the cookie API relies on a WAF rule that exists only in unapplied Terraform.
- Recommendation: `/livez` (process only) and `/readyz` (database + migrations done); keep `/healthz` for humans. Add ASP.NET `RateLimiter` partitioned by user for writes and by IP for `/auth/*`.
- Effort: S   - Schema change: no   - Needs human decision: no

### GAP-31: Retention exists for queues and deliveries but not for the tables that grow with use
- Category: E   - Rank: value Low, risk Low
- Evidence: purge code exists for Jobs, EmailOutbox, webhook deliveries (in and out), idempotency keys, session revocations, SSO replays, parse previews, telemetry samples, exports (grep `ExecuteDeleteAsync`). Nothing prunes `Notifications`, resolved `SyncAlerts`, `ImportJobs` (Q-048h "an import-history retention job" not built), AI audit rows, or scheduled-report send logs (Q-217f). `Retention:AuditYears` is read only by offboarding (`OffboardingOptions.cs:38`): a live tenant's audit log is never trimmed (probably right, but then the key's name misleads). No per-person erasure or pseudonymisation (`grep -i "anonymi\|erasure" src` = 0): GDPR handling is tenant-level only.
- Recommendation: one `retention.sweep` job with a row per table in config; decide the data-subject position (pseudonymise `Users` on request while keeping audit rows).
- Effort: M   - Schema change: maybe (pseudonymised flag)   - Needs human decision: yes

### GAP-32: Residency and DR evidence is from one machine and a 2 MB database
- Category: E   - Rank: value Med, risk Med
- Evidence: QUESTIONS:2790 (Q-204h), :3117 (Q-221e): "A US and an EU stack were never started side by side"; "per-tenant folders are created but nothing writes tenant data into them"; `RESIDENCY.md:98` RTO measured on 2 MB. `DR_DRILL.md`: Development mode, plain key ring; DPAPI/certificate rings not drilled. Load and DR figures "not on your host" (`HANDOFF.md` §6).
- Recommendation: fold into the REOS-220 first-apply; until then say "designed" rather than "met" in customer-facing text (`docs/reviews/REOS-204-finish.md:24` says "Met").
- Effort: L (needs cloud)   - Schema change: no   - Needs human decision: yes

Checked and fine in operations: the SQLite upgrade chain (`db/upgrades/baseline` + 001..038 == `db/schema.sql`) is tested by `tests/reference/test_upgrades.py` (ran here: 0 failures) and runs in CI on Windows and macOS (`ci.yml:67, 186`); `tools/upgrade_audit.py` enforces expand-only from 028; `UpgradeGuard` refuses an un-upgraded database at start.

---

## F. Performance

### GAP-33: Overview loads every release in the workspace on each request and after each push
- Category: F   - Rank: value Med, risk Med (grows with history)
- Evidence: `OverviewService.cs:53` `db.Set<ReleaseTrains>().AsNoTracking().ToListAsync(ct)` (no status/date predicate; closed releases included for the throughput chart), then `:263-276` runs one `BundledProducts.AnyAsync` and one `FreezeOverrides.AnyAsync` per (open train x overlapping freeze) although the products were already loaded at `:63`. `TrainQueryEndpoints.cs:89` reads all `FreezeWindows` ever and filters in memory.
- Recommendation: project the closed releases to the three columns the chart needs with a date floor; reuse the in-memory products; push the freeze predicate into SQL.
- Effort: S   - Schema change: no   - Needs human decision: no

### GAP-34: Every `TrainChanged` push makes every connected client in the workspace refetch the full list and the shell counters, with no coalescing
- Category: F   - Rank: value Med, risk Med
- Evidence: `TrainsHub.cs:75` sends to the whole workspace group; `App.tsx` `onTrainChanged: () => { refetch(); bumpShell() }` -> `GET /trains` (35 ms unloaded at 200 trains, `LOAD_TEST.md:66`) + approvals + data-quality + host health per client per push; `live.ts` has no debounce (`grep "debounce\|setTimeout" live.ts` = 0); `ServiceBase.PublishAsync` (`:62-70`) also does one query per changed train. A live run with a step action every few seconds and 50 viewers is ~200 requests per action. The load test did not exercise SignalR (`LOAD_TEST.md:102`).
- Recommendation: trailing 500 ms debounce in `useLive`; refetch only the changed train row (`GET /trains/{id}` summary) when the list is on screen; skip shell counters unless the push kind can change them.
- Effort: S   - Schema change: no   - Needs human decision: no

### GAP-35: Index and paging notes
- Category: F   - Rank: value Low, risk Low
- Evidence: the audit viewer's entity-type filter was fixed in code, and the suggested `AuditEvents(EntityType, Id)` index was not added (`LOAD_TEST.md:81`, Q-052b); `IX_Audit_Entity` is `(EntityType, EntityId)` (`db/schema.sql:5137`). `Notifications` has `IX_Notif_User(UserId, ReadAt, CreatedAt)` but no workspace-leading index although every query now carries the workspace filter. `GET /trains` has no paging (bounded by "open + 30 days", fine at pilot size). Analytics: 15 parallel metric requests per page load (Q-047a) on one SQLite file; fine at 100k audit rows, unmeasured on real history (`LOAD_TEST.md:105`).
- Recommendation: add the audit index with the next schema upgrade; measure analytics on a year of synthetic realistic history on both engines.
- Effort: S   - Schema change: yes (one index)   - Needs human decision: no

---

## G. Product enhancements worth doing (max 15)

| # | Enhancement | Value | Effort | Source |
|---|---|---|---|---|
| G1 | Audit integrity panel that shows the hash-chain state and a "verify now" button (GAP-09) | High for Governance Officers; the control exists and is hidden | S | Q-1118 |
| G2 | Jira write-back and approval-policy screens (GAP-08) | High: both are sold features with no UI | M | QUESTIONS:1843, REOS-113 |
| G3 | Reference links on a release and its steps: bridge, dashboards, pipeline runs, `{Bridge}` comm token | High during a live run | M, one table | release-guide P5 |
| G4 | Immutable artifact reference per product (commit SHA / image digest), flagged when `latest` | High for audit traceability; GitHub manifest can prefill it | M, one column | release-guide P8, REOS-170 |
| G5 | Time-to-restore metric (M16) and honest change-fail rate | Med: completes the DORA-style set | M (regenerate fixtures, both dialects) | release-guide P9 |
| G6 | Operator alert channel: host-wide alerts to email/webhook/PagerDuty | High for operability | S-M | GAP-14, G9 |
| G7 | Scheduled readiness-summary batch delivered with the exec digest | Med: endpoint already built | S | QUESTIONS:2043 |
| G8 | "Schedule this" in every Export menu, and delete for a schedule | Med | S | Q-217d |
| G9 | Manifest and dependencies on the release page, calendar and public API | Med | M | QUESTIONS:2191, :2306 |
| G10 | Wake a held GitHub deployment from the gate transition instead of the 30 s poll | Med: faster pipelines | S | Q-171g |
| G11 | Slack/Teams approval prompts sent automatically and updated after the decision | Med-High for adoption | M | Q-173h/i, REOS-172 |
| G12 | SIEM/audit streaming (webhook sink of sealed audit rows, pull cursor API) | High for enterprise buyers | M | saas gap G19 |
| G13 | AI hub page with the query box over the read-only MCP tools | Med | M | QUESTIONS:2020, GAP-10 |
| G14 | Per-train roster with backups, used by escalation | Med | M, one table | release-guide #24 |
| G15 | Tenant onboarding wizard (create tenant, first admin invite, plan/trial, region) | High for SaaS | M-L | Q-199c, Q-221e |

---

## Done well
- Honest documentation: every story has a "Not done" block and they matched the code in every case checked.
- Authorization coverage: a test fails on any unclassified route and probes each role over HTTP.
- UI rules hold mechanically: zero hex colours, zero checkboxes/switches, tokens only, one live region, scoped keyboard navigation, axe in nearly every spec, both themes.
- SQLite upgrade chain is proven equal to the schema contract on every CI run; expand-only audit from upgrade 028.
- Postgres parity work is real: generated schema, trigger order, 573-rule parity, analytics parity, the xUnit and Playwright suites on a Postgres service per PR.
- Fail-fast configuration (residency, SLO values, allowed hosts, key-ring protection warning on every start).
- Retention for every queue-like table; idempotency and lease handling tested with multiple real processes.

## Checked and fine
- 501/NotImplemented in `src`: only the provider refusal (`DbRuleExceptionHandler.cs:44`); no `NotImplementedException`, no TODO/FIXME markers.
- Every `View` in `route.ts` has an e2e spec; module-off pages are Page not found.
- Loading/error/empty states on 36 of 40 sampled components; the four without `LoadingState` are legacy train panels (GAP-26c).
- D44 time labelling: shared `ui/Time.tsx` and `utcTime.ts`; no ad-hoc `toLocaleString` survey was done beyond that (see Unverified).
- Cross-browser skips: none left in specs (`grep browserName.*skip` = 0); lanes run on main and nightly (D65).
- `EF.Functions.Like` case difference on Postgres fixed (REOS-226).

## Unverified / needs runtime check
- GAP-01 build failure: inferred from csproj + Dockerfile + .dockerignore; not executed (no dotnet/docker).
- Whether `POST /gates/{id}:waive` is reachable for a non-waiver flow and what it audits: route read, service not traced.
- Bundle figures are from a scratch build with freshly installed dependencies (lockfile honoured); gzip sizes are Vite's.
- Postgres behaviour claims (GAP-05) are from code and Q-224a; no Postgres was started here.
- D44 compliance on every timestamp, and contrast figures, were not re-measured.
- Jira ticket states (REOS-208, 220, 222, 223, 228) are as written in the docs; Jira was not queried.

---

## Ranked top 25

| Rank | Id | Title | Cat | Value | Risk | Effort |
|---|---|---|---|---|---|---|
| 1 | GAP-01 | Image cannot build (missing `analytics.pg.sql`) or start on Postgres | A/E | High | High | S |
| 2 | GAP-02 | No Postgres upgrade path | A/C/E | High | High | L |
| 3 | GAP-03 | RLS generated but never applied by the app | A/C | High | High | L |
| 4 | GAP-05 | `If-Match` not atomic on Postgres (no concurrency token) | A/C | High | High | M-L |
| 5 | GAP-06 | Tenant export/delete/purge 501 and no backup on Postgres | A/C/E | High | High | L |
| 6 | GAP-28 | Backups unencrypted, on-box, and exclude keys/secrets/attachments | E | High | High | M |
| 7 | GAP-07 | Pilot not run; all integrations proven on fakes only | A | High | High | L (human) |
| 8 | GAP-04 | Terraform task definition does not wire DB, logs, queue, backplane | A/E | High | High | M |
| 9 | GAP-23 | Postgres workflows not required; blanket 501 allowance; no flake hunt | C | High | High | M |
| 10 | GAP-14 | No telemetry exporter, no history, no operator alerting | A/E | High | Med | M |
| 11 | GAP-24 | No React error boundary | D | High | Med | S |
| 12 | GAP-09 | Audit screen says "not hash-chained" (it is) | A/D | Med | Med | S |
| 13 | GAP-08 | API-only features (Jira write-back, approval policies, inbound hooks, ingest keys, AI query) | A | Med | Low | M |
| 14 | GAP-34 | SignalR push causes workspace-wide full refetch, no debounce | F | Med | Med | S |
| 15 | GAP-30 | Single health endpoint; no rate limit on the cookie API | E | Med | Med | S |
| 16 | GAP-19 | Newer screens e2e-tested against stubs only | B | Med | Med | M |
| 17 | GAP-12 | Queue/backplane off by default; multi-host is key-by-key | A/E | Med | Med | S |
| 18 | GAP-11 | Unscheduled batch/rewrap endpoints; no train archive | A | Med | Med | S-M |
| 19 | GAP-16 | Holidays seeded for 2026-2027 only | A | Med | Med | S |
| 20 | GAP-25 | 1.39 MB single bundle, no compression or cache headers | D/F | Med | Low | S-M |
| 21 | GAP-22 | Load/soak/SignalR not in CI, not on target hardware or Postgres | B/E/F | Med | Med | M |
| 22 | GAP-29 | No incident, per-tenant restore or region-loss runbooks | E | Med | Med | S-M |
| 23 | GAP-33 | Overview loads all releases; per-pair queries | F | Med | Med | S |
| 24 | GAP-13 | Billing sandbox only; seat limit not enforced on SCIM | A | Med | Med | L |
| 25 | GAP-18 | Twelve endpoints with only the role probe (`:waive` first) | B | Low | Low-Med | S |
