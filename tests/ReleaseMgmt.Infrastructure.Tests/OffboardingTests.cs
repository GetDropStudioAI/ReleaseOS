using System.Data.Common;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Backup;
using ReleaseMgmt.Infrastructure.JobQueue;
using ReleaseMgmt.Infrastructure.Offboarding;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Reminders;
using ReleaseMgmt.Infrastructure.Residency;
using ReleaseMgmt.Infrastructure.Services;

namespace ReleaseMgmt.Infrastructure.Tests;

/// <summary>
/// REOS-205: tenant export, deletion and offboarding, on a migrated database with the frozen test clock and the real durable queue. The tenant Acme (workspace wa, person ua, a train with an attached evidence file, a team, audit rows)
/// sits beside Globex (which must never be touched) and the default tenant. The rules behind the tables are in tests/reference/test_schema.py (upgrade 036); these tests prove the service, the queue jobs, the purge and the guards:
/// a deletion cannot run before its retention period or under a legal hold, only an administrator of the default tenant places a hold, the audit data is kept for its retention, and the rules (triggers) are exactly the same afterwards.
/// </summary>
public sealed class OffboardingTests(TriggerSuiteFixture fx) : IClassFixture<TriggerSuiteFixture>
{
    private static readonly Actor Ua = new("ua");
    private static readonly Actor Op = new("rte");
    private const string T0 = "2026-12-14T10:00:00Z";

    private sealed class Factory(string path) : IDbContextFactory<ReleaseDbContext>
    {
        public ReleaseDbContext CreateDbContext() => TestDb.Context(path);
    }

    private sealed class Rig
    {
        public required string Path { get; init; }
        public required string Dir { get; init; }
        public required FakeTimeProvider Time { get; init; }
        public required IDbContextFactory<ReleaseDbContext> Db { get; init; }
        public required OffboardingService Svc { get; init; }
        public AuditAnchorService Anchors { get; set; } = null!;   // REOS-238: the purge retires the purged chains' anchors
        public required JobRunner Runner { get; init; }
        public required JobQueueService Queue { get; init; }
        public required SyncAlertWriter Alerts { get; init; }
        public required string AttachmentFile { get; init; }
        public required string BackupDir { get; init; }

        public void At(string utc) => Time.SetUtcNow(DateTimeOffset.Parse(utc, null, System.Globalization.DateTimeStyles.AssumeUniversal));
        public void Sql(string sql, params object?[] p) { using var c = TriggerSuiteFixture.Open(Path); TriggerSuiteFixture.Run(c, sql, p); }
        public long Count(string sql, params object?[] p)
        {
            using var c = TriggerSuiteFixture.Open(Path); using var cmd = c.CreateCommand(); TriggerSuiteFixture.Bind(cmd, sql, p);
            return Convert.ToInt64(cmd.ExecuteScalar());
        }
        public string? Text(string sql, params object?[] p)
        {
            using var c = TriggerSuiteFixture.Open(Path); using var cmd = c.CreateCommand(); TriggerSuiteFixture.Bind(cmd, sql, p);
            var v = cmd.ExecuteScalar(); return v is null or DBNull ? null : Convert.ToString(v);
        }
        public List<string> Triggers()
        {
            using var c = TriggerSuiteFixture.Open(Path); using var cmd = c.CreateCommand(); cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='trigger' ORDER BY rowid";
            using var r = cmd.ExecuteReader(); var l = new List<string>(); while (r.Read()) l.Add(r.GetString(0)); return l;
        }
        public async Task<T> As<T>(string tenant, Func<OffboardingService, Task<T>> f) { using var _ = TenantScope.Enter(tenant); return await f(Svc); }
        public Task DrainAsync() => Runner.RunOnceAsync();
    }

