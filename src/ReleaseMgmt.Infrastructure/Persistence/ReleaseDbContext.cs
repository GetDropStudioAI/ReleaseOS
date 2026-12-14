using Microsoft.EntityFrameworkCore;
using ReleaseMgmt.Infrastructure.Webhooks;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Entities;

namespace ReleaseMgmt.Infrastructure.Persistence;

/// <summary>The application model: the tables mapped from db/schema.sql (see tools/gen_entities.py).
/// Relationships are intentionally not modelled as navigations; the database enforces them (schema.sql is the contract).
/// REOS-105 (D45): the context belongs to the workspace that was current when it was created (<see cref="WorkspaceScope"/>). Its query filters show
/// only that workspace's rows, root rows and every row reached through a train, template, team or export job; new root rows are written into it;
/// and a write that points at a row of another workspace is refused before it reaches the database (<see cref="WorkspaceBoundaryException"/>).
/// A context created outside any workspace sees everything, as before workspaces.</summary>
public class ReleaseDbContext(DbContextOptions options) : AppDbContext(options)
{
    /// <summary>The workspace this context is scoped to; null = host-wide (start-up, backups, user accounts, the outer loop of a background service).</summary>
    public string? WorkspaceId { get; } = WorkspaceScope.Current;

    /// <summary>REOS-199: the tenant this context is scoped to (the signed-in person's); null = no tenant filter (see <see cref="TenantScope"/>). In strict mode a context with
    /// no tenant, no workspace and no host-wide declaration is refused at creation, so a query that forgot its tenant fails loudly.</summary>
    public string? TenantId { get; } = ResolveTenant();

    private static string? ResolveTenant()
    {
        var tenant = TenantScope.Current;
        if (tenant is null && TenantScope.IsStrict && WorkspaceScope.Current is null && !TenantScope.IsHostWide) throw new TenantContextMissingException();
        return tenant;
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ModelMap.Apply(modelBuilder);
        ApplyWorkspaceFilters(modelBuilder);
        base.OnModelCreating(modelBuilder);
    }

