using Microsoft.AspNetCore.Authentication;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using ReleaseMgmt.Api;
using ReleaseMgmt.Api.Auth;
using ReleaseMgmt.Api.Sso;
using ReleaseMgmt.Api.Control;
using ReleaseMgmt.Api.Endpoints;
using ReleaseMgmt.Api.Exports;
using ReleaseMgmt.Api.Observability;
using ReleaseMgmt.Api.Reminders;
using ReleaseMgmt.Api.Settings;
using ReleaseMgmt.Infrastructure.Services;
using ReleaseMgmt.Infrastructure.Ai;
using ReleaseMgmt.Infrastructure.Analytics;
using ReleaseMgmt.Infrastructure.Exports;
using ReleaseMgmt.Infrastructure.Reminders;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Backup;
using ReleaseMgmt.Infrastructure.Persistence;
using Serilog;

// CLI verb: `ReleaseMgmt.Api restore <backupFile> <targetDb>` (D3). Runs before the host is built.
if (args is ["restore", var backupFile, var targetDb])
{
    if (DbSettings.SqliteOnlyVerbRefusal(new ConfigurationBuilder().AddEnvironmentVariables().Build(), "restore") is { } restoreRefusal) { Console.Error.WriteLine(restoreRefusal); return 2; }
    BackupRunner.Restore(backupFile, targetDb);
    Console.WriteLine($"Restored {backupFile} -> {targetDb}; integrity_check: {BackupRunner.IntegrityCheck(targetDb)}");
    return 0;
}

// CLI verb: `ReleaseMgmt.Api verify-audit <database file>` (REOS-114) checks the audit hash chain of a database file, or of a copy, without starting the app.
// Prints each chain and, for a broken one, the first row that does not verify; exit code 0 when every chain verifies, 1 when one does not.
if (args is ["verify-audit", _, ..] && (args.Length == 2 || (args.Length == 4 && args[2] == "--anchors")))   // REOS-238: --anchors <audit-anchors.jsonl> also checks the signed head anchors (structure and rows; signatures need the key, see tools/verify_audit_chain.py --key-file)
{
    var auditDb = args[1]; var anchorsFile = args.Length == 4 ? args[3] : null;
    if (DbSettings.SqliteOnlyVerbRefusal(new ConfigurationBuilder().AddEnvironmentVariables().Build(), "verify-audit") is { } verifyRefusal) { Console.Error.WriteLine(verifyRefusal); return 2; }
    var chains = await ReleaseMgmt.Infrastructure.Services.AuditChainService.VerifyFileAsync(auditDb, default, anchorsFile);
    foreach (var c in chains)
        Console.WriteLine(c.Status == "Verified"
            ? $"{(c.ChainId == "*" ? "host-wide rows" : c.ChainId)}: verified, {c.SealedRows} sealed rows, {c.PendingRows} pending"
            : $"{(c.ChainId == "*" ? "host-wide rows" : c.ChainId)}: FAILED at row {c.FirstBad!.Id}: {c.FirstBad.Reason}");
    return chains.Any(c => c.Status != "Verified") ? 1 : 0;
}