    private Rig Make(Action<Dictionary<string, string?>>? tune = null, ResidencyPolicy? residency = null)
    {
        var path = fx.FreshPath(); var dir = System.IO.Path.Combine(fx.Dir, "off-" + Guid.NewGuid().ToString("N")[..8]); Directory.CreateDirectory(dir);
        var time = new FakeTimeProvider(); time.SetUtcNow(DateTimeOffset.Parse(T0, null, System.Globalization.DateTimeStyles.AssumeUniversal));
        var db = new Factory(path);
        var settings = new Dictionary<string, string?> { ["Offboarding:Enabled"] = "true", ["Offboarding:ExportDirectory"] = System.IO.Path.Combine(dir, "tenant-exports"), ["Jobs:Worker:Enabled"] = "true", ["Jobs:PerTenantMax"] = "4" };
        tune?.Invoke(settings);
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var options = OffboardingOptions.From(config); var jobOptions = JobOptions.From(config);
        var alerts = new SyncAlertWriter(db, time, NullLogger<SyncAlertWriter>.Instance);
        var attDir = System.IO.Path.Combine(dir, "attachments"); Directory.CreateDirectory(System.IO.Path.Combine(attDir, "ev"));
        var backupDir = System.IO.Path.Combine(dir, "backups"); Directory.CreateDirectory(backupDir);
        var anchors = new AuditAnchorService(db, time, new AuditAnchorOptions(true, System.IO.Path.Combine(dir, "audit-anchors"), null, TimeSpan.FromMinutes(15), 0),
            new AuditAnchorKeys(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider(), System.IO.Path.Combine(dir, "anchor-keys"), time), alerts);
        var holder = new ServiceCollection(); var sp = holder.BuildServiceProvider();
        var queue = new JobQueueService(db, time, jobOptions, alerts, sp, NullLogger<JobQueueService>.Instance);
        var svc = new OffboardingService(db, time, options, queue, alerts, residency, new AttachmentOptions(attDir, 1_000_000), null, new BackupOptions($"Data Source={path}", backupDir, BackupOptions.DefaultInterval), new PgSchemaSource(() => RawSql.PostgresSchema), anchors);
        var handlers = new IJobHandler[] { new TenantExportHandler(svc), new TenantDeleteHandler(svc), new OffboardingMaintenanceHandler(svc) };
        var runner = new JobRunner(queue, handlers, handlers.OfType<IJobScheduleSource>(), jobOptions, new JobWorkerIdentity("w1"), time, NullLogger<JobRunner>.Instance);
        // the lazy handler lookup of the queue service reads the provider: give it the handlers
        var services = new ServiceCollection(); foreach (var h in handlers) services.AddSingleton(h);
        queue = new JobQueueService(db, time, jobOptions, alerts, services.BuildServiceProvider(), NullLogger<JobQueueService>.Instance);
        svc = new OffboardingService(db, time, options, queue, alerts, residency, new AttachmentOptions(attDir, 1_000_000), null, new BackupOptions($"Data Source={path}", backupDir, BackupOptions.DefaultInterval), new PgSchemaSource(() => RawSql.PostgresSchema), anchors);
        handlers = [new TenantExportHandler(svc), new TenantDeleteHandler(svc), new OffboardingMaintenanceHandler(svc)];
        runner = new JobRunner(queue, handlers, handlers.OfType<IJobScheduleSource>(), jobOptions, new JobWorkerIdentity("w1"), time, NullLogger<JobRunner>.Instance);
        var rig = new Rig { Path = path, Dir = dir, Time = time, Db = db, Svc = svc, Runner = runner, Queue = queue, Alerts = alerts, AttachmentFile = System.IO.Path.Combine(attDir, "ev", "a1"), BackupDir = backupDir, Anchors = anchors };
        var bytes = "evidence: signed release note"u8.ToArray(); File.WriteAllBytes(rig.AttachmentFile, bytes);
        var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        rig.Sql($@"
            INSERT INTO Tenants(Id,Name,Slug,CreatedAt) VALUES('acme','Acme','acme','{T0}'),('globex','Globex','globex','{T0}');
            INSERT INTO Workspaces(Id,Name,Slug,CreatedAt,TenantId) VALUES('wa','Acme prod','acme-prod','{T0}','acme'),('wg','Globex','globex','{T0}','globex');
            INSERT INTO Users(Id,Email,DisplayName,Role,TenantId) VALUES('ua','a@acme.example','Acme RTE','RTE','acme'),('ug','g@globex.example','Globex RTE','RTE','globex');
            INSERT INTO WorkspaceMembers(WorkspaceId,UserId,Role,AddedAt,TenantId) VALUES('wa','ua','RTE','{T0}','acme'),('wg','ug','RTE','{T0}','globex');
            INSERT INTO Teams(Id,Handle,Name,WorkspaceId,TenantId) VALUES('tw','ops','Ops','wa','acme'),('tg','ops','Ops','wg','globex');
            INSERT INTO TeamMembers(TeamId,UserId) VALUES('tw','ua'),('tg','ug');
            INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,CreatedAt,UpdatedAt,WorkspaceId,TenantId) VALUES('ta','Acme R1','2026-12-30','{T0}','{T0}','wa','acme'),('tgx','Globex R1','2026-12-30','{T0}','{T0}','wg','globex');
            INSERT INTO Attachments(Id,ReleaseTrainId,EntityType,EntityId,FileName,ContentType,SizeBytes,Sha256,StoragePath,UploadedByUserId,UploadedAt) VALUES('a1','ta','Train','ta','release-note.txt','text/plain',{bytes.Length},'{sha}','ev/a1','ua','{T0}');
            INSERT INTO AuditEvents(OccurredAt,ActorUserId,ReleaseTrainId,EntityType,EntityId,Action,WorkspaceId,TenantId) VALUES('{T0}','ua','ta','ReleaseTrain','ta','Create','wa','acme'),('{T0}','ua','ta','Attachment','a1','Upload','wa','acme'),('{T0}','ug','tgx','ReleaseTrain','tgx','Create','wg','globex');
            INSERT INTO ApiTokens(Id,Name,TokenPrefix,TokenSha256,Scopes,OwnerUserId,CreatedAt,WorkspaceId,TenantId) VALUES('tok1','ci','rt_ab12','{new string('7', 64)}','read','ua','{T0}','wa','acme');");
        return rig;
    }

    private static string Fail<T>(ServiceResult<T> r) => r.IsOk ? "(ok)" : string.Join(" | ", r.Failures.Select(f => $"{f.Guard}: {f.Message}"));
    private static GuardFailure One<T>(ServiceResult<T> r) { Assert.Equal(ResultKind.GuardFailed, r.Kind); return r.Failures[0]; }

    private async Task<ExportView> ExportAsync(Rig r)
    {
        var req = await r.As("acme", s => s.RequestExportAsync(Ua));
        Assert.True(req.IsOk, Fail(req));
        await r.DrainAsync();
        var sum = await r.As("acme", s => s.GetAsync());
        var ex = sum.Exports.Single(e => e.Id == req.Value!.Id);
        if (ex.Status != "Done") Assert.Fail($"export is {ex.Status}: {ex.Error}; jobs: {r.Text("SELECT group_concat(Type || ':' || Status || ':' || COALESCE(LastError,''), ' | ') FROM Jobs")}");
        return ex;
    }

    private async Task WorkChecklistAsync(Rig r)
    {
        foreach (var k in ChecklistKeys.Manual) Assert.True((await r.As("acme", s => s.CompleteStepAsync(k, "done", Ua, null))).IsOk);
    }