    // Filters reference this context's WorkspaceId, which EF turns into a parameter per query. Each child row is shown when its parent is visible:
    // the parent's own filter is written out in full, so the result does not depend on whether EF nests filters.
    private void ApplyWorkspaceFilters(ModelBuilder b)
    {
        // REOS-199: a tenant sees its own tenant row, its own workspaces and its own people. Workspaces and Users had no filter before tenants (names only; accounts host-wide).
        b.Entity<Tenants>().HasQueryFilter(e => TenantId == null || e.Id == TenantId);
        b.Entity<Workspaces>().HasQueryFilter(e => TenantId == null || e.TenantId == TenantId);
        b.Entity<Users>().HasQueryFilter(e => TenantId == null || e.TenantId == TenantId);
        b.Entity<WorkspaceMembers>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));
        b.Entity<WorkspaceModules>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));   // REOS-174
        b.Entity<Teams>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));
        b.Entity<Holidays>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));
        b.Entity<TrainTemplates>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));
        b.Entity<CommTemplateLibrary>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));
        b.Entity<ReleaseTrains>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));
        b.Entity<FreezeWindows>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));
        b.Entity<WebhookDestinations>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));
        b.Entity<Notifications>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));
        b.Entity<ImportJobs>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));
        b.Entity<ExportJobs>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));
        b.Entity<IcsTokens>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));
        b.Entity<ConnectorState>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));
        b.Entity<ReleaseTypes>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));   // REOS-107/109/110
        b.Entity<ReleaseVersions>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));   // REOS-117 (RT2)
        b.Entity<Environments>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));
        b.Entity<Clients>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));   // REOS-118 (RT3)
        b.Entity<ReleaseClientDates>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));   // REOS-119 (RT4)
        b.Entity<CatalogServices>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));
        b.Entity<IngestKeys>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));
        b.Entity<ApiTokens>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));   // REOS-162
        b.Entity<WebhookSubscriptions>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));   // REOS-164
        b.Entity<WebhookDeliveries>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));
        b.Entity<WebhookDeliveryAttempts>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));
        b.Entity<IdempotencyKeys>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));   // REOS-163
        b.Entity<Deployments>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));
        b.Entity<MetricSamples>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));   // REOS-111 to 114
        b.Entity<MetricRollups>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));
        b.Entity<ThresholdBreaches>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));
        b.Entity<DeploymentControlActions>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));
        b.Entity<ApprovalPolicies>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));
        b.Entity<Approvals>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));
        b.Entity<AiActions>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));   // REOS-184
        b.Entity<AiWorkspaceSettings>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));
        b.Entity<EmailOutbox>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));   // REOS-167
        b.Entity<EmailSuppressions>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));
        b.Entity<NotificationPreferences>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));
        b.Entity<InboundWebhookEndpoints>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));   // REOS-166
        b.Entity<InboundWebhookDeliveries>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));
        b.Entity<JiraWritebackSettings>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));   // REOS-168
        b.Entity<JiraWritebacks>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));
        b.Entity<ExecDigestSettings>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));   // REOS-214
        b.Entity<ExecDigestRecipients>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));
        b.Entity<ExecDigestSends>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));
        b.Entity<ScheduledReports>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));   // REOS-217
        b.Entity<ScheduledReportRecipients>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));
        b.Entity<ScheduledReportSends>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));
        b.Entity<ServiceNowWritebackSettings>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));   // REOS-169
        b.Entity<ServiceNowChanges>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));
        b.Entity<ServiceNowCabObservations>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));
        b.Entity<Microsoft365Settings>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));   // REOS-172 (Microsoft 365 write-back)
        b.Entity<Microsoft365Items>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));
        b.Entity<GitHubInstallations>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));   // REOS-170 (the read-only GitHub App)
        b.Entity<GitHubRepositories>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));
        b.Entity<GitHubPullRequests>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));
        b.Entity<GitHubTags>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));
        b.Entity<GitHubManifests>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));
        b.Entity<GitHubManifestItems>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));
        // REOS-173 (Slack app): a workspace's connection, its people links, its message outbox and its verified-request record are the workspace's own.
        b.Entity<SlackConnections>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));
        b.Entity<SlackUserLinks>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));
        b.Entity<SlackMessages>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));
        b.Entity<SlackEvents>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));
        // REOS-171 (GitHub deployment protection rule): the workspace's App, its rules and its decisions are the workspace's own.
        b.Entity<GitHubProtectionApps>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));
        b.Entity<GitHubProtectionRules>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));
        b.Entity<GitHubProtectionDecisions>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));
        b.Entity<TenantIdentityProviders>().HasQueryFilter(e => TenantId == null || e.TenantId == TenantId);   // REOS-200: the tenant owns these (no workspace); a context built inside a tenant sees only its own
        b.Entity<TenantIdpCertificates>().HasQueryFilter(e => TenantId == null || e.TenantId == TenantId);
        b.Entity<TenantGroupRoleMappings>().HasQueryFilter(e => TenantId == null || e.TenantId == TenantId);
        b.Entity<ScimTokens>().HasQueryFilter(e => TenantId == null || e.TenantId == TenantId);
        b.Entity<ScimUsers>().HasQueryFilter(e => TenantId == null || e.TenantId == TenantId);
        b.Entity<ScimGroups>().HasQueryFilter(e => TenantId == null || e.TenantId == TenantId);
        b.Entity<ScimGroupMembers>().HasQueryFilter(e => TenantId == null || e.TenantId == TenantId);
        b.Entity<SsoAssertionReplays>().HasQueryFilter(e => TenantId == null || e.TenantId == TenantId);
        // REOS-202 (per-tenant secrets): the keys and the access log are the tenant's own. TenantKeys has no workspace (a key belongs to the tenant); the log's WorkspaceId is context, not a boundary: a
        // tenant sees all of its own log rows, and host-wide work (WorkspaceId null) is part of the tenant's log too.
        b.Entity<TenantKeys>().HasQueryFilter(e => TenantId == null || e.TenantId == TenantId);
        b.Entity<SecretAccessLog>().HasQueryFilter(e => TenantId == null || e.TenantId == TenantId);
        // REOS-203 (plans and billing): the tenant owns its subscription, add-ons, invoices and provider events (no workspace); a context built inside a tenant sees only its own
        b.Entity<TenantSubscriptions>().HasQueryFilter(e => TenantId == null || e.TenantId == TenantId);
        b.Entity<TenantAddOns>().HasQueryFilter(e => TenantId == null || e.TenantId == TenantId);
        b.Entity<BillingInvoices>().HasQueryFilter(e => TenantId == null || e.TenantId == TenantId);
        b.Entity<BillingEvents>().HasQueryFilter(e => TenantId == null || e.TenantId == TenantId);
        b.Entity<TenantOffboardings>().HasQueryFilter(e => TenantId == null || e.TenantId == TenantId);   // REOS-205: the tenant's offboarding record (no workspace); the deletion job reads host-wide
        b.Entity<OffboardingChecklistItems>().HasQueryFilter(e => TenantId == null || e.TenantId == TenantId);
        b.Entity<TenantExports>().HasQueryFilter(e => TenantId == null || e.TenantId == TenantId);
        b.Entity<TenantLegalHolds>().HasQueryFilter(e => TenantId == null || e.TenantId == TenantId);
        b.Entity<TenantDeletionCertificates>().HasQueryFilter(e => TenantId == null || e.TenantId == TenantId);
        b.Entity<Jobs>().HasQueryFilter(e => TenantId == null || e.TenantId == TenantId);   // REOS-201: the tenant owns its jobs and schedules (no workspace); the worker claims host-wide, a screen sees its own tenant's
        b.Entity<JobSchedules>().HasQueryFilter(e => TenantId == null || e.TenantId == TenantId);
        // REOS-175/177 (CAB module): two roots; the agenda, attendees and decisions follow their parent
        b.Entity<ChangeRequests>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));
        b.Entity<CabMeetings>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));
        b.Entity<CabMeetingSeries>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId) && (TenantId == null || e.TenantId == TenantId));   // REOS-178
        b.Entity<CabAgendaItems>().HasQueryFilter(e => (WorkspaceId == null && TenantId == null) || Set<CabMeetings>().Any(p => p.Id == e.MeetingId && (WorkspaceId == null || p.WorkspaceId == WorkspaceId) && (TenantId == null || p.TenantId == TenantId)));
        b.Entity<CabAttendees>().HasQueryFilter(e => (WorkspaceId == null && TenantId == null) || Set<CabMeetings>().Any(p => p.Id == e.MeetingId && (WorkspaceId == null || p.WorkspaceId == WorkspaceId) && (TenantId == null || p.TenantId == TenantId)));
        b.Entity<CabDecisions>().HasQueryFilter(e => (WorkspaceId == null && TenantId == null) || Set<ChangeRequests>().Any(p => p.Id == e.ChangeRequestId && (WorkspaceId == null || p.WorkspaceId == WorkspaceId) && (TenantId == null || p.TenantId == TenantId)));
        // A chain is the workspace's id; the host-wide rows' chain ('*') is read from the default workspace only, like the host-wide audit rows themselves (Q-105c).
        b.Entity<AuditChainHeads>().HasQueryFilter(e => WorkspaceId == null || e.ChainId == WorkspaceId || (e.ChainId == "*" && WorkspaceId == WorkspaceIds.Default));
        // Host-wide alerts (backups) concern every workspace; host-wide audit rows (user accounts) are read from the default workspace only (Q-105c).
        b.Entity<SyncAlerts>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId || e.WorkspaceId == null) && (TenantId == null || e.TenantId == TenantId));
        b.Entity<AuditEvents>().HasQueryFilter(e => (WorkspaceId == null || e.WorkspaceId == WorkspaceId || (e.WorkspaceId == null && WorkspaceId == WorkspaceIds.Default)) && (TenantId == null || e.TenantId == TenantId));

        b.Entity<TeamMembers>().HasQueryFilter(e => (WorkspaceId == null && TenantId == null) || Set<Teams>().Any(p => p.Id == e.TeamId && (WorkspaceId == null || p.WorkspaceId == WorkspaceId) && (TenantId == null || p.TenantId == TenantId)));
        b.Entity<TemplateGates>().HasQueryFilter(e => (WorkspaceId == null && TenantId == null) || Set<TrainTemplates>().Any(p => p.Id == e.TemplateId && (WorkspaceId == null || p.WorkspaceId == WorkspaceId) && (TenantId == null || p.TenantId == TenantId)));
        b.Entity<TemplateSteps>().HasQueryFilter(e => (WorkspaceId == null && TenantId == null) || Set<TrainTemplates>().Any(p => p.Id == e.TemplateId && (WorkspaceId == null || p.WorkspaceId == WorkspaceId) && (TenantId == null || p.TenantId == TenantId)));
        b.Entity<TemplateTasks>().HasQueryFilter(e => (WorkspaceId == null && TenantId == null) || Set<TrainTemplates>().Any(p => p.Id == e.TemplateId && (WorkspaceId == null || p.WorkspaceId == WorkspaceId) && (TenantId == null || p.TenantId == TenantId)));   // REOS-122 (RT7)
        b.Entity<TemplateMilestones>().HasQueryFilter(e => (WorkspaceId == null && TenantId == null) || Set<TrainTemplates>().Any(p => p.Id == e.TemplateId && (WorkspaceId == null || p.WorkspaceId == WorkspaceId) && (TenantId == null || p.TenantId == TenantId)));
        b.Entity<TemplateCommSchedule>().HasQueryFilter(e => (WorkspaceId == null && TenantId == null) || Set<TrainTemplates>().Any(p => p.Id == e.TemplateId && (WorkspaceId == null || p.WorkspaceId == WorkspaceId) && (TenantId == null || p.TenantId == TenantId)));
        b.Entity<MetricSnapshots>().HasQueryFilter(e => (WorkspaceId == null && TenantId == null) || Set<ExportJobs>().Any(p => p.Id == e.ExportJobId && (WorkspaceId == null || p.WorkspaceId == WorkspaceId) && (TenantId == null || p.TenantId == TenantId)));

        b.Entity<ChangeRecords>().HasQueryFilter(e => (WorkspaceId == null && TenantId == null) || Set<ReleaseTrains>().Any(t => t.Id == e.ReleaseTrainId && (WorkspaceId == null || t.WorkspaceId == WorkspaceId) && (TenantId == null || t.TenantId == TenantId)));
        b.Entity<AffectedCIs>().HasQueryFilter(e => (WorkspaceId == null && TenantId == null) || Set<ReleaseTrains>().Any(t => t.Id == e.ReleaseTrainId && (WorkspaceId == null || t.WorkspaceId == WorkspaceId) && (TenantId == null || t.TenantId == TenantId)));
        b.Entity<DeploymentWindows>().HasQueryFilter(e => (WorkspaceId == null && TenantId == null) || Set<ReleaseTrains>().Any(t => t.Id == e.ReleaseTrainId && (WorkspaceId == null || t.WorkspaceId == WorkspaceId) && (TenantId == null || t.TenantId == TenantId)));
        b.Entity<BundledProducts>().HasQueryFilter(e => (WorkspaceId == null && TenantId == null) || Set<ReleaseTrains>().Any(t => t.Id == e.ReleaseTrainId && (WorkspaceId == null || t.WorkspaceId == WorkspaceId) && (TenantId == null || t.TenantId == TenantId)));
        b.Entity<StageGates>().HasQueryFilter(e => (WorkspaceId == null && TenantId == null) || Set<ReleaseTrains>().Any(t => t.Id == e.ReleaseTrainId && (WorkspaceId == null || t.WorkspaceId == WorkspaceId) && (TenantId == null || t.TenantId == TenantId)));
        b.Entity<Attachments>().HasQueryFilter(e => (WorkspaceId == null && TenantId == null) || Set<ReleaseTrains>().Any(t => t.Id == e.ReleaseTrainId && (WorkspaceId == null || t.WorkspaceId == WorkspaceId) && (TenantId == null || t.TenantId == TenantId)));
        b.Entity<RunbookSteps>().HasQueryFilter(e => (WorkspaceId == null && TenantId == null) || Set<ReleaseTrains>().Any(t => t.Id == e.ReleaseTrainId && (WorkspaceId == null || t.WorkspaceId == WorkspaceId) && (TenantId == null || t.TenantId == TenantId)));
        b.Entity<RunbookRuns>().HasQueryFilter(e => (WorkspaceId == null && TenantId == null) || Set<ReleaseTrains>().Any(t => t.Id == e.ReleaseTrainId && (WorkspaceId == null || t.WorkspaceId == WorkspaceId) && (TenantId == null || t.TenantId == TenantId)));
        b.Entity<Blockers>().HasQueryFilter(e => (WorkspaceId == null && TenantId == null) || Set<ReleaseTrains>().Any(t => t.Id == e.ReleaseTrainId && (WorkspaceId == null || t.WorkspaceId == WorkspaceId) && (TenantId == null || t.TenantId == TenantId)));
        b.Entity<KnownIssues>().HasQueryFilter(e => (WorkspaceId == null && TenantId == null) || Set<ReleaseTrains>().Any(t => t.Id == e.ReleaseTrainId && (WorkspaceId == null || t.WorkspaceId == WorkspaceId) && (TenantId == null || t.TenantId == TenantId)));
        b.Entity<GoNoGoDecisions>().HasQueryFilter(e => (WorkspaceId == null && TenantId == null) || Set<ReleaseTrains>().Any(t => t.Id == e.ReleaseTrainId && (WorkspaceId == null || t.WorkspaceId == WorkspaceId) && (TenantId == null || t.TenantId == TenantId)));
        b.Entity<PostImplementationReviews>().HasQueryFilter(e => (WorkspaceId == null && TenantId == null) || Set<ReleaseTrains>().Any(t => t.Id == e.ReleaseTrainId && (WorkspaceId == null || t.WorkspaceId == WorkspaceId) && (TenantId == null || t.TenantId == TenantId)));
        b.Entity<FreezeOverrides>().HasQueryFilter(e => (WorkspaceId == null && TenantId == null) || Set<ReleaseTrains>().Any(t => t.Id == e.ReleaseTrainId && (WorkspaceId == null || t.WorkspaceId == WorkspaceId) && (TenantId == null || t.TenantId == TenantId)));
        b.Entity<Baselines>().HasQueryFilter(e => (WorkspaceId == null && TenantId == null) || Set<ReleaseTrains>().Any(t => t.Id == e.ReleaseTrainId && (WorkspaceId == null || t.WorkspaceId == WorkspaceId) && (TenantId == null || t.TenantId == TenantId)));
        b.Entity<ExternalLinks>().HasQueryFilter(e => (WorkspaceId == null && TenantId == null) || Set<ReleaseTrains>().Any(t => t.Id == e.ReleaseTrainId && (WorkspaceId == null || t.WorkspaceId == WorkspaceId) && (TenantId == null || t.TenantId == TenantId)));
        b.Entity<CommTemplates>().HasQueryFilter(e => (WorkspaceId == null && TenantId == null) || Set<ReleaseTrains>().Any(t => t.Id == e.ReleaseTrainId && (WorkspaceId == null || t.WorkspaceId == WorkspaceId) && (TenantId == null || t.TenantId == TenantId)));
        b.Entity<CommSchedule>().HasQueryFilter(e => (WorkspaceId == null && TenantId == null) || Set<ReleaseTrains>().Any(t => t.Id == e.ReleaseTrainId && (WorkspaceId == null || t.WorkspaceId == WorkspaceId) && (TenantId == null || t.TenantId == TenantId)));
        b.Entity<ParsePreviews>().HasQueryFilter(e => (WorkspaceId == null && TenantId == null) || Set<ReleaseTrains>().Any(t => t.Id == e.ReleaseTrainId && (WorkspaceId == null || t.WorkspaceId == WorkspaceId) && (TenantId == null || t.TenantId == TenantId)));
        b.Entity<TrainMilestones>().HasQueryFilter(e => (WorkspaceId == null && TenantId == null) || Set<ReleaseTrains>().Any(t => t.Id == e.ReleaseTrainId && (WorkspaceId == null || t.WorkspaceId == WorkspaceId) && (TenantId == null || t.TenantId == TenantId)));
        b.Entity<MilestoneDependencies>().HasQueryFilter(e => (WorkspaceId == null && TenantId == null) || Set<TrainMilestones>().Any(m => m.Id == e.MilestoneId && Set<ReleaseTrains>().Any(t => t.Id == m.ReleaseTrainId && (WorkspaceId == null || t.WorkspaceId == WorkspaceId) && (TenantId == null || t.TenantId == TenantId))));   // REOS-216: visible through the milestone that needs the other
        b.Entity<TrainEnvironments>().HasQueryFilter(e => (WorkspaceId == null && TenantId == null) || Set<ReleaseTrains>().Any(t => t.Id == e.ReleaseTrainId && (WorkspaceId == null || t.WorkspaceId == WorkspaceId) && (TenantId == null || t.TenantId == TenantId)));
        b.Entity<DeploymentEvents>().HasQueryFilter(e => (WorkspaceId == null && TenantId == null) || Set<Deployments>().Any(d => d.Id == e.DeploymentId && (WorkspaceId == null || d.WorkspaceId == WorkspaceId) && (TenantId == null || d.TenantId == TenantId)));
        b.Entity<ApprovalPolicyRequirements>().HasQueryFilter(e => (WorkspaceId == null && TenantId == null) || Set<ApprovalPolicies>().Any(p => p.Id == e.PolicyId && (WorkspaceId == null || p.WorkspaceId == WorkspaceId) && (TenantId == null || p.TenantId == TenantId)));
        b.Entity<ApprovalDecisions>().HasQueryFilter(e => (WorkspaceId == null && TenantId == null) || Set<Approvals>().Any(a => a.Id == e.ApprovalId && (WorkspaceId == null || a.WorkspaceId == WorkspaceId) && (TenantId == null || a.TenantId == TenantId)));

        b.Entity<GateTransitions>().HasQueryFilter(e => (WorkspaceId == null && TenantId == null) || Set<StageGates>().Any(g => g.Id == e.StageGateId && Set<ReleaseTrains>().Any(t => t.Id == g.ReleaseTrainId && (WorkspaceId == null || t.WorkspaceId == WorkspaceId) && (TenantId == null || t.TenantId == TenantId))));
        b.Entity<GateWaivers>().HasQueryFilter(e => (WorkspaceId == null && TenantId == null) || Set<StageGates>().Any(g => g.Id == e.StageGateId && Set<ReleaseTrains>().Any(t => t.Id == g.ReleaseTrainId && (WorkspaceId == null || t.WorkspaceId == WorkspaceId) && (TenantId == null || t.TenantId == TenantId))));
        b.Entity<ChecklistTasks>().HasQueryFilter(e => (WorkspaceId == null && TenantId == null) || Set<StageGates>().Any(g => g.Id == e.StageGateId && Set<ReleaseTrains>().Any(t => t.Id == g.ReleaseTrainId && (WorkspaceId == null || t.WorkspaceId == WorkspaceId) && (TenantId == null || t.TenantId == TenantId))));
        b.Entity<StepDependencies>().HasQueryFilter(e => (WorkspaceId == null && TenantId == null) || Set<RunbookSteps>().Any(s => s.Id == e.StepId && Set<ReleaseTrains>().Any(t => t.Id == s.ReleaseTrainId && (WorkspaceId == null || t.WorkspaceId == WorkspaceId) && (TenantId == null || t.TenantId == TenantId))));
        b.Entity<StepExecutions>().HasQueryFilter(e => (WorkspaceId == null && TenantId == null) || Set<RunbookRuns>().Any(r => r.Id == e.RunId && Set<ReleaseTrains>().Any(t => t.Id == r.ReleaseTrainId && (WorkspaceId == null || t.WorkspaceId == WorkspaceId) && (TenantId == null || t.TenantId == TenantId))));
        b.Entity<GoNoGoConditions>().HasQueryFilter(e => (WorkspaceId == null && TenantId == null) || Set<GoNoGoDecisions>().Any(d => d.Id == e.DecisionId && Set<ReleaseTrains>().Any(t => t.Id == d.ReleaseTrainId && (WorkspaceId == null || t.WorkspaceId == WorkspaceId) && (TenantId == null || t.TenantId == TenantId))));
        b.Entity<PirActions>().HasQueryFilter(e => (WorkspaceId == null && TenantId == null) || Set<PostImplementationReviews>().Any(p => p.Id == e.PirId && Set<ReleaseTrains>().Any(t => t.Id == p.ReleaseTrainId && (WorkspaceId == null || t.WorkspaceId == WorkspaceId) && (TenantId == null || t.TenantId == TenantId))));
        b.Entity<CommDispatches>().HasQueryFilter(e => (WorkspaceId == null && TenantId == null) || Set<CommTemplates>().Any(c => c.Id == e.CommTemplateId && Set<ReleaseTrains>().Any(t => t.Id == c.ReleaseTrainId && (WorkspaceId == null || t.WorkspaceId == WorkspaceId) && (TenantId == null || t.TenantId == TenantId))));
    }

    // One path for both: the workspace checks and the webhook outbox (REOS-164) live in the async save, so a synchronous caller cannot skip either.
    public override int SaveChanges(bool acceptAllChangesOnSuccess) => SaveChangesAsync(acceptAllChangesOnSuccess, CancellationToken.None).GetAwaiter().GetResult();

    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        await EnforceWorkspaceAsync(cancellationToken);   // first: a new row's 'default' workspace becomes the current one, and the tenant follows the workspace
        await EnforceTenantAsync(cancellationToken);
        if (_queueingWebhooks || !ChangeTracker.HasChanges()) return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        // REOS-164: the outbox row is written in the transaction of the audit row. Inside a service's transaction this one is used; a save made on its own gets one for the two steps.
        await using var own = Database.CurrentTransaction is null ? await Database.BeginTransactionAsync(cancellationToken) : null;
        var from = await WebhookOutbox.AuditHighWaterAsync(this, cancellationToken);
        var saved = await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        var queued = await WebhookOutbox.FanOutAsync(this, from, cancellationToken);
        if (queued.Count > 0)
        {
            _queueingWebhooks = true;
            try { Set<WebhookDeliveries>().AddRange(queued); saved += await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken); }
            finally { _queueingWebhooks = false; }
        }
        if (own is not null) await own.CommitAsync(cancellationToken);
        return saved;
    }

    private bool _queueingWebhooks;

    // Columns that point at a row of a workspace-scoped table, and the table. A new or changed value must name a row this context can see.
    private static readonly Dictionary<string, Type> References = new()
    {
        ["ReleaseTrainId"] = typeof(ReleaseTrains), ["ClonedFromTrainId"] = typeof(ReleaseTrains),   // not a tab's ActiveTrainId: a person's own drafts, read back by them only
        ["StageGateId"] = typeof(StageGates), ["CapturedAtGateId"] = typeof(StageGates), ["BundledProductId"] = typeof(BundledProducts),
        ["OwnerTeamId"] = typeof(Teams), ["TeamId"] = typeof(Teams), ["TemplateId"] = typeof(TrainTemplates), ["LibraryTemplateId"] = typeof(CommTemplateLibrary),
        ["RunId"] = typeof(RunbookRuns), ["StepId"] = typeof(RunbookSteps), ["DependsOnStepId"] = typeof(RunbookSteps), ["DecisionId"] = typeof(GoNoGoDecisions),
        ["PirId"] = typeof(PostImplementationReviews), ["CommTemplateId"] = typeof(CommTemplates), ["DispatchId"] = typeof(CommDispatches),
        ["WebhookDestinationId"] = typeof(WebhookDestinations), ["FreezeWindowId"] = typeof(FreezeWindows), ["ExportJobId"] = typeof(ExportJobs),
        ["OnCallTeamId"] = typeof(Teams), ["ReleaseTypeId"] = typeof(ReleaseTypes), ["ReleaseVersionId"] = typeof(ReleaseVersions), ["CertEnvironmentId"] = typeof(Environments), ["EnvironmentId"] = typeof(Environments), ["CatalogServiceId"] = typeof(CatalogServices),
        ["DefaultTemplateId"] = typeof(TrainTemplates), ["ControlWebhookDestinationId"] = typeof(WebhookDestinations), ["DeploymentId"] = typeof(Deployments), ["IngestKeyId"] = typeof(IngestKeys), ["ApiTokenId"] = typeof(ApiTokens),
        ["PolicyId"] = typeof(ApprovalPolicies), ["ApprovalId"] = typeof(Approvals), ["BreachId"] = typeof(ThresholdBreaches),
        ["SupersedesTemplateId"] = typeof(TrainTemplates), ["TemplateGateId"] = typeof(TemplateGates),   // REOS-122 (RT7)
        ["MilestoneId"] = typeof(TrainMilestones), ["DependsOnMilestoneId"] = typeof(TrainMilestones),   // REOS-216
    };

    /// <summary>
    /// Inside a workspace: a new root row takes the workspace (the entities default to 'default'; a nullable column set to null stays host-wide), a row
    /// written for another workspace is refused, and every reference written must name a row visible in this workspace. The triggers keep rows of one
    /// workspace consistent with each other; this keeps a request from reaching into another workspace by id (CLAUDE.md rule 8: refused, never silent).
    /// </summary>
    private async Task EnforceWorkspaceAsync(CancellationToken ct)
    {
        if (WorkspaceId is null) return;
        var entries = ChangeTracker.Entries().Where(e => e.State is EntityState.Added or EntityState.Modified).ToList();
        var adding = entries.Where(e => e.State == EntityState.Added && e.Metadata.FindProperty("Id") is not null)
            .Select(e => (e.Metadata.ClrType, Id: e.Property("Id").CurrentValue as string)).ToHashSet();
        var wanted = new Dictionary<Type, HashSet<string>>();
        foreach (var e in entries)
        {
            if (e.Entity is AuditEvents or WorkspaceMembers or WorkspaceModules or Workspaces) { StampAudit(e); continue; }
            if (e.State == EntityState.Added && e.Metadata.FindProperty("WorkspaceId") is not null)
            {
                var p = e.Property("WorkspaceId");
                var v = p.CurrentValue as string;
                if (v == WorkspaceIds.Default) p.CurrentValue = WorkspaceId;
                else if (v is not null && v != WorkspaceId) throw new WorkspaceBoundaryException($"{e.Metadata.ClrType.Name} written for another workspace");
            }
            foreach (var (column, table) in References)
            {
                if (e.Metadata.FindProperty(column) is null) continue;
                var p = e.Property(column);
                if (p.CurrentValue is not string id || (e.State == EntityState.Modified && !p.IsModified)) continue;
                if (adding.Contains((table, id))) continue;   // written in this same save, and checked as such
                (wanted.TryGetValue(table, out var set) ? set : wanted[table] = []).Add(id);
            }
        }
        foreach (var (table, ids) in wanted)
        {
            var visible = await VisibleIdsAsync(table, ids, ct);
            if (visible.Count != ids.Count) throw new WorkspaceBoundaryException($"A {table.Name} row referenced by this change is not in the current workspace");
        }
    }


    /// <summary>
    /// REOS-199: every row written carries a tenant, and it is never one the database would refuse. Inside a tenant, a new row takes that tenant (the entities default to
    /// 'default') and a row written for another tenant is refused before it reaches the database (<see cref="TenantBoundaryException"/>, answered 404 like a row that does not
    /// exist). Outside a tenant, a row takes the tenant of its workspace. A row's tenant never changes. The triggers (trg_Tn_*) are the backstop for rows written outside the app.
    /// </summary>
    private async Task EnforceTenantAsync(CancellationToken ct)
    {
        var entries = ChangeTracker.Entries().Where(e => e.State is EntityState.Added or EntityState.Modified && e.Metadata.FindProperty("TenantId") is not null).ToList();
        if (entries.Count == 0) return;
        var newWorkspaces = ChangeTracker.Entries<Workspaces>().Where(e => e.State == EntityState.Added).ToDictionary(e => e.Entity.Id, e => e.Entity.TenantId);
        var unknown = new HashSet<string>();
        foreach (var e in entries)
        {
            if (e.State == EntityState.Modified)
            {
                if (e.Property("TenantId").IsModified && !Equals(e.Property("TenantId").CurrentValue, e.Property("TenantId").OriginalValue))
                    throw new TenantBoundaryException($"{e.Metadata.ClrType.Name}: a row never changes tenant");
                continue;
            }
            if (e.Entity is Workspaces or Users) continue;   // stamped below, from the tenant scope
            if (e.Metadata.FindProperty("WorkspaceId") is not null && e.Property("WorkspaceId").CurrentValue is string w && !newWorkspaces.ContainsKey(w) && !WorkspaceTenants.TryGet(w, out _)) unknown.Add(w);
        }
        if (unknown.Count > 0) await WorkspaceTenants.LoadAsync(this, unknown, ct);
        foreach (var e in entries.Where(e => e.State == EntityState.Added))
        {
            var tenant = e.Property("TenantId");
            var current = tenant.CurrentValue as string;
            string? wanted = TenantId;
            if (e.Entity is not (Workspaces or Users) && e.Metadata.FindProperty("WorkspaceId") is not null && e.Property("WorkspaceId").CurrentValue is string ws)
            {
                string? own = newWorkspaces.TryGetValue(ws, out var nt) ? nt : WorkspaceTenants.TryGet(ws, out var wt) ? wt : null;
                if (own is not null)
                {
                    if (TenantId is not null && own != TenantId) throw new TenantBoundaryException($"{e.Metadata.ClrType.Name} written for a workspace of another tenant");
                    wanted = own;
                }
            }
            if (wanted is null) continue;   // no tenant scope and no workspace tenant known: the column default stands, and the trigger decides
            if (current == TenantIds.Default || string.IsNullOrEmpty(current)) tenant.CurrentValue = wanted;
            else if (current != wanted) throw new TenantBoundaryException($"{e.Metadata.ClrType.Name} written for another tenant");
        }
    }

    private void StampAudit(EntityEntry e)
    {
        if (e.Entity is AuditEvents a && e.State == EntityState.Added && a.WorkspaceId == WorkspaceIds.Default) a.WorkspaceId = WorkspaceId;
    }

    private async Task<HashSet<string>> VisibleIdsAsync(Type table, HashSet<string> ids, CancellationToken ct)
    {
        var list = ids.ToList();
        IQueryable<string> q = table.Name switch
        {
            nameof(ReleaseTrains) => Set<ReleaseTrains>().Where(x => list.Contains(x.Id)).Select(x => x.Id),
            nameof(StageGates) => Set<StageGates>().Where(x => list.Contains(x.Id)).Select(x => x.Id),
            nameof(TrainMilestones) => Set<TrainMilestones>().Where(x => list.Contains(x.Id)).Select(x => x.Id),
            nameof(BundledProducts) => Set<BundledProducts>().Where(x => list.Contains(x.Id)).Select(x => x.Id),
            nameof(Teams) => Set<Teams>().Where(x => list.Contains(x.Id)).Select(x => x.Id),
            nameof(TrainTemplates) => Set<TrainTemplates>().Where(x => list.Contains(x.Id)).Select(x => x.Id),
            nameof(TemplateGates) => Set<TemplateGates>().Where(x => list.Contains(x.Id)).Select(x => x.Id),
            nameof(CommTemplateLibrary) => Set<CommTemplateLibrary>().Where(x => list.Contains(x.Id)).Select(x => x.Id),
            nameof(RunbookRuns) => Set<RunbookRuns>().Where(x => list.Contains(x.Id)).Select(x => x.Id),
            nameof(RunbookSteps) => Set<RunbookSteps>().Where(x => list.Contains(x.Id)).Select(x => x.Id),
            nameof(GoNoGoDecisions) => Set<GoNoGoDecisions>().Where(x => list.Contains(x.Id)).Select(x => x.Id),
            nameof(PostImplementationReviews) => Set<PostImplementationReviews>().Where(x => list.Contains(x.Id)).Select(x => x.Id),
            nameof(CommTemplates) => Set<CommTemplates>().Where(x => list.Contains(x.Id)).Select(x => x.Id),
            nameof(CommDispatches) => Set<CommDispatches>().Where(x => list.Contains(x.Id)).Select(x => x.Id),
            nameof(WebhookDestinations) => Set<WebhookDestinations>().Where(x => list.Contains(x.Id)).Select(x => x.Id),
            nameof(FreezeWindows) => Set<FreezeWindows>().Where(x => list.Contains(x.Id)).Select(x => x.Id),
            nameof(ExportJobs) => Set<ExportJobs>().Where(x => list.Contains(x.Id)).Select(x => x.Id),
            nameof(ReleaseTypes) => Set<ReleaseTypes>().Where(x => list.Contains(x.Id)).Select(x => x.Id),
            nameof(ReleaseVersions) => Set<ReleaseVersions>().Where(x => list.Contains(x.Id)).Select(x => x.Id),
            nameof(Environments) => Set<Environments>().Where(x => list.Contains(x.Id)).Select(x => x.Id),
            nameof(CatalogServices) => Set<CatalogServices>().Where(x => list.Contains(x.Id)).Select(x => x.Id),
            nameof(Deployments) => Set<Deployments>().Where(x => list.Contains(x.Id)).Select(x => x.Id),
            nameof(IngestKeys) => Set<IngestKeys>().Where(x => list.Contains(x.Id)).Select(x => x.Id),
            nameof(ApiTokens) => Set<ApiTokens>().Where(x => list.Contains(x.Id)).Select(x => x.Id),
            nameof(ApprovalPolicies) => Set<ApprovalPolicies>().Where(x => list.Contains(x.Id)).Select(x => x.Id),
            nameof(Approvals) => Set<Approvals>().Where(x => list.Contains(x.Id)).Select(x => x.Id),
            nameof(ThresholdBreaches) => Set<ThresholdBreaches>().Where(x => list.Contains(x.Id)).Select(x => x.Id),
            _ => throw new InvalidOperationException($"No workspace check for {table.Name}"),
        };
        return [.. await q.ToListAsync(ct)];
    }
}