// CLI verb: `ReleaseMgmt.Api residency-audit` (REOS-204) audits the effective configuration of this host against the data-residency policy
// (Residency:*): every data, key, secret, attachment, backup and log location inside the stack's own region, no tenant pinned elsewhere. Exit 0 = clean, 1 = findings.
if (args is ["residency-audit"])
{
    var cfg = new ConfigurationBuilder().AddJsonFile("appsettings.json", optional: true).AddEnvironmentVariables().AddCommandLine(args).Build();
    var policy = ReleaseMgmt.Infrastructure.Residency.ResidencyPolicy.From(cfg);
    var findings = (policy.Enabled ? policy.AuditStack(ReleaseMgmt.Infrastructure.Residency.ResidencyPolicy.EffectiveLocations(cfg)) : [new("enabled", "Residency:Enabled", "residency is not enabled on this host")]).ToList();
    // REOS-221: the tenants stored in this stack's database must all be of this stack's region (read-only; a missing database has none to check).
    if (policy.Enabled)
    {
        // REOS-224: the tenants are read from this stack's own database on either provider; a failure to read is a finding, never a skipped check.
        var settings = DbSettings.From(cfg);
        try { findings.AddRange(policy.AuditTenants(await ReleaseMgmt.Infrastructure.Residency.TenantRegionReader.ReadAsync(settings))); }
        catch (Exception ex) when (ex is Npgsql.NpgsqlException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        { findings.Add(new("tenants-readable", settings.IsPostgres ? "Db:Postgres:ConnectionString" : "Db:Path", $"the tenants of the database could not be read ({ex.Message}); run the upgrades (SQLite) or start the host once (Postgres) first")); }
    }
    foreach (var f in findings) Console.WriteLine($"FINDING [{f.Rule}] {f.Subject}: {f.Message}");
    if (findings.Count == 0) Console.WriteLine($"residency audit clean: stack '{policy.StackRegion}', {policy.Regions.Count} regions, {policy.TenantRegions.Count} pinned tenants");
    return findings.Count == 0 ? 0 : 1;
}

// CLI verb: `ReleaseMgmt.Api migrate --expand-only [--upgrades <dir>]` (REOS-204, docs/BLUE_GREEN.md) applies the db/upgrades scripts that bring the database to THIS build's
// schema, in order, each in its own transaction with its guard, and only scripts that are additive (the old colour keeps running against them). It refuses a table rebuild
// or a drop. The database is Db:Path (Db__Path). Exit 0 = done or nothing to do, 1 = a step failed (the database is as before that step), 2 = refused.
if (args is ["migrate", ..])
{
    var cfg = new ConfigurationBuilder().AddJsonFile("appsettings.json", optional: true).AddEnvironmentVariables().Build();   // the two flags are read by hand: a bare --expand-only must not swallow the next argument
    if (DbSettings.SqliteOnlyVerbRefusal(cfg, "migrate --expand-only") is { } migrateRefusal) { Console.Error.WriteLine(migrateRefusal); return 2; }
    if (!args.Contains("--expand-only"))
    {
        Console.Error.WriteLine("migrate runs only with --expand-only: a contract step (a table rebuild or a drop) is never run by this verb; see docs/BLUE_GREEN.md.");
        return 2;
    }
    var dbFile = cfg["Db:Path"] ?? Path.Combine("data", "releasemgmt.db");
    var upgradesDir = (Array.IndexOf(args, "--upgrades") is var ui and >= 0 && ui + 1 < args.Length ? args[ui + 1] : null) ?? cfg["Migrate:UpgradesDirectory"] ?? Path.Combine(AppContext.BaseDirectory, "db", "upgrades");
    return ReleaseMgmt.Infrastructure.Persistence.ExpandOnlyMigrator.Run(dbFile, upgradesDir, Console.Out, Console.Error);
}

var builder = WebApplication.CreateBuilder(args);
// REOS-70: preserveStaticLogger gives each host its own logger (disposed with the host) and leaves the static Log.Logger alone, so hosts in one process
// (the in-process test servers) never write to each other's file. One production host behaves as before: same configuration, enrichers and file sink.
builder.Host.UseSerilog((ctx, cfg) => cfg
    .ReadFrom.Configuration(ctx.Configuration)
    .Enrich.With<IcsTokenRedactor>()   // SEC-B10: feed tokens never reach a sink, whatever the levels or the format
    .Enrich.With<ReleaseMgmt.Api.Observability.TenantLogEnricher>()   // REOS-206: TenantId on every event
    .Enrich.With<LogSanitizer>()   // security review SEC-D5: one event is one line, whatever a logged value holds
    .WriteTo.File(ctx.Configuration["Logging:File"] ?? "logs/releasemgmt-.log", outputTemplate: ReleaseMgmt.Api.Observability.TenantLogEnricher.OutputTemplate, rollingInterval: RollingInterval.Day),
    preserveStaticLogger: true);

var config = builder.Configuration;
TenantScope.Strict = config.GetValue<bool>("Tenancy:RequireTenantContext");   // REOS-199: on for the multi-tenant SaaS edition (a context with no tenant, workspace or host-wide declaration is refused); off for a self-hosted install, which has one tenant
ReleaseMgmt.Infrastructure.Residency.ResidencyPolicy.Enforce(config);   // REOS-204: with Residency:Enabled a host that keeps data, keys, backups or logs outside its own region does not start (fail fast)
AllowedHostsGuard.Enforce(builder.Environment, config);   // REOS-68: outside Development, AllowedHosts must name the host (fail fast)
builder.Services.AddSingleton(ReleaseMgmt.Infrastructure.Services.PublicLinks.From(config));   // REOS-139 / D52: App:PublicBaseUrl; a bad value stops the host here, an unset one means no links
// REOS-198: Db:Provider = Sqlite (default) or Postgres. Db:Path still names where the host keeps its data directory defaults (imports, backups) on either provider.
var dbSettings = ReleaseMgmt.Infrastructure.Persistence.DbSettings.From(config);
var dbPath = config["Db:Path"] ?? "data/releasemgmt.db";
if (!dbSettings.IsPostgres) Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(dbPath))!);
var connectionString = dbSettings.ConnectionString;

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddReleaseMgmtDb(dbSettings);
builder.Services.AddSingleton<IAlertSink, LoggingAlertSink>();
builder.Services.AddSingleton(ReleaseMgmt.Infrastructure.Observability.ObservabilityOptions.From(config));   // REOS-206: SLO targets and alert thresholds (provisional defaults, Q-206a); a bad value stops the host here
builder.Services.AddSingleton<ReleaseMgmt.Infrastructure.Observability.TenantMetrics>();
builder.Services.AddSingleton<ReleaseMgmt.Infrastructure.Observability.ObservabilityEvaluator>();
builder.Services.AddSingleton<ReleaseMgmt.Api.Observability.StatusService>();
builder.Services.AddHostedService<ReleaseMgmt.Api.Observability.ObservabilityWorker>();
builder.Services.AddSignalR();
builder.Services.AddSingleton<Microsoft.AspNetCore.SignalR.IUserIdProvider, ReleaseMgmt.Api.Realtime.UidUserIdProvider>();
builder.Services.AddSingleton<IRealtimePublisher, ReleaseMgmt.Api.Realtime.SignalRPublisher>();   // services take it as an optional ctor argument
builder.Services.AddSingleton<ReleaseMgmt.Api.Realtime.IRealtimeBackplane>(sp => ReleaseMgmt.Api.Realtime.RealtimeBackplanes.From(builder.Configuration, sp.GetRequiredService<ILoggerFactory>(), sp.GetRequiredService<IAlertSink>()));   // REOS-201: Realtime:Backplane = InProcess (default) | Redis; a bad value or an unreachable Redis stops the start (the relay below resolves it)
builder.Services.AddSingleton<ReleaseMgmt.Api.Realtime.RealtimeFanout>();
builder.Services.AddHostedService<ReleaseMgmt.Api.Realtime.RealtimeBackplaneRelay>();
builder.Services.AddHostedService<ReleaseMgmt.Api.Realtime.ServerTimeBroadcaster>();
builder.Services.AddSingleton<ReleaseMgmt.Api.Realtime.HubConnections>();   // REOS-63: live connections by user and session
builder.Services.AddHostedService<ReleaseMgmt.Api.Realtime.HubSessionMonitor>();   // REOS-63: Realtime:SessionRecheckSeconds (default 30)
builder.Services.AddSingleton<INotifier, Notifier>();
builder.Services.AddSingleton<UserProvisioner>();
builder.Services.AddSingleton<IdpIdentityBinder>();   // SEC-B8: organisation sign-in matches the IdP issuer + subject (Q-SEC-B8)
builder.Services.AddSingleton<SessionValidator>();   // REOS-53
builder.Services.AddSingleton<SsoPendingStore>();   // REOS-200: the in-flight tenant sign-ins
builder.Services.AddSingleton<ReleaseMgmt.Infrastructure.Sso.ISessionEvictor, SessionEvictor>();   // REOS-200: deprovisioning closes sessions and live connections at once
builder.Services.AddSingleton<SessionLifetime>();    // SEC-B4/B5: idle and absolute limits, server-side sign-out
builder.Services.AddSingleton<Microsoft.Extensions.Options.IPostConfigureOptions<Microsoft.AspNetCore.DataProtection.KeyManagement.KeyManagementOptions>, KeyRingPermissions>();   // SEC-B12
builder.Services.AddSingleton<Microsoft.Extensions.Options.IConfigureOptions<CookieAuthenticationOptions>, CookieProtectionPurpose>();   // SEC-B11
builder.Services.AddSingleton<TrainLifecycleService>();
builder.Services.AddSingleton<GateService>();
builder.Services.AddSingleton<WaiverService>();
builder.Services.AddSingleton<TaskService>();
builder.Services.AddSingleton<BaselineService>();
builder.Services.AddSingleton<ScheduleService>();
builder.Services.AddSingleton<WindowService>();
builder.Services.AddSingleton<SessionService>();
builder.Services.AddSingleton<RunbookService>();
builder.Services.AddSingleton<PlanStructureService>();   // REOS-81
builder.Services.AddSingleton<RunService>();
builder.Services.AddSingleton<ForecastService>();
builder.Services.AddSingleton<TaskParserService>();
builder.Services.AddSingleton<ChangeRecordService>();
builder.Services.AddSingleton<GoNoGoService>();
builder.Services.AddSingleton<FreezeService>();
builder.Services.AddSingleton<CloseoutService>();
builder.Services.AddHostedService<ReleaseMgmt.Api.Realtime.SessionStateJanitor>();
builder.Services.AddSingleton<AdminService>();
builder.Services.AddSingleton(TemplateGovernanceOptions.From(builder.Configuration));   // REOS-122 (RT7): Templates:* keys for the owner's open questions 8 to 10 (Q-122a)
builder.Services.AddSingleton<TemplateService>();   // REOS-38
builder.Services.AddSingleton<TrainCreationService>();   // REOS-80 new train: blank, from template, clone
builder.Services.AddSingleton<IReadinessService, ReadinessService>();
builder.Services.AddSingleton<SeedService>();
builder.Services.AddSingleton<UserCreationService>();   // REOS-83 add users ahead of their first sign-in
builder.Services.AddSingleton<WorkspaceService>();      // REOS-104 workspaces (D45)
builder.Services.AddSingleton<WorkspaceMembersService>();   // REOS-106 switcher list, create workspace, members
builder.Services.AddSingleton<ReleaseModelService>();   // REOS-107 key, owner, team, branch, on-call, type, target environments
builder.Services.AddSingleton<ReleaseTypeService>();    // REOS-107 / RT1 release types per workspace
builder.Services.AddSingleton<ReleaseVersionService>();   // REOS-117 / RT2 versions: a product version's releases in a chain
builder.Services.AddSingleton<ClientService>();    // REOS-118 (RT3) clients per workspace
builder.Services.AddSingleton<IModuleEntitlements, AllowAllModuleEntitlements>();   // REOS-174: the default; AddBilling (REOS-203) replaces it with the plan's entitlements
builder.Services.AddSingleton<ModuleService>();    // REOS-174 (D56, D57, D63) add-on modules per workspace
builder.Services.AddSingleton<IModuleGate>(sp => sp.GetRequiredService<ModuleService>());
builder.Services.AddAiPlatform(builder.Configuration);   // REOS-183 (D58): the one governed place every AI call goes through
ReleaseMgmt.Infrastructure.Drafts.DraftServiceCollectionExtensions.AddReleaseDrafts(builder.Services);   // REOS-188: drafted release notes and stakeholder messages (uses the AI platform)
ReleaseMgmt.Infrastructure.Runbooks.RunbookDraftServiceCollectionExtensions.AddRunbookDrafts(builder.Services);   // REOS-191: drafted runbook and rollback plans, apply, rehearsal tracking (uses the AI platform)
builder.Services.AddReleaseRisk(builder.Configuration);   // REOS-187: the explainable release risk score and its AI explainer
ReleaseMgmt.Infrastructure.Mcp.McpServiceCollectionExtensions.AddReadOnlyMcp(builder.Services);   // REOS-190: read-only tools, the MCP server and the natural-language query (AI module)
builder.Services.AddSingleton(ChangeRiskConfig.From(builder.Configuration));   // REOS-176: Cab:Risk:* thresholds of the visible risk rules (Q-176)
builder.Services.AddSingleton<ChangeConflictService>();   // REOS-180: derived conflicts, freeze/blackout/overlap
builder.Services.AddSingleton<ChangeRequestService>();   // REOS-175/177 (D56, D63) CAB module: change requests and separation of duties
builder.Services.AddSingleton<CabService>();   // REOS-175 CAB meetings, agenda, attendees
ClientScheduleKinds.OffsetFrom(builder.Configuration[ClientScheduleKinds.OffsetKey]);   // REOS-119 (RT4): a bad Release:OnDemandOffsetDays stops the start
builder.Services.AddSingleton<ClientScheduleService>();   // REOS-119 (RT4) client dates on CERT and Production releases
builder.Services.AddSingleton<EnvironmentService>();    // REOS-109 environments
builder.Services.AddSingleton<ServiceCatalogService>(); // REOS-109 service catalog
builder.Services.AddSingleton<IngestKeyService>();      // REOS-110 per-workspace API keys (hash only)
builder.Services.AddSingleton<IngestLimiter>();         // REOS-110 per-key rate limit, per-address failure budget
builder.Services.AddSingleton(new ReleaseMgmt.Infrastructure.Services.PublicApiOptions   // REOS-161 to 163: PublicApi:* (every key has a default that works untouched)
{
    TokenRequestsPerSecond = config.GetValue("PublicApi:TokenRequestsPerSecond", 20d), TokenBurst = config.GetValue("PublicApi:TokenBurst", 40d),
    WorkspaceRequestsPerSecond = config.GetValue("PublicApi:WorkspaceRequestsPerSecond", 100d), WorkspaceBurst = config.GetValue("PublicApi:WorkspaceBurst", 200d),
    IdempotencyHours = config.GetValue("PublicApi:IdempotencyHours", 24), DefaultPageSize = config.GetValue("PublicApi:DefaultPageSize", 50), MaxPageSize = config.GetValue("PublicApi:MaxPageSize", 200),
});
builder.Services.AddSingleton<ApiTokenService>();       // REOS-162 scoped, hashed, rotatable tokens for /api/public/v1
builder.Services.AddSingleton<IdempotencyService>();    // REOS-163 Idempotency-Key on public POSTs
builder.Services.AddSingleton<DeploymentService>();     // REOS-110 deployments, events, ingest
builder.Services.AddSingleton<GateBoardService>(); builder.Services.AddSingleton<ReleaseMgmt.Infrastructure.Exports.Reports.ReportService>(); builder.Services.AddSingleton<ReleaseMgmt.Infrastructure.Exports.Reports.ReportExportService>();   // REOS-213
builder.Services.AddDataQuality(config);   // REOS-218: the Data quality panel's rules, mutes file and service
builder.Services.AddSingleton<ApprovalQueueService>();  // REOS-94 the approval queue behind the shell's Approvals badge
builder.Services.AddSingleton<MilestoneService>();   // train milestones (Q-0840..)
builder.Services.AddSingleton<MilestoneSlipService>(); builder.Services.AddSingleton<MilestoneDependencyService>();   // REOS-216: slip, dependencies, the Milestones screen
// REOS-35 evidence attachments: stored outside wwwroot (Attachments:Directory), capped at Attachments:MaxBytes (never above the 50 MB schema CHECK)
builder.Services.AddSingleton(new AttachmentOptions(config["Attachments:Directory"] ?? AttachmentOptions.DefaultDirectory, config.GetValue("Attachments:MaxBytes", AttachmentOptions.HardMaxBytes)));
builder.Services.AddSingleton<AttachmentService>();
builder.Services.AddSingleton<AuditQueryService>();   // REOS-38 audit viewer (read-only)
builder.Services.AddSingleton(AnalyticsOptions.From(config));   // REOS-121 (Q-121a): Analytics:FiscalYearStartMonth; a bad value stops the start naming the key
builder.Services.AddSingleton(sp => new PirDueMap(sp.GetRequiredService<DisplayClock>(), PirDue.BusinessDaysFrom(config)));   // REOS-121: PIR due dates for M18 and M24, counted as the reminders count them
builder.Services.AddSingleton<ReleaseMgmt.Api.Auth.AnalyticsScope>();   // REOS-121 (D49): analytics read across the person's own workspaces
builder.Services.AddSingleton<GateAgeMap>();   // REOS-215: business days overdue for the gate analytics
builder.Services.AddSingleton<AnalyticsService>();   // REOS-46 analytics M1-M24 (read-only, own connection)
builder.Services.AddSingleton<CabMinutesBuilder>();   // REOS-181 the CAB minutes PDF (behind RequireModule("cab"))
builder.Services.AddSingleton<PortfolioReportBuilder>();   // REOS-121 the portfolio PDF
if (dbSettings.IsPostgres) builder.Services.AddSingleton<IAnalyticsConnectionFactory>(new PostgresAnalyticsConnectionFactory(dbSettings.ConnectionString, new PgTenantResolver(dbSettings.HostConnectionString ?? dbSettings.ConnectionString), dbSettings.HostConnectionString));   // REOS-198: db/analytics.pg.sql, generated from db/analytics.sql and proven equal on every metric
else builder.Services.AddSingleton<IAnalyticsConnectionFactory>(new SqliteAnalyticsConnectionFactory(connectionString));
builder.Services.AddSingleton<ReleaseMgmt.Api.Sync.SyncHealthService>();   // REOS-42 sync health, connector-wide banner state, webhook allowlist
builder.Services.AddCommunications();   // REOS-43/44 comm library, T-minus schedule, token hydration
builder.Services.AddSyncEngine(config, builder.Environment.IsDevelopment());   // REOS-39/40/41: ITSM connectors, poller, watchdog, credentials (Data Protection)
builder.Services.AddDeploymentControl(config);
ReleaseMgmt.Api.Webhooks.WebhookRegistration.AddOutboundWebhooks(builder.Services, config, builder.Environment.IsDevelopment());   // REOS-164 (D61): signed outbound webhooks, outbox, retries, delivery log   // REOS-111 to 114: telemetry, control webhooks, approvals, the audit hash chain
ReleaseMgmt.Api.Webhooks.WebhookRegistration.AddInboundWebhooks(builder.Services, config);   // REOS-166 (D61): signed inbound webhooks from CI/CD and source control
ReleaseMgmt.Api.Email.EmailRegistration.AddEmailDelivery(builder.Services, config);   // REOS-167 (D61): email delivery behind Notifications:Smtp:Enabled (off by default), preferences, suppression, bounces
// REOS-74 (Q-052e): the key ring is encrypted at rest (certificate, or DPAPI on Windows); outside Development an unprotected ring refuses to start unless opted in.
var keyRing = KeyRingEncryption.Configure(builder.Services.AddDataProtection(), config, builder.Environment);
builder.Services.AddSingleton<AdvisoryService>(); builder.Services.AddSingleton<CalendarService>(); builder.Services.AddSingleton<IcsFeedService>(); builder.Services.AddSingleton<IcsTokenService>();   // REOS-51 calendar + ICS feeds
builder.Services.AddSingleton<OverviewService>();   // REOS-108 overview (B2)
builder.Services.AddPdfExports(config, builder.Environment.IsDevelopment());   // REOS-50: PDF export jobs + worker (QuestPDF)
ReleaseMgmt.Api.Jobs.JobQueueRegistration.AddJobQueue(builder.Services, config);
ReleaseMgmt.Api.Jobs.LoadProbeRegistration.AddJobLoadProbe(builder.Services, config);   // REOS-201 finish C: the load run's observable job type, only when Jobs:LoadProbe:LogPath is set (docs/LOAD_TEST.md section 7)
ReleaseMgmt.Api.GitHubProtection.GitHubProtectionRegistration.AddGitHubProtection(builder.Services, config);   // REOS-171: the deployment protection rule (behind the deployment-gate module)
ReleaseMgmt.Api.Slack.SlackRegistration.AddSlackApp(builder.Services, config);   // REOS-173: Slack app (off until Slack:Enabled and a workspace connects and enables it)   // REOS-201: the durable job queue; the email sender and export renderer move onto it with Jobs:Queue:Email / Jobs:Queue:Exports (off by default)
ReleaseMgmt.Api.Billing.BillingRegistration.AddBilling(builder.Services, config);   // REOS-203 (D57): plans, entitlements and billing: Billing:* (off by default), the sandbox provider, the plan limits, the maintenance worker
ReleaseMgmt.Api.Offboarding.OffboardingRegistration.AddOffboarding(builder.Services, config);   // REOS-205: tenant export, deletion and offboarding: Offboarding:* (off by default), the export, deletion and maintenance jobs on the durable queue
ReleaseMgmt.Api.Offboarding.ProvisioningRegistration.AddProvisioning(builder.Services, config);   // REOS-221: creating a tenant with a region (US or EU): Provisioning:Enabled (off by default)
builder.Services.AddProxyHeaders(config);   // SEC-E5: X-Forwarded-For/Proto from trusted proxies only
builder.Services.AddExceptionHandler<DbRuleExceptionHandler>();
builder.Services.AddProblemDetails();
builder.Services.AddSingleton(new BackupOptions(dbSettings.IsPostgres ? dbSettings.HostConnectionString ?? connectionString : connectionString, config["Backup:Directory"] ?? "data/backups", BackupOptions.DefaultInterval, dbSettings.Provider));
builder.Services.AddSingleton(new PgSchemaSource(() => PgSchemaMigrator.LoadSchema(config)));   // REOS-230: the generated Postgres schema, once per process (the start-up apply and the tenant export's clean-instance check)
builder.Services.AddSingleton<BackupService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<BackupService>());
// REOS-201: backups on the durable queue with Jobs:Queue:Backup (default off: the loop above runs and the schedule lists nothing)
builder.Services.AddSingleton<ReleaseMgmt.Infrastructure.Backup.BackupJobHandler>();
builder.Services.AddSingleton<ReleaseMgmt.Infrastructure.JobQueue.IJobHandler>(sp => sp.GetRequiredService<ReleaseMgmt.Infrastructure.Backup.BackupJobHandler>());
builder.Services.AddSingleton<ReleaseMgmt.Infrastructure.JobQueue.IJobScheduleSource>(sp => sp.GetRequiredService<ReleaseMgmt.Infrastructure.Backup.BackupJobHandler>());
builder.Services.AddNotificationScheduling(config);   // REOS-37: reminders, escalation, inbox, My work, team webhooks
builder.Services.AddCommDispatch(config);   // REOS-45: comm dispatch service, webhook sender, fail-closed default renderer
builder.Services.AddSingleton<ReleaseMgmt.Infrastructure.Comms.ICommDispatchRenderer, ReleaseMgmt.Api.Comms.CommHydrationAdapter>();   // dispatch renders through the REOS-44 hydrator (wins over the fail-closed default)
builder.Services.AddExchange(config, dbPath);   // REOS-48/49: CSV import (preview/commit), CSV/XLSX grid exports