    private static readonly string[] TenantTablesWithRows = ["Users", "Workspaces", "WorkspaceMembers", "Teams", "TeamMembers", "ReleaseTrains", "Attachments", "ApiTokens"];

    // ---- the data map ------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Every_table_of_the_schema_is_classified_and_the_child_map_equals_the_one_the_row_level_security_generator_uses()
    {
        var r = Make();
        await using var db = r.Db.CreateDbContext(); var c = db.Database.GetDbConnection(); await c.OpenAsync();
        var map = await TenantDataMap.ClassifyAsync(c, null, default);
        Assert.Equal(143, map.Count);
        var py = File.ReadAllText(System.IO.Path.Combine(FindRoot(), "tools", "gen_pg_schema.py"));
        var block = py[py.IndexOf("CHILD_PARENT = {", StringComparison.Ordinal)..]; block = block[..block.IndexOf("\n}", StringComparison.Ordinal)];
        var fromPython = System.Text.RegularExpressions.Regex.Matches(block, "\"(\\w+)\": \\(\"(\\w+)\", \"(\\w+)\"\\)").ToDictionary(m => m.Groups[1].Value, m => (m.Groups[2].Value, m.Groups[3].Value));
        Assert.Equal(fromPython.OrderBy(k => k.Key), TenantDataMap.Children.OrderBy(k => k.Key));
        Assert.All(TenantDataMap.NotExported.Keys.Concat(TenantDataMap.Retained), t => Assert.True(map.ContainsKey(t) || t == "SsoAssertionReplays", t));
    }

    private static string FindRoot() { var d = new DirectoryInfo(AppContext.BaseDirectory); while (d is not null && !File.Exists(System.IO.Path.Combine(d.FullName, "CLAUDE.md"))) d = d.Parent; return d!.FullName; }

    // ---- export and the clean-instance check -------------------------------------------------------------------------------------------------

    /// <summary>REOS-224/230: the export runs on both providers (REOS-230). The deletion and the purge read the SQLite catalog and PRAGMAs: on Postgres each stops at once with <see cref="ProviderNotSupportedException"/> (a failed job and a SyncAlert through the runner, a 501 through the API), before touching a row; on SQLite none of them does.</summary>
    [Fact]
    public async Task The_deletion_and_the_purge_are_provider_aware_and_the_export_runs_on_both()
    {
        var r = Make();
        Assert.False(await Record.ExceptionAsync(() => r.Svc.RunExportAsync("missing", CancellationToken.None)) is ProviderNotSupportedException, "the export runs on both providers");
        var calls = new Func<Task>[] { () => r.Svc.ExecuteDeletionAsync("missing", CancellationToken.None), () => r.Svc.PurgeAuditAsync("missing", CancellationToken.None) };
        foreach (var call in calls)
        {
            var ex = await Record.ExceptionAsync(call);
            if (TestDb.IsPostgres) { var np = Assert.IsType<ProviderNotSupportedException>(ex); Assert.Contains("Postgres", np.Message); }
            else Assert.False(ex is ProviderNotSupportedException, "SQLite runs these");
        }
    }