/// <summary>A write named a row of another workspace (or wrote a row for one). The API answers 404, as for a row that does not exist (Q-105b).</summary>
public sealed class WorkspaceBoundaryException(string message) : InvalidOperationException(message);

/// <summary>A write was for another tenant, or tried to move a row to one (REOS-199). The API answers 404, as for a row that does not exist.</summary>
public sealed class TenantBoundaryException(string message) : InvalidOperationException(message);

/// <summary>The tenant of each workspace, remembered: a workspace never changes tenant (trg_Tn_Workspaces_Update), so an entry is never stale. Used to stamp the rows a
/// background service or a key-authenticated request writes for a workspace, outside any tenant scope.</summary>
public static class WorkspaceTenants
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> Known = new();

    public static bool TryGet(string workspaceId, out string tenantId) => Known.TryGetValue(workspaceId, out tenantId!);

    internal static async Task LoadAsync(ReleaseDbContext db, IReadOnlyCollection<string> workspaceIds, CancellationToken ct)
    {
        var ids = workspaceIds.ToList();
        foreach (var w in await db.Set<Workspaces>().IgnoreQueryFilters().AsNoTracking().Where(x => ids.Contains(x.Id)).Select(x => new { x.Id, x.TenantId }).ToListAsync(ct))
            Known[w.Id] = w.TenantId;
    }
}
