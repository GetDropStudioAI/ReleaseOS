using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using ReleaseMgmt.Infrastructure.Persistence;

namespace ReleaseMgmt.Infrastructure.Tests;

/// <summary>db/schema.sql is the contract (CLAUDE.md rule 1): the migrated database must equal it.</summary>
public sealed class SchemaContractTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("reos-schema-").FullName;
    private readonly string _schemaText = File.ReadAllText(Path.Combine(RepoRoot(), "db", "schema.sql"));

    public void Dispose() { SqliteConnection.ClearAllPools(); try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private static string RepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !File.Exists(Path.Combine(d.FullName, "db", "schema.sql"))) d = d.Parent;
        return d?.FullName ?? throw new InvalidOperationException("repo root not found");
    }

    private string Migrated()
    {
        var path = Path.Combine(_dir, "migrated.db");
        using var db = TestDb.Context(path);
        db.Database.Migrate();
        return path;
    }

    private string FromSchemaSql()
    {
        var path = Path.Combine(_dir, "reference.db");
        using var c = new SqliteConnection($"Data Source={path};Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = _schemaText;
        cmd.ExecuteNonQuery();
        return path;
    }

    private static List<(string Type, string Name, string Sql)> Master(string db)
    {
        using var c = new SqliteConnection($"Data Source={db};Mode=ReadOnly;Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT type, name, COALESCE(sql,'') FROM sqlite_master WHERE name NOT LIKE 'sqlite_%' AND name NOT LIKE '__EFMigrations%' ORDER BY type, name";
        using var r = cmd.ExecuteReader();
        var rows = new List<(string, string, string)>();
        while (r.Read()) rows.Add((r.GetString(0), r.GetString(1), r.GetString(2)));
        return rows;
    }

    [SqliteOnlyFact("checks the EF-migrated SQLite database against db/schema.sql (Postgres has its own oracle: tests/reference/test_parity.py)")]
    public void Migrated_database_has_exactly_the_trigger_names_in_schema_sql()
    {
        var expected = Regex.Matches(_schemaText, @"^CREATE TRIGGER (\w+)", RegexOptions.Multiline).Select(m => m.Groups[1].Value).Order().ToList();
        var actual = Master(Migrated()).Where(r => r.Type == "trigger").Select(r => r.Name).Order().ToList();
        Assert.Equal(573, expected.Count);   // minus 4 dead rules removed by upgrade 038 (REOS-198); 1 for tenant region fixed at creation (REOS-221) + 34 for tenant export, deletion and offboarding (REOS-205: default tenant never offboarded, no deletion without a recorded request, retention and legal-hold backstops, request fixed, audit kept, final states, certificate rules, 5 keep-the-record rules, 10 tenant rules) + 23 for the GitHub deployment protection rule (REOS-171: 5 workspace rules, 12 protection rules, 6 tenant rules) + 15 for Microsoft 365 (REOS-172: workspace and tenant rules for 2 tables, an item keeps its identity, a closed one is final, approval, sent only after approval, consent, target and write-back switches) + 5 for the job queue (REOS-201) + 12 for per-tenant secrets (REOS-202) + 17 for per-tenant SSO and SCIM (REOS-200: 7 tenant-fixed rules, certificate, workspace, SAML-needs-certificate, provisioned-person, group-member and identity-binding tenant rules) + 132 for the tenant model (REOS-199: 65 insert + 61 move rules on the root tables, 6 on workspaces, people, memberships and tenants) + 18 for the GitHub App (REOS-170) + 13 for ServiceNow write-back (REOS-169) + 17 for scheduled reports (REOS-217) + 3 for milestone dependencies (REOS-216) + 12 for the executive weekly digest (REOS-214) + 8 for Jira write-back (REOS-168) + 6 for CAB meeting scheduling (REOS-178) + 15 for the AI allowance, usage ledger and credit packs (REOS-185) + 5 for the AI audit trail (REOS-184) + 6 for outbound webhooks (REOS-164) + 4 for API tokens and idempotency keys (REOS-183/163) + 42 + 49 workspace-boundary triggers (REOS-104) + 16 release-model, deployment and boundary triggers (REOS-107/109/110) + 23 for telemetry, control, approvals and the audit chain (REOS-111 to 114) + 3 for release types (REOS-116) + 4 for clients (REOS-118) + 1 for versions (REOS-117) + 4 for client dates (REOS-119) + 10 for template governance (REOS-122)
        Assert.Equal(expected, actual);
    }

    [SqliteOnlyFact("checks the EF-migrated SQLite database against db/schema.sql (Postgres has its own oracle: tests/reference/test_parity.py)")]
    public void Migrated_database_matches_schema_sql_tables_indexes_and_triggers_verbatim()
    {
        var migrated = Master(Migrated());
        var reference = Master(FromSchemaSql());
        Assert.Equal(143, reference.Count(r => r.Type == "table"));   // TenantOffboardings, OffboardingChecklistItems, TenantExports, TenantLegalHolds, TenantDeletionCertificates (REOS-205) + GitHubProtectionApps, GitHubProtectionRules, GitHubProtectionDecisions (REOS-171) + Microsoft365Settings, Microsoft365Items (REOS-172) + Jobs, JobSchedules (REOS-201) + TenantKeys, SecretAccessLog (REOS-202) + TenantIdentityProviders, TenantIdpCertificates, TenantGroupRoleMappings, ScimTokens, ScimUsers, ScimGroups, ScimGroupMembers, SsoAssertionReplays (REOS-200) + Tenants (REOS-199) + GitHubInstallations, GitHubRepositories, GitHubPullRequests, GitHubTags, GitHubManifests, GitHubManifestItems (REOS-170) + ServiceNowWritebackSettings, ServiceNowChanges, ServiceNowCabObservations (REOS-169) + ScheduledReports, ScheduledReportRecipients, ScheduledReportSends (REOS-217) + MilestoneDependencies (REOS-216) + ExecDigestSettings, ExecDigestRecipients, ExecDigestSends (REOS-214) + JiraWritebackSettings, JiraWritebacks (REOS-168) + CabMeetingSeries (REOS-178) + AiAllowancePeriods, AiUsageLedger, AiCreditPacks (REOS-185) + AiActions, AiWorkspaceSettings (REOS-184) + WebhookSubscriptions, WebhookDeliveries, WebhookDeliveryAttempts (REOS-164) + WorkspaceModules (REOS-174) + ApiTokens + IdempotencyKeys (REOS-162/163) + 49 + Workspaces, WorkspaceMembers (REOS-104) + 7 (REOS-107/109/110) + 9 (REOS-111 to 114) + Clients (REOS-118) + ReleaseVersions (REOS-117) + ReleaseClientDates (REOS-119) + TemplateTasks, TemplateMilestones (REOS-122)
        Assert.Equal(120, reference.Count(r => r.Type == "index"));   // 5 for tenant offboarding (REOS-205) + 5 for the GitHub deployment protection rule (REOS-171) + 2 for Microsoft 365 (REOS-172) + 5 for the job queue (REOS-201) + 2 for per-tenant secrets (REOS-202) + 6 for per-tenant SSO and SCIM (REOS-200) + 2 for the tenant model (REOS-199) + 4 for the GitHub App (REOS-170) + 2 for ServiceNow write-back (REOS-169) + 3 for scheduled reports (REOS-217) + IX_MilestoneDependencies_DependsOn (REOS-216) + 2 for the executive weekly digest (REOS-214) + 2 for Jira write-back (REOS-168) + 2 for CAB meeting scheduling (REOS-178) + 6 for the AI allowance (REOS-185) + 3 for the AI audit trail (REOS-184) + 4 for outbound webhooks (REOS-164) + IX_ApiTokens_Workspace + IX_IdempotencyKeys_Expires (REOS-162/163) + 23 + IX_WorkspaceMembers_User, IX_Trains_Workspace, IX_Audit_Workspace + 5 (UX_Trains_Key, IX_Deployments_*, IX_DeploymentEvents_Deployment) + 9 (REOS-111 to 114) + UX_Trains_VersionSlot (REOS-117)
        Assert.Equal(reference.Select(r => (r.Type, r.Name)), migrated.Select(r => (r.Type, r.Name)));
        foreach (var (a, b) in reference.Zip(migrated)) Assert.Equal(a.Sql, b.Sql); // DDL text identical, incl. CHECKs
    }

    [SqliteOnlyFact("checks the EF-migrated SQLite database against db/schema.sql (Postgres has its own oracle: tests/reference/test_parity.py)")]
    public void Migrated_database_starts_with_the_default_workspace_and_raw_rows_land_in_it()
    {
        using var c = new SqliteConnection($"Data Source={Migrated()};Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT Id || '|' || Slug FROM Workspaces";
        Assert.Equal("default|default", cmd.ExecuteScalar());
        cmd.CommandText = "INSERT INTO Holidays(Day, Name) VALUES ('2026-12-25', 'Christmas'); SELECT WorkspaceId FROM Holidays";
        Assert.Equal(ReleaseMgmt.Domain.Common.WorkspaceIds.Default, cmd.ExecuteScalar());
        Assert.Equal(ReleaseMgmt.Domain.Common.WorkspaceIds.Default, new ReleaseMgmt.Domain.Entities.ReleaseTrains().WorkspaceId);   // EF writes it too
    }

    [SqliteOnlyFact("checks the EF-migrated SQLite database against db/schema.sql (Postgres has its own oracle: tests/reference/test_parity.py)")]
    public void Trigger_creation_order_matches_file_order()
    {
        var expected = Regex.Matches(_schemaText, @"^CREATE TRIGGER (\w+)", RegexOptions.Multiline).Select(m => m.Groups[1].Value).ToList();
        using var c = new SqliteConnection($"Data Source={Migrated()};Mode=ReadOnly;Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='trigger' ORDER BY rowid";
        using var r = cmd.ExecuteReader();
        var actual = new List<string>();
        while (r.Read()) actual.Add(r.GetString(0));
        Assert.Equal(expected, actual);
    }

    [SqliteOnlyFact("checks the EF-migrated SQLite database against db/schema.sql (Postgres has its own oracle: tests/reference/test_parity.py)")]
    public void EF_model_maps_every_table_and_column_and_nothing_else()
    {
        var path = Migrated();
        using var db = new ReleaseDbContext(new DbContextOptionsBuilder<ReleaseDbContext>().UseSqlite($"Data Source={path};Pooling=False").Options);
        var model = db.Model.GetEntityTypes().ToDictionary(e => e.GetTableName()!,
            e => e.GetProperties().Select(p => (Name: p.GetColumnName(), p.IsNullable)).OrderBy(p => p.Name, StringComparer.Ordinal).ToList());   // SQLite orders ordinally

        using var c = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        c.Open();
        var tables = new List<string>();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' AND name NOT LIKE '__EFMigrations%'";
            using var r = cmd.ExecuteReader(); while (r.Read()) tables.Add(r.GetString(0));
        }
        Assert.Equal(tables.Order(), model.Keys.Order());
        foreach (var t in tables)
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = $"SELECT name, \"notnull\", pk FROM pragma_table_info('{t}') ORDER BY name";
            using var r = cmd.ExecuteReader();
            var cols = new List<(string, bool)>();
            while (r.Read()) cols.Add((r.GetString(0), r.GetInt32(1) == 0 && r.GetInt32(2) == 0));
            Assert.True(cols.SequenceEqual(model[t].Select(p => (p.Name!, p.IsNullable))), $"Model/table mismatch for {t}");
        }
    }

    [SqliteOnlyFact("checks the EF-migrated SQLite database against db/schema.sql (Postgres has its own oracle: tests/reference/test_parity.py)")]
    public void Every_entity_uses_the_no_RETURNING_save_path()
    {
        using var db = new ReleaseDbContext(new DbContextOptionsBuilder<ReleaseDbContext>().UseSqlite("Data Source=:memory:").Options);
        foreach (var e in db.Model.GetEntityTypes())
        {
            var table = Microsoft.EntityFrameworkCore.Metadata.StoreObjectIdentifier.Table(e.GetTableName()!, e.GetSchema());
            Assert.False(e.IsSqlReturningClauseUsed(table), $"{e.Name} still uses RETURNING");
        }
    }
}