var roleMap = config.GetSection("Auth:RoleMap").Get<Dictionary<string, string>>() ?? new();
var defaultRole = OidcSignIn.DefaultRole(config);   // SEC-B9: unset = an identity in no mapped group is refused
var authority = config["Auth:Oidc:Authority"];
// SEC-B3: outside Development the cookie is Secure and __Host- prefixed whatever scheme reached Kestrel (the runbook puts a TLS proxy in front of plain http).
var httpsCookie = config.GetValue("Auth:Cookie:RequireHttps", !builder.Environment.IsDevelopment());
// SEC-B13: the cookie scheme also answers challenges (401, which the SPA turns into its sign-in page). An OIDC default challenge redirected every background
// API and hub call to the identity provider and planted nonce/correlation cookies each time; organisation sign-in starts only at GET /auth/login.
var auth = builder.Services.AddAuthentication(o =>
{
    o.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
}).AddCookie(o =>
{
    o.Cookie.Name = httpsCookie ? "__Host-releasemgmt.auth" : "releasemgmt.auth";
    o.Cookie.SecurePolicy = httpsCookie ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;
    o.Cookie.HttpOnly = true;
    o.Cookie.SameSite = SameSiteMode.Lax;   // REOS-53: stated, not left to the framework default (Q-053b)
    o.ExpireTimeSpan = SessionLifetime.Idle(config);   // SEC-B4: idle timeout (sliding); the absolute limit is checked below
    o.SlidingExpiration = true;
    o.Events.OnSigningIn = async ctx =>
    {
        await ctx.HttpContext.RequestServices.GetRequiredService<SessionLifetime>().OnSigningIn(ctx);
        SecurityEvents.SignedIn(ctx);   // SEC-E4
    };
    o.Events.OnValidatePrincipal = async ctx =>
    {
        if (await ctx.HttpContext.RequestServices.GetRequiredService<SessionLifetime>().ValidateAsync(ctx))   // SEC-B4/B5
            await ctx.HttpContext.RequestServices.GetRequiredService<SessionValidator>().ValidateAsync(ctx);   // Q-053c
    };
    o.Events.OnRedirectToLogin = SecurityEvents.Unauthenticated;        // 401, never a redirect (SEC-E4 logs it at Debug)
    o.Events.OnRedirectToAccessDenied = SecurityEvents.AccessDenied;    // 403, never a redirect (SEC-E4 logs who and what)
});
if (authority is not null)
{
    auth.AddOpenIdConnect(o =>
    {
        o.Authority = authority;
        o.ClientId = config["Auth:Oidc:ClientId"];
        o.ClientSecret = config["Auth:Oidc:ClientSecret"]; // supplied via env / secret store, never committed (rule 11)
        o.ResponseType = "code";
        o.SaveTokens = false;
        o.GetClaimsFromUserInfoEndpoint = true;
        o.Scope.Add("profile"); o.Scope.Add("email");
        o.Events.OnTokenValidated = ctx => OidcSignIn.OnTokenValidated(ctx, roleMap, defaultRole);   // SEC-B7/B8/B9
        o.Events.OnRemoteFailure = OidcSignIn.OnRemoteFailure;   // REOS-65: a refused or failed sign-in goes back to the sign-in page with a reason code, never a 500
    });
}
auth.AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, IngestKeyAuthenticationHandler>(IngestKeyAuthentication.Scheme, null);   // REOS-110: the push ingest API's key, opens /api/v1/ingest/* only
builder.Services.AddAuthorization(Policies.Configure);