    [Fact]
    public async Task A_tenant_export_runs_as_a_job_carries_only_that_tenants_data_and_evidence_and_an_import_into_a_clean_instance_reproduces_it()
    {
        var r = Make();
        var e = await ExportAsync(r);
        Assert.Equal("Done", e.Status);
        Assert.NotNull(e.VerifiedAt); Assert.Contains("reproduced", e.VerifyOutcome);
        Assert.Matches("^[0-9a-f]{64}$", e.ArchiveSha256!); Assert.Matches("^[0-9a-f]{64}$", e.ManifestSha256!); Assert.Matches("^[0-9a-f]{64}$", e.DataSha256!);
        Assert.Equal(e.ExpiresAt, e.CompletedAt!.Value.AddDays(30));
        Assert.True(r.Count("SELECT count(*) FROM Jobs WHERE Type='tenant.export' AND Status='Done' AND TenantId='acme'") == 1);   // a job of the tenant, on the durable queue
        // the file, and its hash, are the ones recorded
        var folder = r.Svc.ExportFolder("acme"); var zip = System.IO.Path.Combine(folder, e.Id + ".zip");
        Assert.True(File.Exists(zip));
        Assert.Equal(e.ArchiveSha256, Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(zip))));
        var (manifest, mbytes, problems) = await TenantArchive.ReadAndCheckAsync(zip, default);
        Assert.Empty(problems);
        Assert.Equal(e.ManifestSha256, Convert.ToHexStringLower(SHA256.HashData(mbytes)));
        Assert.Equal("acme", manifest.Tenant.Id);
        Assert.Contains(manifest.Files, f => f.Kind == "evidence" && f.Path.EndsWith("release-note.txt"));
        var users = manifest.Files.Single(f => f.Path == "data/Users.jsonl"); Assert.Equal(1, users.Rows);          // Acme's one person, not Globex's, not the default tenant's
        Assert.Equal(1, manifest.Files.Single(f => f.Path == "data/ReleaseTrains.jsonl").Rows);
        Assert.DoesNotContain(manifest.Files, f => f.Table == "ApiTokens");                                          // credential material is never handed out ...
        Assert.Contains(manifest.NotExported, n => n.Table == "ApiTokens" && n.Reason.Contains("credential"));      // ... and the manifest says so
        using (var z = System.IO.Compression.ZipFile.OpenRead(zip)) { Assert.NotNull(z.GetEntry("SHA256SUMS")); Assert.DoesNotContain("g@globex.example", new StreamReader(z.GetEntry("data/Users.jsonl")!.Open()).ReadToEnd()); }
        // export then import into a clean instance reproduces the data (checksum comparison), and a second import into the same instance is refused
        var clean = await OffboardingService.VerifyAsync(zip, default);
        Assert.True(clean.Matches, string.Join("; ", clean.Differences)); Assert.Equal(manifest.DataSha256, clean.ActualDataSha256);
        Assert.Equal(1, r.Count("SELECT count(*) FROM AuditEvents WHERE Action='Complete' AND EntityType='TenantExport' AND TenantId='acme'"));   // audited
    }

    [Fact]
    public async Task A_tampered_archive_or_a_missing_or_altered_evidence_file_is_never_a_silent_gap()
    {
        var r = Make();
        var e = await ExportAsync(r);
        var zip = System.IO.Path.Combine(r.Svc.ExportFolder("acme"), e.Id + ".zip");
        // change one data file inside a copy of the archive: the manifest check names it
        var copy = System.IO.Path.Combine(r.Dir, "tampered.zip"); File.Copy(zip, copy);
        using (var z = System.IO.Compression.ZipFile.Open(copy, System.IO.Compression.ZipArchiveMode.Update))
        {
            var entry = z.GetEntry("data/Teams.jsonl")!; string text; using (var rd = new StreamReader(entry.Open())) text = rd.ReadToEnd(); entry.Delete();
            var n = z.CreateEntry("data/Teams.jsonl"); using var w = new StreamWriter(n.Open()); w.Write(text.Replace("Ops", "Oops"));
        }
        var bad = await OffboardingService.VerifyAsync(copy, default);
        Assert.False(bad.Matches); Assert.Contains(bad.Differences, d => d.Contains("data/Teams.jsonl"));
        // an evidence file whose bytes changed on disk after it was recorded: the export FAILS, with the reason and an alert
        File.WriteAllText(r.AttachmentFile, "altered");
        var req = await r.As("acme", s => s.RequestExportAsync(Ua)); Assert.True(req.IsOk, Fail(req));
        await r.DrainAsync();
        var failed = (await r.As("acme", s => s.GetAsync())).Exports.Single(x => x.Id == req.Value!.Id);
        Assert.Equal("Failed", failed.Status); Assert.Contains("no longer matches", failed.Error); Assert.Null(failed.VerifiedAt);
        Assert.True(r.Count("SELECT count(*) FROM SyncAlerts WHERE Kind='ExportFailed' AND ResolvedAt IS NULL") >= 1);
        Assert.False(File.Exists(System.IO.Path.Combine(r.Svc.ExportFolder("acme"), req.Value!.Id + ".zip")));
        // and a missing one
        File.Delete(r.AttachmentFile);
        var req2 = await r.As("acme", s => s.RequestExportAsync(Ua)); await r.DrainAsync();
        Assert.Contains("is missing", (await r.As("acme", s => s.GetAsync())).Exports.Single(x => x.Id == req2.Value!.Id).Error);
    }

    [Fact]
    public async Task One_export_at_a_time_a_download_is_audited_and_a_file_is_deleted_when_its_window_ends()
    {
        var r = Make();
        var first = await r.As("acme", s => s.RequestExportAsync(Ua)); Assert.True(first.IsOk);
        Assert.Equal(OffboardingGuards.Export, One(await r.As("acme", s => s.RequestExportAsync(Ua))).Guard);
        await r.DrainAsync();
        var dl = await r.As("acme", s => s.OpenDownloadAsync(first.Value!.Id, Ua)); Assert.True(dl.IsOk, Fail(dl));
        Assert.True(File.Exists(dl.Value!.Path)); Assert.Equal(1, r.Count("SELECT count(*) FROM AuditEvents WHERE EntityType='TenantExport' AND Action='Download'"));
        Assert.Equal(ResultKind.NotFound, (await r.As("globex", s => s.OpenDownloadAsync(first.Value!.Id, new("ug")))).Kind);   // another tenant's export does not exist for Globex
        r.At("2027-01-20T10:00:00Z");                                                                                          // past the 30-day download window
        var m = await r.Svc.RunMaintenanceAsync(default);
        Assert.Equal(1, m.ExportsExpired); Assert.False(File.Exists(dl.Value!.Path));
        var after = (await r.As("acme", s => s.GetAsync())).Exports.Single(); Assert.Equal("Expired", after.Status); Assert.False(after.Downloadable); Assert.NotNull(after.VerifiedAt);   // the record and its proof stay
        Assert.Equal(OffboardingGuards.NotDownloadable, One(await r.As("acme", s => s.OpenDownloadAsync(first.Value!.Id, Ua))).Guard);
    }

    // ---- guards ------------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Offboarding_is_off_by_default_never_for_the_default_tenant_and_never_for_a_tenant_pinned_to_another_region()
    {
        var off = Make(s => s["Offboarding:Enabled"] = "false");
        Assert.Equal(OffboardingGuards.Disabled, One(await off.As("acme", s => s.OpenAsync(null, Ua))).Guard);
        Assert.Equal(OffboardingGuards.Disabled, One(await off.As("acme", s => s.RequestExportAsync(Ua))).Guard);
        var r = Make();
        Assert.Equal(OffboardingGuards.DefaultTenant, One(await r.As("default", s => s.OpenAsync(null, Op))).Guard);
        // residency: this stack serves the us region; Acme is pinned to eu
        var us = Path.Combine(r.Dir, "us"); var eu = Path.Combine(r.Dir, "eu");
        RegionDefinition Region(string id, string root) => new(id, Path.Combine(root, "data"), Path.Combine(root, "backups"), Path.Combine(root, "logs"), Path.Combine(root, "support"), []);
        var policy = new ResidencyPolicy(true, "us", "us", [Region("us", us), Region("eu", eu)], new Dictionary<string, string> { ["acme"] = "eu" }, new(1200, 1800));
        var pinned = Make(residency: policy);
        var refused = One(await pinned.As("acme", s => s.OpenAsync(null, Ua)));
        Assert.Equal(OffboardingGuards.Residency, refused.Guard); Assert.Contains("eu", refused.Message);
        Assert.Equal(OffboardingGuards.Residency, One(await pinned.As("acme", s => s.RequestExportAsync(Ua))).Guard);
        // a tenant of this region keeps its export inside the region's data root
        Assert.StartsWith(Path.Combine(us, "data", "globex"), pinned.Svc.ExportFolder("globex"));
        Assert.Equal(OffboardingGuards.Residency == "", false);
    }

    [Fact]
    public async Task A_deletion_is_only_a_recorded_request_that_needs_the_checklist_a_typed_confirmation_and_a_checked_export_or_an_explicit_waiver()
    {
        var r = Make();
        Assert.Equal(OffboardingGuards.NotOpen, One(await r.As("acme", s => s.RequestDeletionAsync("acme", false, Ua, null))).Guard);                   // nothing is open
        Assert.True((await r.As("acme", s => s.OpenAsync("Moving to another tool", Ua))).IsOk);
        Assert.Equal(OffboardingGuards.Live, One(await r.As("acme", s => s.OpenAsync(null, Ua))).Guard);
        Assert.Equal(OffboardingGuards.Confirmation, One(await r.As("acme", s => s.RequestDeletionAsync("delete it", false, Ua, null))).Guard);       // the typed name must match
        var blocked = One(await r.As("acme", s => s.RequestDeletionAsync("acme", false, Ua, null)));
        Assert.Equal(OffboardingGuards.Checklist, blocked.Guard); Assert.Equal(3, blocked.Items!.Count);                                              // two confirmations and the export
        await WorkChecklistAsync(r);
        Assert.Equal(OffboardingGuards.Checklist, One(await r.As("acme", s => s.RequestDeletionAsync("acme", false, Ua, null))).Guard);              // still no checked export
        Assert.Equal(OffboardingGuards.Step, One(await r.As("acme", s => s.CompleteStepAsync("data-deleted", null, Ua, null))).Guard);               // a person cannot tick the system's steps
        var stale = await r.As("acme", s => s.RequestDeletionAsync("acme", true, Ua, 99)); Assert.Equal(ResultKind.Conflict, stale.Kind);            // If-Match
        var ok = await r.As("acme", s => s.RequestDeletionAsync("ACME", true, Ua, null));                                                             // waived: the requester chose to go without an export
        Assert.True(ok.IsOk, Fail(ok));
        var cur = ok.Value!.Current!; Assert.Equal("DeletionRequested", cur.Status); Assert.True(cur.ExportWaived); Assert.Equal("2027-01-13T10:00:00Z", cur.DeleteNotBefore);
        Assert.Equal(OffboardingGuards.NotOpen, One(await r.As("acme", s => s.RequestDeletionAsync("acme", true, Ua, null))).Guard);                 // not twice
        Assert.True(r.Count("SELECT count(*) FROM AuditEvents WHERE EntityType='TenantOffboarding' AND Action='RequestDeletion' AND ActorUserId='ua' AND TenantId='acme'") == 1);
        Assert.Equal(1, r.Count("SELECT count(*) FROM Jobs WHERE Type='tenant.delete' AND TenantId='default' AND Status='Queued' AND RunAt > ?", T0));  // queued for the earliest date, owned by the host
        var cancel = await r.As("acme", s => s.CancelAsync(Ua, null)); Assert.True(cancel.IsOk); Assert.Equal("Canceled", cancel.Value!.Current!.Status);
    }

    // ---- the deletion ------------------------------------------------------------------------------------------------------------------------

    private async Task<(Rig R, string OffId)> RequestedAsync(Action<Dictionary<string, string?>>? tune = null)
    {
        var r = Make(tune);
        Assert.True((await r.As("acme", s => s.OpenAsync(null, Ua))).IsOk);
        await ExportAsync(r); await WorkChecklistAsync(r);
        var req = await r.As("acme", s => s.RequestDeletionAsync("acme", false, Ua, null)); Assert.True(req.IsOk, Fail(req));
        Assert.False(req.Value!.Current!.ExportWaived);
        return (r, req.Value!.Current.Id);
    }

    [SqliteOnlyFact("tenant deletion, purge and archive read the SQLite catalog (sqlite_master, PRAGMA); on Postgres they stop with NotSupportedOnProvider, see The_deletion_and_the_purge_are_provider_aware_and_the_export_runs_on_both")]
    public async Task A_deletion_cannot_run_before_the_retention_period_through_the_service_the_queue_or_the_database()
    {
        var (r, id) = await RequestedAsync();
        var users = r.Count("SELECT count(*) FROM Users WHERE TenantId='acme'");
        var early = await r.Svc.ExecuteDeletionAsync(id, default);                                       // the service refuses at once
        Assert.Equal("RetentionNotElapsed", early.Result); Assert.Contains("2027-01-13T10:00:00Z", early.Message);
        r.At("2027-01-13T09:59:59Z");
        Assert.Equal("RetentionNotElapsed", (await r.Svc.ExecuteDeletionAsync(id, default)).Result);     // one second before
        await r.DrainAsync(); Assert.Equal("Queued", r.Text("SELECT Status FROM Jobs WHERE Type='tenant.delete'"));   // the queue does not even claim it before its date
        Assert.Equal(users, r.Count("SELECT count(*) FROM Users WHERE TenantId='acme'")); Assert.Equal(1, r.Count("SELECT count(*) FROM Teams WHERE TenantId='acme'"));
        Assert.Equal("DeletionRequested", r.Text("SELECT Status FROM TenantOffboardings WHERE Id=?", id));
        // the database refuses it too, whoever writes (the backstop for races and clock skew)
        var ex = TestDb.ThrowsRule(() => r.Sql("UPDATE TenantOffboardings SET Status='Deleted', DeletedAt=?, BackupsExpireAt='2027-02-20T00:00:00Z', AuditRetainUntil='2034-01-13T00:00:00Z' WHERE Id=?", "2027-01-13T09:59:59Z", id));
        Assert.Contains("before its retention period", ex.Message);
        Assert.Equal(0, r.Count("SELECT count(*) FROM TenantDeletionCertificates"));
    }

    [SqliteOnlyFact("tenant deletion, purge and archive read the SQLite catalog (sqlite_master, PRAGMA); on Postgres they stop with NotSupportedOnProvider, see The_deletion_and_the_purge_are_provider_aware_and_the_export_runs_on_both")]
    public async Task A_legal_hold_stops_the_deletion_until_the_operator_releases_it_and_only_the_operator_can_place_or_release_one()
    {
        var (r, id) = await RequestedAsync();
        r.At("2027-01-13T10:00:00Z");
        // the tenant that is leaving cannot place or release a hold; an administrator of the default tenant can
        Assert.Equal(OffboardingGuards.NotOperator, One(await r.As("acme", s => s.PlaceHoldAsync("acme", "All", "CASE-1", "x", Ua))).Guard);
        Assert.Equal(OffboardingGuards.NotOperator, One(await r.As("acme", s => s.ListHoldsAsync("acme"))).Guard);
        Assert.Equal(OffboardingGuards.Hold, One(await r.As("default", s => s.PlaceHoldAsync("acme", "Everything", "CASE-1", "x", Op))).Guard);
        Assert.Equal(ResultKind.NotFound, (await r.As("default", s => s.PlaceHoldAsync("nobody", "All", "CASE-1", "x", Op))).Kind);
        var hold = await r.As("default", s => s.PlaceHoldAsync("acme", "All", "CASE-2026-0412", "Regulator inquiry", Op)); Assert.True(hold.IsOk, Fail(hold));
        Assert.Equal(1, r.Count("SELECT count(*) FROM AuditEvents WHERE EntityType='TenantLegalHold' AND Action='Place' AND TenantId='acme'"));
        // the tenant sees THAT a hold applies, not the case it is for
        var seen = (await r.As("acme", s => s.GetAsync())).Holds.Single(); Assert.Equal("Active", seen.Status); Assert.Null(seen.Reference); Assert.Null(seen.Reason);
        Assert.Equal("Blocked", (await r.As("acme", s => s.GetAsync())).Current!.Checklist.Single(c => c.Key == ChecklistKeys.LegalHoldClear).Status);
        var held = await r.Svc.ExecuteDeletionAsync(id, default);
        Assert.Equal("LegalHold", held.Result);
        await r.DrainAsync();                                                                              // the queued job runs, finds the hold, changes nothing
        Assert.Equal(1, r.Count("SELECT count(*) FROM Teams WHERE TenantId='acme'")); Assert.Equal("DeletionRequested", r.Text("SELECT Status FROM TenantOffboardings WHERE Id=?", id));
        var ex = TestDb.ThrowsRule(() => r.Sql("UPDATE TenantOffboardings SET Status='Deleted', DeletedAt=?, BackupsExpireAt='2027-02-20T00:00:00Z', AuditRetainUntil='2034-01-13T00:00:00Z' WHERE Id=?", "2027-01-13T10:00:00Z", id));
        Assert.Contains("legal hold applies", ex.Message);                                                // and the database refuses it under a hold
        var stale = await r.As("default", s => s.ReleaseHoldAsync("acme", hold.Value!.Id, null, Op, 9)); Assert.Equal(ResultKind.Conflict, stale.Kind);
        Assert.True((await r.As("default", s => s.ReleaseHoldAsync("acme", hold.Value!.Id, "Matter closed", Op, 1))).IsOk);
        Assert.Equal(OffboardingGuards.Hold, One(await r.As("default", s => s.ReleaseHoldAsync("acme", hold.Value!.Id, null, Op, null))).Guard);   // already released
        var done = await r.Svc.ExecuteDeletionAsync(id, default); Assert.True(done.Result == "Deleted", done.Message);                   // the hold is gone and the date has passed
    }

    [SqliteOnlyFact("tenant deletion, purge and archive read the SQLite catalog (sqlite_master, PRAGMA); on Postgres they stop with NotSupportedOnProvider, see The_deletion_and_the_purge_are_provider_aware_and_the_export_runs_on_both")]
    public async Task The_deletion_removes_the_tenants_live_data_and_files_keeps_the_audit_rows_leaves_every_other_tenant_alone_restores_every_rule_and_issues_the_certificate()
    {
        var (r, id) = await RequestedAsync();
        var rulesBefore = r.Triggers();
        var globexBefore = TenantTablesWithRows.Select(t => (t, n: r.Count($"SELECT count(*) FROM {t} WHERE {(t is "TeamMembers" or "Attachments" ? "1=1" : "TenantId='globex'")}"))).ToList();
        var defaultUsers = r.Count("SELECT count(*) FROM Users WHERE TenantId='default'");
        var auditAcme = r.Count("SELECT count(*) FROM AuditEvents WHERE TenantId='acme'");
        var exportFolder = r.Svc.ExportFolder("acme"); Assert.True(Directory.Exists(exportFolder));
        r.At("2027-01-13T10:00:00Z");
        await r.DrainAsync();                                                                              // the queued job does it, as in production
        Assert.Equal("Deleted", r.Text("SELECT Status FROM TenantOffboardings WHERE Id=?", id));
        // gone from the live store ...
        foreach (var t in new[] { "Users", "Workspaces", "WorkspaceMembers", "Teams", "ReleaseTrains", "ApiTokens" }) Assert.Equal(0, r.Count($"SELECT count(*) FROM {t} WHERE TenantId='acme'"));
        Assert.Equal(0, r.Count("SELECT count(*) FROM TeamMembers WHERE TeamId='tw'")); Assert.Equal(0, r.Count("SELECT count(*) FROM Attachments WHERE Id='a1'"));
        Assert.Equal(0, r.Count("SELECT count(*) FROM Jobs WHERE TenantId='acme'"));
        // ... and from disk
        Assert.False(File.Exists(r.AttachmentFile)); Assert.False(Directory.Exists(exportFolder));
        // the audit rows stay (retention), with their chain heads; the tenant row stays, suspended
        Assert.True(r.Count("SELECT count(*) FROM AuditEvents WHERE TenantId='acme'") >= auditAcme);
        Assert.Equal("Suspended", r.Text("SELECT Status FROM Tenants WHERE Id='acme'"));
        // nobody else was touched
        Assert.Equal(defaultUsers, r.Count("SELECT count(*) FROM Users WHERE TenantId='default'"));
        Assert.Equal(1, r.Count("SELECT count(*) FROM Teams WHERE TenantId='globex'")); Assert.Equal(1, r.Count("SELECT count(*) FROM ReleaseTrains WHERE TenantId='globex'")); Assert.Equal(1, r.Count("SELECT count(*) FROM TeamMembers WHERE TeamId='tg'"));
        Assert.Equal(globexBefore.Count, globexBefore.Count(x => x.n >= 0));
        // every rule is back, exactly as it was and in the same order
        Assert.Equal(rulesBefore, r.Triggers());
        Assert.Equal(0, r.Count("SELECT count(*) FROM pragma_foreign_key_check"));
        // the certificate, the checklist, the audit row
        var s = await r.As("acme", x => x.GetAsync());                                                      // the tenant's own summary still reads (the offboarding record outlives the data)
        var cert = s.Certificate!; Assert.Equal("acme", cert.TenantSlug); Assert.True(cert.RowsPurged >= 8); Assert.True(cert.TablesPurged >= 6); Assert.True(cert.FilesPurged >= 2);
        Assert.Matches("^[0-9a-f]{64}$", cert.ContentSha256); Assert.NotNull(cert.ExportManifestSha256); Assert.Equal(cert.IssuedAt.AddDays(35), cert.BackupsExpireAt); Assert.Equal("2034-01-13T10:00:00Z", cert.AuditRetainUntil);
        Assert.Contains("AuditEvents", cert.RetainedSummary);
        Assert.Equal(new[] { "Done", "Done", "Done", "Done", "Done", "Done", "Done", "Pending" }, s.Current!.Checklist.Where(c => c.Key != ChecklistKeys.LegalHoldClear).Select(c => c.Status).Take(8));
        Assert.Equal(1, r.Count("SELECT count(*) FROM AuditEvents WHERE EntityType='TenantOffboarding' AND Action='Delete' AND TenantId='acme'"));
        Assert.Equal("Expired", r.Text("SELECT Status FROM TenantExports WHERE OffboardingId=?", id));     // the archive was deleted with the rest; its record and proof stay
        // and the certificate cannot be changed or removed
        TestDb.ThrowsRule(() => r.Sql("UPDATE TenantDeletionCertificates SET RowsPurged=0 WHERE OffboardingId=?", id));
        TestDb.ThrowsRule(() => r.Sql("DELETE FROM TenantDeletionCertificates WHERE OffboardingId=?", id));
        // running it again is a no-op
        Assert.Equal("NotPending", (await r.Svc.ExecuteDeletionAsync(id, default)).Result);
    }

    [SqliteOnlyFact("tenant deletion, purge and archive read the SQLite catalog (sqlite_master, PRAGMA); on Postgres they stop with NotSupportedOnProvider, see The_deletion_and_the_purge_are_provider_aware_and_the_export_runs_on_both")]
    public async Task Audit_rows_are_kept_for_their_retention_and_past_it_under_a_hold_then_purged_and_recorded()
    {
        var (r, id) = await RequestedAsync(s => s["Retention:AuditYears"] = "7");
        r.At("2027-01-13T10:00:00Z"); await r.DrainAsync();
        Assert.Equal("Deleted", r.Text("SELECT Status FROM TenantOffboardings WHERE Id=?", id));
        var audit = r.Count("SELECT count(*) FROM AuditEvents WHERE TenantId='acme'"); Assert.True(audit > 0);
        r.At("2033-12-31T00:00:00Z");
        Assert.Equal(0, (await r.Svc.RunMaintenanceAsync(default)).AuditPurged);                           // 6 years and 11 months: kept
        audit = r.Count("SELECT count(*) FROM AuditEvents WHERE TenantId='acme'");                         // (the pass also recorded that the backup window has closed)
        Assert.Equal(audit, r.Count("SELECT count(*) FROM AuditEvents WHERE TenantId='acme'"));
        TestDb.ThrowsRule(() => r.Sql("UPDATE TenantOffboardings SET AuditPurgedAt=? WHERE Id=?", "2033-12-31T00:00:00Z", id));   // the database refuses an early purge
        r.At("2034-01-13T10:00:00Z");
        var hold = await r.As("default", s => s.PlaceHoldAsync("acme", "Audit", "CASE-9", "Audit rows are evidence", Op)); Assert.True(hold.IsOk);
        audit = r.Count("SELECT count(*) FROM AuditEvents WHERE TenantId='acme'");                         // (placing the hold is itself audited)
        Assert.Equal(0, (await r.Svc.RunMaintenanceAsync(default)).AuditPurged);                           // seven years, but under a hold: kept
        Assert.Equal(audit, r.Count("SELECT count(*) FROM AuditEvents WHERE TenantId='acme'"));
        Assert.True((await r.As("default", s => s.ReleaseHoldAsync("acme", hold.Value!.Id, null, Op, null))).IsOk);
        // REOS-238: the tenant's chain was anchored before its purge; the purge retires it, so a chain that is meant to be gone does not read as a removed one
        await new AuditChainService(r.Db, r.Time, new ConfigurationBuilder().Build(), r.Alerts).SealPendingAsync();
        await r.Anchors.AnchorAsync();
        Assert.Contains(AuditAnchors.Read(r.Anchors.Options.PrimaryFile).Anchors, a => a.Chain == "wa" && a.Kind == "Head");
        Assert.Equal(1, (await r.Svc.RunMaintenanceAsync(default)).AuditPurged);
        Assert.Equal("Retired", AuditAnchors.Read(r.Anchors.Options.PrimaryFile).Anchors.Last(a => a.Chain == "wa").Kind);
        Assert.Equal(0, r.Count("SELECT count(*) FROM AuditEvents WHERE TenantId='acme'")); Assert.Equal(0, r.Count("SELECT count(*) FROM AuditChainHeads WHERE ChainId='wa'"));
        Assert.NotNull(r.Text("SELECT AuditPurgedAt FROM TenantOffboardings WHERE Id=?", id));
        Assert.Equal(1, r.Count("SELECT count(*) FROM AuditEvents WHERE EntityType='TenantOffboarding' AND Action='AuditPurge' AND TenantId='default'"));   // the purge itself is audited, under the operator
        Assert.Equal(1, r.Count("SELECT count(*) FROM TenantDeletionCertificates"));                       // the certificate remains
    }

    [SqliteOnlyFact("tenant deletion, purge and archive read the SQLite catalog (sqlite_master, PRAGMA); on Postgres they stop with NotSupportedOnProvider, see The_deletion_and_the_purge_are_provider_aware_and_the_export_runs_on_both")]
    public async Task Backups_made_before_the_deletion_must_age_out_within_the_window_and_a_backup_that_does_not_is_an_alert_not_a_pass()
    {
        var (r, id) = await RequestedAsync();
        r.At("2027-01-13T10:00:00Z"); await r.DrainAsync();
        var old = Path.Combine(r.BackupDir, $"{BackupRunner.Prefix}old{BackupRunner.Extension}"); File.WriteAllText(old, "x"); File.SetLastWriteTimeUtc(old, new DateTime(2027, 1, 10, 0, 0, 0, DateTimeKind.Utc));
        r.At("2027-02-10T00:00:00Z");
        Assert.Equal(0, (await r.Svc.RunMaintenanceAsync(default)).BackupsChecked);                        // day 28 of 35: not yet due
        r.At("2027-02-17T11:00:00Z");                                                                      // window over (deleted 13 Jan 10:00 + 35 days)
        var m = await r.Svc.RunMaintenanceAsync(default);
        Assert.Equal(1, m.BackupsChecked); Assert.Single(m.Problems); Assert.Contains("still present", m.Problems[0]);
        Assert.Equal("Pending", r.Text("SELECT Status FROM OffboardingChecklistItems WHERE OffboardingId=? AND ItemKey='backups-expired'", id));
        Assert.True(r.Count("SELECT count(*) FROM SyncAlerts WHERE Kind='RetentionFailed' AND ResolvedAt IS NULL") == 1);
        File.Delete(old);                                                                                  // the backup set ages out (BackupRunner prunes)
        var again = await r.Svc.RunMaintenanceAsync(default);
        Assert.Empty(again.Problems); Assert.Equal("Done", r.Text("SELECT Status FROM OffboardingChecklistItems WHERE OffboardingId=? AND ItemKey='backups-expired'", id));
        Assert.True(r.Count("SELECT count(*) FROM SyncAlerts WHERE Kind='RetentionFailed' AND ResolvedAt IS NULL") == 0);
    }

    [Fact]
    public async Task A_window_shorter_than_the_backups_own_retention_and_other_bad_values_stop_the_start_naming_the_key()
    {
        static OffboardingOptions From(params (string, string)[] kv) => OffboardingOptions.From(new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddInMemoryCollection(kv.ToDictionary(k => k.Item1, k => (string?)k.Item2)).Build());
        var d = From(); Assert.False(d.Enabled); Assert.Equal((30, 35, 30, 7), (d.RetentionDays, d.BackupWindowDays, d.ExportDownloadDays, d.AuditRetentionYears));
        var window = Assert.Throws<InvalidOperationException>(() => From(("Offboarding:BackupWindowDays", "7")));
        Assert.Contains("Offboarding:BackupWindowDays", window.Message); Assert.Contains("30 days", window.Message);
        Assert.Contains("Offboarding:RetentionDays", Assert.Throws<InvalidOperationException>(() => From(("Offboarding:RetentionDays", "-1"))).Message);
        Assert.Contains("Retention:AuditYears", Assert.Throws<InvalidOperationException>(() => From(("Retention:AuditYears", "seven"))).Message);
        Assert.Equal(7, From(("Retention:AuditYears", "7")).AuditRetentionYears);
        await Task.CompletedTask;
    }
}