var app = builder.Build();
if (keyRing.Warning is { } keyRingWarning) app.Logger.LogWarning("{Warning}", keyRingWarning);   // every start, until the ring is protected (REOS-74)
else app.Logger.LogInformation("Data Protection key ring protection: {Protector}", keyRing.Protector);
await using (var scope = app.Services.CreateAsyncScope())
{
    using var startupHostWide = ReleaseMgmt.Domain.Common.TenantScope.HostWide();   // REOS-229: start-up (schema, seed, upgrades) works across tenants: the host role on Postgres
    await using var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<ReleaseDbContext>>().CreateDbContextAsync();
    if (dbSettings.IsPostgres)
        await PgSchemaMigrator.ApplyAsync(dbSettings.HostConnectionString ?? connectionString, scope.ServiceProvider.GetRequiredService<PgSchemaSource>().Ddl, app.Logger, default, dbSettings.HostConnectionString is null ? null : dbSettings.ApplicationRole, Enum.TryParse<PgUpgradeMode>(config["Db:Postgres:Upgrade"], ignoreCase: true, out var pgUpgrade) ? pgUpgrade : PgUpgradeMode.Refuse);   // REOS-229: as the host role (owns the tables), which then grants the application role its rights   // REOS-230: Db:Postgres:Upgrade = Expand | Maintenance upgrades an older schema (default: refuse)   // REOS-198: the generated Postgres schema, once, under an advisory lock
    else
    {
        var upgradeState = await UpgradeGuard.EnsureNoManualUpgradePendingAsync(db);   // Q-SEC-B8m: an older database needs its db/upgrades script first
        if (upgradeState == UpgradeState.AheadOfThisBuild)
            app.Logger.LogWarning("The database is ahead of this build: a newer build's expand step has run (docs/BLUE_GREEN.md). Starting without migrating. This is expected for the old colour during a blue/green deploy, and only until it is replaced.");
        else
            await db.Database.MigrateAsync();
        // REOS-73 (Q-053e): webhook addresses stored before the change are encrypted now; idempotent, and before anything reads WebhookDestinations.
        // (Postgres starts from an empty schema built after that change, so there is nothing legacy to upgrade there.)
        await ReleaseMgmt.Infrastructure.Comms.WebhookUrlProtectionUpgrade.RunAsync(connectionString, scope.ServiceProvider.GetRequiredService<ReleaseMgmt.Infrastructure.Comms.IWebhookUrlVault>(),
            app.Services.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime, app.Logger);
    }
    // REOS-230 (Q-198c): text ordering on Postgres follows the database's collation; the supported deployment is byte ordered (LC_COLLATE C, docs/POSTGRES.md). The start logs it (PgSchemaMigrator) and, while it is
    // not, keeps one SyncAlert open (the dashboard and SignalR show it), so a deployment on en_US.UTF-8 is never quietly different from SQLite. Resolved at the first start after the database is recreated with C.
    if (dbSettings.IsPostgres)
        using (ReleaseMgmt.Domain.Common.TenantScope.HostWide())
        using (ReleaseMgmt.Domain.Common.WorkspaceScope.HostWide())
        {
            await PgSchemaMigrator.SyncCollationAlertAsync(await PgSchemaMigrator.ReadCollationAsync(connectionString), scope.ServiceProvider.GetRequiredService<ReleaseMgmt.Infrastructure.Reminders.SyncAlertWriter>());
        }
    // REOS-202: credential files written before per-tenant envelopes are upgraded; idempotent, never loses a credential, failures become SyncAlerts (the app still starts).
    using (ReleaseMgmt.Domain.Common.TenantScope.HostWide())
    {
        var secretsReport = await scope.ServiceProvider.GetRequiredService<ReleaseMgmt.Infrastructure.Secrets.SecretMigrator>().RunAsync();
        if (secretsReport.Migrated + secretsReport.Failed > 0) app.Logger.LogInformation("Secrets upgraded to envelopes: {Migrated} migrated, {Failed} failed, {Already} already done", secretsReport.Migrated, secretsReport.Failed, secretsReport.AlreadyEnvelope);
    }
    // REOS-104 (Q-090e): the default workspace's name and region come from configuration when set.
    await scope.ServiceProvider.GetRequiredService<WorkspaceService>().ApplyDefaultSettingsAsync(config["Workspace:DefaultName"], config["Workspace:Region"]);
    // REOS-221: with Residency:Enabled a database that holds a tenant of another region does not start (fail fast); every stored tenant is pinned to its stored region.
    using (ReleaseMgmt.Domain.Common.TenantScope.HostWide())
        scope.ServiceProvider.GetRequiredService<ReleaseMgmt.Infrastructure.Residency.ResidencyPolicy>().EnforceStoredTenants(await ReleaseMgmt.Infrastructure.Provisioning.TenantProvisioningService.StoredRegionsAsync(db));
    var seed = scope.ServiceProvider.GetRequiredService<SeedService>();
    await seed.SeedReferenceDataAsync();
    // REOS-107 / RT1 (REOS-116, D46): Beta, CERT, PenTest Cert and Production for a workspace that has no types, and Production for a release that has none.
    // ReleaseTypes:SeedAtStart (default true) is the named key: off, a workspace without types accepts typeless releases (the contract tests that insert rows by SQL run that way).
    if (config.GetValue("ReleaseTypes:SeedAtStart", true)) await scope.ServiceProvider.GetRequiredService<ReleaseTypeService>().SeedAllAsync();
    if (config.GetValue("Seed:Demo", app.Environment.IsDevelopment())) await seed.SeedDemoDataAsync(); // demo trains only when asked (default: Development)
}
// Static files first: the fallback policy (authenticated user) applies to any request with no endpoint, so the SPA
// assets must be served before the authorization middleware or the sign-in page itself would 401.
app.UseForwardedHeaders();                    // SEC-E5: first, so every later check sees the real client and scheme
app.UseMiddleware<ReleaseMgmt.Api.PublicApi.PublicApiGateway>();   // REOS-161 to 163: /api/public/v1 (token, scope, rate limit, idempotency, problem details); outside the exception handler, so errors reach it as responses
app.UseExceptionHandler();
if (!app.Environment.IsDevelopment()) app.UseHsts();   // SEC-E5: browsers keep to https once they have reached the app over it
app.UseMiddleware<WorkspaceRoutePrefix>();     // REOS-105: /api/v1/w/{workspace}/... is /api/v1/... in that workspace; before routing, so the endpoints match
app.UseRouting();                              // explicit (it was implicit, first): after the prefix is taken off, before anything that reads the endpoint
app.UseMiddleware<SecurityHeaders>();          // REOS-53
app.UseMiddleware<RequestBodyLimit>();         // security review SEC-D7: Limits:MaxRequestBodyBytes (Q-SEC-D1)
app.UseMiddleware<CrossSiteRequestGuard>();    // REOS-53: before authentication, so a cross-site write never reaches a handler
app.UseDefaultFiles();
app.UseStaticFiles();
app.UseAuthentication();
app.UseMiddleware<WorkspaceResolution>();      // REOS-105: the current workspace, checked against membership; role claims become the workspace role
app.UseMiddleware<ReleaseMgmt.Api.Observability.TenantTelemetryMiddleware>();   // REOS-206: per-tenant request counters, metrics and trace tag; inside the tenant WorkspaceResolution entered
app.UseAuthorization();

app.MapPublicStatus();   // REOS-206: GET /status.json, anonymous, no tenant or customer content
app.MapGet("/healthz", [AllowAnonymous] (IDbContextFactory<ReleaseDbContext> dbf, BackupService backup,
    ReleaseMgmt.Infrastructure.Sync.SyncPollerService poller, ReleaseMgmt.Infrastructure.Sync.SyncWatchdogService watchdog, CancellationToken ct) =>
    Health.CheckAsync(dbf, backup, poller.Heartbeat, watchdog.Heartbeat, app.Logger, ct));   // REOS-69: real poller and watchdog state; 503 when one has stalled

app.MapSsoSignIn();   // REOS-200: /sso/{tenant}/... sign-in through a tenant's own identity provider (anonymous by nature; every refusal is a reason code)
app.MapScim();   // REOS-200: /scim/v2, a tenant's SCIM bearer token only
var devTools = DevSignIn.Enabled(app.Environment, config, app.Logger);   // SEC-B1: Development, and not beside organisation sign-in unless opted in
app.MapHub<ReleaseMgmt.Api.Realtime.TrainsHub>(ReleaseMgmt.Api.Realtime.TrainsHub.Path);
var api = app.MapGroup("/api/v1").AddEndpointFilterFactory(FieldLimits.Filter);   // REOS-66: per-field length limits on every JSON body (Q-SEC-D1)
api.MapGet("/me", (ClaimsPrincipal u) => new
{
    id = u.FindFirstValue("uid"),
    email = u.FindFirstValue(ClaimTypes.Email),
    name = u.Identity?.Name,
    roles = u.FindAll(ClaimTypes.Role).Select(c => c.Value),   // the role held in the current workspace (REOS-105)
    workspaceId = u.FindFirstValue(WorkspaceResolution.Claim),
    tenantId = u.FindFirstValue(WorkspaceResolution.TenantClaim),   // REOS-199: the signed-in person's own tenant
}).RequireAuthorization(Policies.Read);
api.MapObservability();   // REOS-206: per-tenant dashboards, SLO report (Observability module)
api.MapLifecycle();
api.MapTrainQueries();
api.MapGovernance();
api.MapFreezes();
api.MapCloseout();
api.MapGet("/config", (IConfiguration c) => Results.Ok(new { displayTimeZone = c["Display:TimeZone"] ?? "America/Chicago" })).RequireAuthorization(Policies.Read);
if (devTools) { api.MapDev(); api.MapReleaseDraftsDev(); api.MapRunbookDraftsDev(); }   // REOS-188: the dev draft seed
api.MapSession();
api.MapRunbook();
api.MapPlanStructure();   // REOS-81
api.MapRuns();
api.MapParser();
api.MapAdmin();
api.MapConnectors();   // REOS-39
api.MapUserCreation();   // REOS-83
api.MapAttachments();
api.MapNotifications();
api.MapShell();   // REOS-94
api.MapWorkspaceAdmin();   // REOS-106
api.MapModules();   // REOS-174
api.MapAi();   // REOS-183
api.MapRuntimeSettings();   // REOS-212: PDF licence and AI credentials from the app (Admin only)
api.MapTenantSecrets();   // REOS-202: per-tenant key status, rotate, rewrap, sweep, shred and the access log (Admin only)
api.MapReleaseDrafts();   // REOS-188: behind RequireModule("ai")
api.MapAiPir();   // REOS-192: review drafts and recurring-cause clusters, behind RequireModule("ai")
api.MapRunbookDrafts();   // REOS-191: behind RequireModule("ai"); the rehearsal-status read is not (it reads run rows only)
api.MapAiRisk();   // REOS-187: the explainable release risk score, behind RequireModule("ai")
api.MapAiQuery();   // REOS-190: the natural-language query over the read-only tools, behind RequireModule("ai")
api.MapAiSummary();   // REOS-189: the readiness and gate-evidence summary, behind RequireModule("ai")
api.MapCab(); api.MapCabConflicts();   // REOS-180 conflicts, same guard; REOS-175/177: behind RequireModule("cab")
api.MapTemplates();   // REOS-38
api.MapTrainCreation();   // REOS-80
api.MapAudit();
api.MapAnalytics();   // REOS-46
api.MapAnalyticsExport();   // REOS-47
api.MapSync();   // REOS-42
if (devTools) api.MapSyncDev();   // REOS-42 dev-only seeding
api.MapComms();   // REOS-43/44
api.MapCommDispatch();   // REOS-45
api.MapCalendar();   // REOS-51
api.MapImports(); api.MapGridExports();   // REOS-48/49
api.MapPdfExports();   // REOS-50
api.MapReports();   // REOS-213: the shared Export menu's reports (CSV, PDF, HTML) and the Gate board list
api.MapMilestones();   // train milestones (Q-0840..)
api.MapOverview();   // REOS-108 (B2)
api.MapDataQuality();   // REOS-218: findings, mutes
api.MapReleaseModel();   // REOS-107 / RT1
api.MapEnvironmentsAndServices();   // REOS-109
api.MapDeployments();   // REOS-110
api.MapDeploymentOps();   // REOS-111/112 telemetry, control, run pause
api.MapApprovals();   // REOS-113
api.MapApiTokens();   // REOS-162
api.MapWebhooks();   // REOS-164
api.MapInboundWebhookAdmin();   // REOS-166
api.MapJiraWriteback();   // REOS-168: Jira write-back settings, approval queue, OAuth 3LO
api.MapServiceNowWriteback();   // REOS-169: ServiceNow write-back settings, change requests, approval queue, CAB approval as a gate input
api.MapMicrosoft365();   // REOS-172: Microsoft 365 write-back (Outlook calendar events, Teams posts): settings, consent, approval queue
api.MapSsoAdmin();   // REOS-200: the tenant's single sign-on and SCIM settings
api.MapJobs();   // REOS-201: the durable job queue's operations screen (depth, running, retrying, dead letters; requeue and discard)
api.MapSlack();   // REOS-173: the Slack app (connection, channels, links, announcements and status posts)
api.MapGitHubProtection();   // REOS-171: the deployment protection rule, behind RequireModule("deployment-gate")
api.MapBilling();   // REOS-203: the price list (public), the tenant's plan, usage, trial, subscription, add-ons, credit packs
api.MapOffboarding();   // REOS-205: the tenant's offboarding, its export, a recorded deletion request (never a delete), and the operator's legal holds
api.MapProvisioning();   // REOS-221: the operator creates a tenant in a chosen region; the region is fixed at creation
api.MapGitHub();   // REOS-170: the read-only GitHub App (installations, linked repositories, release manifests)
app.MapGitHubProtectionReceiver();   // REOS-171: anonymous on purpose, GitHub's signature is the credential
app.MapSlackReceiver();   // REOS-173: anonymous on purpose, Slack's signature is the credential
app.MapBillingReceiver();   // REOS-203: the billing provider's webhook; anonymous on purpose, its signature is the credential
app.MapInboundReceiver();   // REOS-166: anonymous on purpose, the signature is the credential
api.MapEmail();   // REOS-167
api.MapExecDigest();   // REOS-214: the executive weekly digest
api.MapLeadership();   // REOS-219: the read-only Leadership page (GET only, Read policy)
api.MapScheduledReports();   // REOS-217: any export on a schedule
ReleaseMgmt.Api.PublicApi.DeploymentsNative.MapPublicApi(app);   // REOS-161 native operations and the OpenAPI document

// Dev-only fake login: POST /auth/dev-login {email, name, role}. Never mapped outside Development; see DevSignIn for when it exists and who may call it.
if (devTools)
{
    app.MapPost("/auth/dev-login", [AllowAnonymous] async (DevLogin req, HttpContext http) =>
    {
        if (!DevSignIn.IsLocal(http)) return DevSignIn.Refuse(http, app.Logger);   // SEC-B2: this machine only (also defeats DNS rebinding)
        if (!Roles.All.Contains(req.Role)) return Results.BadRequest(new { message = $"Role must be one of {string.Join(", ", Roles.All)}" });
        if (await http.RequestServices.GetRequiredService<ReleaseMgmt.Infrastructure.Sso.TenantSsoService>().IsEnforcedForEmailAsync(req.Email, http.RequestAborted))   // REOS-200: not around an enforced single sign-on
            return Results.Json(new { guard = "SsoRequired", message = "This person's organisation enforces its own single sign-on" }, statusCode: StatusCodes.Status403Forbidden);
        var uid = await http.RequestServices.GetRequiredService<UserProvisioner>().UpsertAsync(req.Email, req.Name, req.Role);
        var id = new ClaimsIdentity(
            [new Claim(ClaimTypes.Email, req.Email), new Claim(ClaimTypes.Name, req.Name), new Claim(ClaimTypes.Role, req.Role), new Claim("uid", uid)],
            CookieAuthenticationDefaults.AuthenticationScheme);
        await http.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(id));
        return Results.Ok();
    });
}
// Password reset lives at the identity provider (Q-006 option a, D12): the app only links to it. MFA comes with the IdP's reset flow.
// Auth:PasswordResetUrl must be absolute https; anything else is ignored and logged so a bad value is visible, never silent.
var resetUrl = config["Auth:PasswordResetUrl"];
if (!string.IsNullOrWhiteSpace(resetUrl) && !(Uri.TryCreate(resetUrl, UriKind.Absolute, out var ru) && ru.Scheme == Uri.UriSchemeHttps))
{
    app.Logger.LogWarning("Auth:PasswordResetUrl must be an absolute https URL; ignoring it");   // the host's logger: the static Log.Logger is not this host's (REOS-70)
    resetUrl = null;
}
app.MapGet("/auth/config", [AllowAnonymous] () => Results.Ok(new { organisationSignIn = authority is not null, passwordResetUrl = string.IsNullOrWhiteSpace(resetUrl) ? null : resetUrl }));
app.MapPost("/auth/logout", [AllowAnonymous] async (HttpContext http, SessionLifetime sessions) =>
{
    var session = await http.AuthenticateAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    await sessions.SignedOutAsync(session.Properties, session.Principal, http.RequestAborted);   // SEC-B5: copies of this cookie die too, also after a restart (REOS-62); REOS-63: so do its live connections
    if (session.Succeeded) SecurityEvents.SignedOut(http, session.Principal);   // SEC-E4
    await http.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    return Results.Ok();
});
if (authority is not null)
    app.MapGet("/auth/login", [AllowAnonymous] () => Results.Challenge(new() { RedirectUri = "/" }, [OpenIdConnectDefaults.AuthenticationScheme]));

app.MapFallbackToFile("index.html").AllowAnonymous();
app.Run();
return 0;

public record DevLogin(string Email, string Name, string Role);
public partial class Program;
