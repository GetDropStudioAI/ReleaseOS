using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Reminders;
using ReleaseMgmt.Infrastructure.Services;
using ReleaseMgmt.Tests.Shared;
using static ReleaseMgmt.Infrastructure.Tests.OpsKit;

namespace ReleaseMgmt.Infrastructure.Tests;

/// <summary>
/// REOS-238 (finding DATA-02): each chain head is anchored outside the database with a keyed signature, so rewriting history and sealing it again is detected, on SQLite and Postgres. The tamper cases edit the live
/// database with its append-only rules removed, which is a SQLite file operation; everything else (schedule, signatures, key rotation, replay, failures) runs on both providers.
/// </summary>
public sealed class AuditAnchorTests(TriggerSuiteFixture fx) : IClassFixture<TriggerSuiteFixture>
{
    private sealed class Pushes : IRealtimePublisher
    {
        public List<string> Alerts { get; } = [];
        public Task TrainChangedAsync(string workspaceId, string trainId, int version, CancellationToken ct = default) => Task.CompletedTask;
        public Task NotificationCreatedAsync(string workspaceId, string userId, string notificationId, CancellationToken ct = default) => Task.CompletedTask;
        public Task ForecastChangedAsync(string workspaceId, string trainId, string runId, CancellationToken ct = default) => Task.CompletedTask;
        public Task SyncAlertRaisedAsync(string? workspaceId, string alertId, CancellationToken ct = default) { lock (Alerts) Alerts.Add(alertId); return Task.CompletedTask; }
        public Task DeploymentChangedAsync(string workspaceId, string deploymentId, int version, string? trainId, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class Rig : IDisposable
    {
        public OpsKit K = null!; public string Dir = "", Sink = "", KeyDir = "";
        public Pushes Push = new(); public AuditAnchorKeys Keys = null!; public AuditAnchorService Anchors = null!; public AuditChainService Chain = null!; public SyncAlertWriter Alerts = null!;
        public string Primary => Path.Combine(Dir, AuditAnchorOptions.FileName);
        public string SinkFile => Path.Combine(Sink, AuditAnchorOptions.FileName);
        public void Dispose() { try { Directory.Delete(Path.GetDirectoryName(Dir)!, true); } catch (IOException) { } }

        /// <summary>A service over the same files with its own options (a different sink, a directory that cannot be written).</summary>
        public AuditAnchorService Service(AuditAnchorOptions o, AuditAnchorKeys? keys = null) => new(K.Db, K.Time, o, keys ?? Keys, Alerts, NullLogger<AuditAnchorService>.Instance);
    }

    private Rig NewRig(bool sink = true, IDictionary<string, string?>? cfg = null)
    {
        var k = new OpsKit(fx, cfg);
        var root = Path.Combine(Path.GetTempPath(), "anchors-" + Guid.NewGuid().ToString("N"));
        var r = new Rig { K = k, Dir = Path.Combine(root, "backups", "audit-anchors"), Sink = Path.Combine(root, "locked"), KeyDir = Path.Combine(root, "secrets", "audit-anchor") };
        r.Alerts = new SyncAlertWriter(k.Db, k.Time, NullLogger<SyncAlertWriter>.Instance, null, r.Push);
        r.Keys = new AuditAnchorKeys(new EphemeralDataProtectionProvider(), r.KeyDir, k.Time);
        var o = new AuditAnchorOptions(true, r.Dir, sink ? r.Sink : null, TimeSpan.FromMinutes(15), 0);
        r.Anchors = r.Service(o);
        r.Chain = new AuditChainService(k.Db, k.Time, k.Config, r.Alerts, r.Anchors);
        return r;
    }

    private static void Event(OpsKit k, string action, string? workspace = "default") =>
        k.Sql("INSERT INTO AuditEvents(OccurredAt,ActorUserId,ReleaseTrainId,EntityType,EntityId,Action,AfterJson,WorkspaceId) VALUES(?,?,?,'Probe','p1',?,?,?)", Iso(T0), workspace is null ? null : "rte", workspace == "default" ? "t1" : null, action, $"{{\"who\":\"{action}\"}}", workspace);

    private static async Task Seed(Rig r, int n = 4, string? workspace = "default")
    {
        for (var i = 1; i <= n; i++) Event(r.K, $"A{i}", workspace);
        await r.Chain.SealPendingAsync();
    }

    private static List<AuditAnchor> Lines(string path) => AuditAnchors.Read(path).Anchors;

    private static void Rewrite(string path, IEnumerable<AuditAnchor> anchors) => File.WriteAllText(path, string.Concat(anchors.Select(a => AuditAnchors.Line(a) + "\n")));

    private static void DropRules(OpsKit k) => k.Sql("DROP TRIGGER trg_Audit_NoUpdate; DROP TRIGGER trg_Audit_NoDelete;");

    /// <summary>What a database administrator with the file and the algorithm does: change a row, then recompute every hash after it and the stored head.</summary>
    private static void RewriteAndReseal(OpsKit k, string workspace, string action, string newAfter)
    {
        DropRules(k);
        k.Sql("UPDATE AuditEvents SET AfterJson=? WHERE Action=? AND WorkspaceId=?", newAfter, action, workspace);
        var prev = AuditChain.Genesis; long lastId = 0;
        foreach (var r in k.Query("SELECT Id,OccurredAt,ActorUserId,ReleaseTrainId,EntityType,EntityId,Action,BeforeJson,AfterJson,WorkspaceId FROM AuditEvents WHERE WorkspaceId=? ORDER BY Id", workspace))
        {
            var h = AuditChain.Hash(prev, AuditChain.Canonical(Convert.ToInt64(r[0]), (string)r[1]!, (string?)r[2], (string?)r[3], (string)r[4]!, (string)r[5]!, (string)r[6]!, (string?)r[7], (string?)r[8], (string?)r[9]));
            k.Sql("UPDATE AuditEvents SET PrevHash=?, Hash=? WHERE Id=?", prev, h, Convert.ToInt64(r[0]));
            prev = h; lastId = Convert.ToInt64(r[0]);
        }
        k.Sql("UPDATE AuditChainHeads SET LastId=?, LastHash=? WHERE ChainId=?", lastId, prev, workspace);
    }

    [Fact]
    public async Task Heads_are_anchored_on_schedule_signed_and_only_when_the_head_moves()
    {
        using var r = NewRig();
        await Seed(r);
        Assert.Null(Assert.IsType<AnchorRun>(await r.Anchors.AnchorIfDueAsync()).Failure);
        var first = Lines(r.Primary).Single();
        Assert.Equal(("default", 1L, "Head"), (first.Chain, first.Seq, first.Kind));
        Assert.Equal(k_head(r, "default"), (first.HeadId, first.HeadHash));
        Assert.Equal(AuditChain.Genesis, first.PrevMac);
        Assert.Equal(Lines(r.Primary).Select(a => a.Mac), Lines(r.SinkFile).Select(a => a.Mac));   // the second copy has the same line

        Assert.Null(await r.Anchors.AnchorIfDueAsync());   // not due yet
        r.K.Time.Advance(TimeSpan.FromMinutes(16));
        Assert.Equal(0, (await r.Anchors.AnchorIfDueAsync())!.Written);   // due, but the head has not moved: nothing new to say
        Event(r.K, "A5"); await r.Chain.SealPendingAsync();
        Assert.Null(await r.Anchors.AnchorIfDueAsync());   // moved, but this pass is not due for another 15 minutes
        r.K.Time.Advance(TimeSpan.FromMinutes(16));
        Assert.Equal(1, (await r.Anchors.AnchorIfDueAsync())!.Written);
        var all = Lines(r.Primary);
        Assert.Equal((2L, first.Mac), (all[1].Seq, all[1].PrevMac));   // each anchor carries the signature of the one before it
        Assert.Null(AuditAnchors.Validate(all, r.Keys.Find));

        var v = await r.Chain.VerifyAsync("default");
        Assert.Equal(("Verified", "Verified"), (v.Status, v.Anchor!.Status));
        Assert.Equal(2, v.Anchor.Count);
    }

    private static (long, string) k_head(Rig r, string chain) { var h = r.K.Query("SELECT LastId,LastHash FROM AuditChainHeads WHERE ChainId=?", chain).Single(); return (Convert.ToInt64(h[0]), (string)h[1]!); }

    [Fact]
    public async Task A_chain_with_no_anchor_yet_is_not_a_failure_and_switching_anchors_off_says_so()
    {
        using var r = NewRig();
        await Seed(r);
        var v = await r.Chain.VerifyAsync("default");
        Assert.Equal(("Verified", "NotAnchored"), (v.Status, v.Anchor!.Status));
        var off = new AuditAnchorService(r.K.Db, r.K.Time, new AuditAnchorOptions(false, r.Dir, null, TimeSpan.FromMinutes(15), 0), r.Keys);
        using var c = TestDb.Open(r.K.Path);
        Assert.Equal("NotConfigured", (await off.CheckChainAsync(c, "default")).Status);
        Assert.Equal(0, (await off.AnchorAsync()).Written);
        Assert.False(File.Exists(r.Primary));
    }

    [SqliteOnlyFact("edits the live SQLite file with its append-only rules removed")]
    public async Task A_sealed_row_rewritten_and_the_chain_sealed_again_verifies_alone_but_fails_against_the_anchor()
    {
        using var r = NewRig();
        await Seed(r);
        await r.Anchors.AnchorAsync();
        RewriteAndReseal(r.K, "default", "A2", "{\"who\":\"someone else\"}");

        var alone = (await AuditChainService.VerifyFileAsync(r.K.Path)).Single(c => c.ChainId == "default");
        Assert.Equal("Verified", alone.Status);   // this is DATA-02: nothing in the database gives the rewrite away
        var v = await r.Chain.VerifyAsync("default");
        Assert.Equal("Failed", v.Status);
        Assert.Contains("rewritten and the chain sealed again", v.Anchor!.Detail);
        Assert.StartsWith("Anchor check", v.FirstBad!.Reason);
        Assert.True(r.K.Count("SELECT count(*) FROM SyncAlerts WHERE SourceSystem='Audit' AND Kind='IntegrityFailed' AND IsResolved=0") >= 1);   // the alert is raised
        Assert.NotEmpty(r.Push.Alerts);   // and pushed live
        // the audit screen's endpoint view says the same, whatever the stored hourly result was
        using var scope = ReleaseMgmt.Domain.Common.WorkspaceScope.Enter("default");   // the endpoint reads the signed-in workspace's chain
        Assert.Equal("Failed", (await r.Chain.IntegrityAsync(recheck: false, maxAge: null)).Status);
    }

    [SqliteOnlyFact("edits the live SQLite file with its append-only rules removed")]
    public async Task Rows_cut_from_the_end_with_the_head_moved_back_and_a_whole_chain_removed_are_reported()
    {
        using var r = NewRig();
        r.K.Sql($"INSERT INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES('w2','EU','eu','{Iso(T0)}')");
        await Seed(r, 5); await Seed(r, 3, "w2");
        await r.Anchors.AnchorAsync();
        DropRules(r.K);
        // the newest two rows of 'default' removed, the head set to the new last row: the chain is whole in itself
        r.K.Sql("DELETE FROM AuditEvents WHERE WorkspaceId='default' AND Action IN ('A4','A5')");
        var h = r.K.Query("SELECT Id,Hash FROM AuditEvents WHERE WorkspaceId='default' AND Action='A3'").Single();
        r.K.Sql("UPDATE AuditChainHeads SET LastId=?, LastHash=? WHERE ChainId='default'", Convert.ToInt64(h[0]), (string)h[1]!);
        Assert.Equal("Verified", (await AuditChainService.VerifyFileAsync(r.K.Path)).Single(c => c.ChainId == "default").Status);
        var tail = await r.Chain.VerifyAsync("default");
        Assert.Equal("Failed", tail.Status);
        Assert.Contains("missing from the chain", tail.Anchor!.Detail);

        // a whole chain deleted together with its head row: nothing is left in the database to verify
        r.K.Sql("DELETE FROM AuditEvents WHERE WorkspaceId='w2'; DELETE FROM AuditChainHeads WHERE ChainId='w2'");
        var all = await r.Chain.VerifyAllAsync();
        var gone = all.Single(c => c.ChainId == "w2");
        Assert.Equal("Failed", gone.Status);
        Assert.Contains("whole chain was removed", gone.Anchor!.Detail);
        Assert.NotEmpty(r.Push.Alerts);
    }

    [Fact]
    public async Task An_anchor_signed_with_another_key_a_replaced_log_and_a_replayed_line_are_all_refused()
    {
        using var r = NewRig(sink: false);
        await Seed(r);
        await r.Anchors.AnchorAsync();
        Event(r.K, "A5"); await r.Chain.SealPendingAsync();
        r.K.Time.Advance(TimeSpan.FromMinutes(16));
        await r.Anchors.AnchorAsync();
        var good = Lines(r.Primary);
        Assert.Equal(2, good.Count);
        using var c = TestDb.Open(r.K.Path);
        async Task<AnchorCheck> Check() => await r.Anchors.CheckChainAsync(c, "default");

        // a forged third anchor, chained correctly but signed with a key this host does not have (re-sealing with a wrong key)
        var wrong = RandomKey();
        var (id, hash) = k_head(r, "default");
        var forged = AuditAnchors.Sign(wrong, new AuditAnchor(1, "default", 3, "Head", id, hash, 6, Iso(T0), good[1].Mac, "", ""));
        Rewrite(r.Primary, [.. good, forged]);
        var check = await Check();
        Assert.Equal("Failed", check.Status);
        Assert.Contains("does not have", check.Detail);

        // the same line with the host's kid but a MAC made with the wrong key
        Rewrite(r.Primary, [.. good, forged with { Kid = good[1].Kid }]);
        Assert.Contains("valid signature", (await Check()).Detail);

        // the whole log replaced by one an attacker signed with their own key over the rewritten history
        var mine = AuditAnchors.Sign(wrong, new AuditAnchor(1, "default", 1, "Head", id, hash, 6, Iso(T0), AuditChain.Genesis, "", ""));
        Rewrite(r.Primary, [mine]);
        Assert.Contains("does not have", (await Check()).Detail);

        // an old anchor replayed at the end, and one removed from the middle
        Rewrite(r.Primary, [.. good, good[0]]);
        Assert.Contains("replayed", (await Check()).Detail);
        Rewrite(r.Primary, [good[1]]);
        Assert.Equal("Failed", (await Check()).Status);
        Rewrite(r.Primary, good);
        Assert.Equal("Verified", (await Check()).Status);   // and the real log is fine
    }

    private static byte[] RandomKey() => System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);

    [Fact]
    public async Task A_log_cut_back_to_an_older_copy_is_caught_by_the_second_copy_and_a_rolled_back_database_by_the_anchors()
    {
        using var r = NewRig();
        await Seed(r);
        await r.Anchors.AnchorAsync();
        Event(r.K, "A5"); await r.Chain.SealPendingAsync();
        r.K.Time.Advance(TimeSpan.FromMinutes(16));
        await r.Anchors.AnchorAsync();
        Assert.Equal(2, Lines(r.SinkFile).Count);
        Rewrite(r.Primary, Lines(r.Primary).Take(1));   // the primary replaced by an older copy of itself
        using var c = TestDb.Open(r.K.Path);
        var cut = await r.Anchors.CheckChainAsync(c, "default");
        Assert.Equal("Failed", cut.Status);
        Assert.Contains("cut short", cut.Detail);
        // the writer does not paper over it: it does not anchor a chain whose anchors do not check
        var run = await r.Anchors.AnchorAsync();
        Assert.Equal(0, run.Written);
        Assert.Single(Lines(r.Primary));
    }

    [Fact]
    public async Task The_key_is_kept_outside_the_database_and_rotation_keeps_old_anchors_valid()
    {
        using var r = NewRig();
        await Seed(r);
        await r.Anchors.AnchorAsync();
        var k1 = r.Keys.Active();
        var kid1 = AuditAnchors.KeyId(k1);
        Assert.DoesNotContain(Convert.ToBase64String(k1), File.ReadAllText(Path.Combine(r.KeyDir, "keys.json")));   // protected, not stored in the clear
        Assert.Equal(0, r.K.Count("SELECT count(*) FROM AuditEvents WHERE AfterJson LIKE ?", "%" + Convert.ToBase64String(k1) + "%"));

        var kid2 = r.Anchors.RotateKey();
        Assert.NotEqual(kid1, kid2);
        Assert.Equal(kid2, AuditAnchors.KeyId(r.Keys.Active()));
        Event(r.K, "A5"); await r.Chain.SealPendingAsync();
        r.K.Time.Advance(TimeSpan.FromMinutes(16));
        await r.Anchors.AnchorAsync();
        Assert.Equal([kid1, kid2], Lines(r.Primary).Select(a => a.Kid).ToArray());
        var v = await r.Chain.VerifyAsync("default");
        Assert.Equal(("Verified", "Verified"), (v.Status, v.Anchor!.Status));   // anchors from before the rotation still verify

        // a scheduled rotation: the key is renewed once it is older than Audit:Anchor:KeyRotationDays
        var o = r.Anchors.Options with { KeyRotationDays = 30 };
        var scheduled = r.Service(o);
        r.K.Time.Advance(TimeSpan.FromDays(31));
        Event(r.K, "A6"); await r.Chain.SealPendingAsync();
        await scheduled.AnchorAsync();
        Assert.Equal(3, new[] { kid1, kid2 }.Concat(Lines(r.Primary).Select(a => a.Kid)).Distinct().Count());
        Assert.Equal("Verified", (await r.Chain.VerifyAsync("default")).Anchor!.Status);

        // a host whose key ring cannot open the key reports a finding rather than crashing
        var other = new AuditAnchorKeys(new EphemeralDataProtectionProvider(), r.KeyDir, r.K.Time);
        using var c = TestDb.Open(r.K.Path);
        var blind = await r.Service(r.Anchors.Options, other).CheckChainAsync(c, "default");
        Assert.Equal("Failed", blind.Status);
        Assert.Contains("cannot be read", blind.Detail);
    }

    [Fact]
    public async Task A_failure_to_write_is_an_alert_and_a_live_push_and_a_good_pass_resolves_it()
    {
        using var r = NewRig();
        await Seed(r);
        var blocker = Path.Combine(Path.GetDirectoryName(r.Dir)!, "not-a-folder");
        Directory.CreateDirectory(Path.GetDirectoryName(blocker)!);
        File.WriteAllText(blocker, "x");   // a file where the folder should be: the directory cannot be made
        var broken = r.Service(new AuditAnchorOptions(true, Path.Combine(blocker, "anchors"), null, TimeSpan.FromMinutes(15), 0));
        var run = (await broken.AnchorIfDueAsync())!;
        Assert.NotNull(run.Failure);
        Assert.Equal(0, run.Written);
        Assert.Equal(1, r.K.Count("SELECT count(*) FROM SyncAlerts WHERE SourceSystem='Audit' AND Kind='IntegrityFailed' AND IsResolved=0"));
        Assert.Contains("could not be anchored", r.K.Text("SELECT ErrorMessage FROM SyncAlerts WHERE SourceSystem='Audit' AND IsResolved=0"));
        Assert.Single(r.Push.Alerts);
        // the loop looks again after a minute, not after the whole interval
        var later = await broken.AnchorIfDueAsync();
        Assert.Null(later);
        r.K.Time.Advance(TimeSpan.FromSeconds(61));
        Assert.NotNull((await broken.AnchorIfDueAsync())!.Failure);

        Assert.Equal(1, (await r.Anchors.AnchorAsync()).Written);
        Assert.Equal(0, r.K.Count("SELECT count(*) FROM SyncAlerts WHERE SourceSystem='Audit' AND Kind='IntegrityFailed' AND IsResolved=0"));
    }

    [Fact]
    public async Task A_sink_that_was_away_catches_up_and_a_sink_that_cannot_be_written_is_an_alert()
    {
        using var r = NewRig(sink: false);
        await Seed(r);
        await r.Anchors.AnchorAsync();
        Event(r.K, "A5"); await r.Chain.SealPendingAsync();
        r.K.Time.Advance(TimeSpan.FromMinutes(16));
        await r.Anchors.AnchorAsync();
        Assert.False(Directory.Exists(r.Sink));
        var withSink = r.Service(r.Anchors.Options with { SinkDirectory = r.Sink });
        await withSink.AnchorAsync();   // nothing new to anchor, but the second copy is brought up to date
        Assert.Equal(Lines(r.Primary).Select(a => a.Mac), Lines(r.SinkFile).Select(a => a.Mac));
        using var c = TestDb.Open(r.K.Path);
        Assert.Equal("Verified", (await withSink.CheckChainAsync(c, "default")).Status);

        var blocker = Path.Combine(Path.GetDirectoryName(r.Dir)!, "sink-blocker");
        Directory.CreateDirectory(Path.GetDirectoryName(blocker)!);
        File.WriteAllText(blocker, "x");
        var badSink = r.Service(r.Anchors.Options with { SinkDirectory = Path.Combine(blocker, "x") });
        Assert.NotNull((await badSink.AnchorAsync()).Failure);
        Assert.Equal(1, r.K.Count("SELECT count(*) FROM SyncAlerts WHERE SourceSystem='Audit' AND Kind='IntegrityFailed' AND IsResolved=0"));
    }

    [SqliteOnlyFact("edits the live SQLite file with its append-only rules removed")]
    public async Task A_chain_that_does_not_verify_is_never_anchored()
    {
        using var r = NewRig();
        await Seed(r);
        await r.Anchors.AnchorAsync();
        Event(r.K, "A5"); await r.Chain.SealPendingAsync();
        DropRules(r.K);
        r.K.Sql("UPDATE AuditEvents SET AfterJson='{\"who\":\"forged\"}' WHERE Action='A1' AND WorkspaceId='default'");   // altered, hash not recomputed
        r.K.Time.Advance(TimeSpan.FromMinutes(16));
        var run = await r.Anchors.AnchorAsync();
        Assert.Equal(0, run.Written);
        Assert.Contains("default", Assert.Single(run.NotAnchored));
        Assert.Single(Lines(r.Primary));   // the tampered head was not signed
        Assert.Contains("Not anchored", r.K.Text("SELECT ErrorMessage FROM SyncAlerts WHERE SourceSystem='Audit' AND IsResolved=0 ORDER BY LastOccurredAt DESC"));
    }

    [SqliteOnlyFact("removes a chain from the live SQLite file the way the offboarding purge does")]
    public async Task A_purged_workspace_chain_is_retired_by_a_signed_record_and_the_host_chain_is_not_touched()
    {
        using var r = NewRig();
        r.K.Sql($"INSERT INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES('w2','EU','eu','{Iso(T0)}')");
        await Seed(r, 3); await Seed(r, 3, "w2"); await Seed(r, 2, null);
        await r.Anchors.AnchorAsync();
        Assert.Equal(3, Lines(r.Primary).Count);
        await r.Anchors.RetireChainsAsync(["w2", "*"]);   // the host chain is never retired by a tenant purge (REOS-239)
        Assert.Equal(["Head", "Head", "Head", "Retired"], Lines(r.Primary).Select(a => a.Kind).ToArray());
        Assert.DoesNotContain(Lines(r.Primary).Where(a => a.Kind == "Retired"), a => a.Chain == "*");
        DropRules(r.K);
        r.K.Sql("DELETE FROM AuditEvents WHERE WorkspaceId='w2'; DELETE FROM AuditChainHeads WHERE ChainId='w2'");
        var all = (await r.Chain.VerifyAllAsync()).ToDictionary(c => c.ChainId);
        Assert.All(all.Values, c => Assert.Equal("Verified", c.Status));
        Assert.Contains("retired", all["w2"].Anchor!.Detail);
        // a chain that came back after being retired is a finding
        Event(r.K, "Back", "w2");
        Assert.Equal("Failed", (await r.Chain.VerifyAsync("w2")).Status);
    }

    [SqliteOnlyFact("copies the database file with SQLite's online backup")]
    public async Task The_offline_verifiers_accept_an_anchors_file_and_the_python_tool_agrees()
    {
        using var r = NewRig();
        await Seed(r);
        await r.Anchors.AnchorAsync();
        var copy = r.K.Path + ".copy";
        using (var src = new SqliteConnection($"Data Source={r.K.Path};Pooling=False")) { src.Open(); using var dst = new SqliteConnection($"Data Source={copy};Pooling=False"); dst.Open(); src.BackupDatabase(dst); }
        SqliteConnection.ClearAllPools();
        var keyFile = Path.Combine(Path.GetDirectoryName(r.Dir)!, "anchor.keys");
        File.WriteAllText(keyFile, Convert.ToHexStringLower(r.Keys.Active()) + "\n");

        Assert.All(await AuditChainService.VerifyFileAsync(copy, default, r.Primary, r.Keys.Find), c => Assert.Equal("Verified", c.Status));
        var python = PythonExe();
        var script = Path.Combine(RepoRoot(), "tools", "verify_audit_chain.py");
        if (python is not null)
        {
            var good = Run(python, script, copy, "--anchors", r.Primary, "--key-file", keyFile);
            Assert.Equal(0, good.Exit);
            Assert.Contains("default: anchors verified (1 anchors, signatures checked)", good.Output);
            Assert.Equal(0, Run(python, script, copy, "--anchors", r.Primary, "--anchors", r.SinkFile).Exit);   // two copies that agree; no key: structure and rows only
        }

        // the copy is rewritten and re-sealed: the chain alone is fine, the anchors are not, in both tools
        Rewrite(r.Primary, Lines(r.Primary));
        using (var c = new SqliteConnection($"Data Source={copy};Pooling=False"))
        {
            c.Open();
            foreach (var sql in new[] { "DROP TRIGGER trg_Audit_NoUpdate", "DROP TRIGGER trg_Audit_NoDelete" }) { using var cmd = c.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery(); }
        }
        RewriteCopy(copy);
        Assert.Equal("Verified", (await AuditChainService.VerifyFileAsync(copy)).Single(c => c.ChainId == "default").Status);
        var bad = (await AuditChainService.VerifyFileAsync(copy, default, r.Primary, r.Keys.Find)).Single(c => c.ChainId == "default");
        Assert.Equal("Failed", bad.Status);
        if (python is not null)
        {
            var py = Run(python, script, copy, "--anchors", r.Primary, "--key-file", keyFile);
            Assert.Equal(1, py.Exit);
            Assert.Contains("default: ANCHORS FAILED: row", py.Output);
            Assert.Contains("rewritten and the chain sealed again", py.Output);
            // a forged line in the anchors file is noticed with the key and not without it
            var forged = Lines(r.Primary)[0] with { Mac = new string('0', 64) };
            var tampered = Path.Combine(Path.GetDirectoryName(r.Dir)!, "tampered.jsonl"); Rewrite(tampered, [forged]);
            Assert.Contains("valid signature", Run(python, script, copy, "--anchors", tampered, "--key-file", keyFile).Output);
        }
    }

    /// <summary>Rewrites the second row of the copy and recomputes the chain, as <see cref="RewriteAndReseal"/> does on the live file.</summary>
    private static void RewriteCopy(string path)
    {
        using var c = new SqliteConnection($"Data Source={path};Pooling=False");
        c.Open();
        void Exec(string sql, params object[] p) { using var cmd = c.CreateCommand(); cmd.CommandText = sql; for (var i = 0; i < p.Length; i++) cmd.Parameters.AddWithValue("$" + i, p[i]); cmd.ExecuteNonQuery(); }
        Exec("UPDATE AuditEvents SET AfterJson='{\"who\":\"x\"}' WHERE Action='A2'");
        var prev = AuditChain.Genesis; long last = 0;
        var rows = new List<(long, string, string?, string?, string, string, string, string?, string?, string?)>();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT Id,OccurredAt,ActorUserId,ReleaseTrainId,EntityType,EntityId,Action,BeforeJson,AfterJson,WorkspaceId FROM AuditEvents WHERE WorkspaceId='default' ORDER BY Id";
            using var rd = cmd.ExecuteReader();
            while (rd.Read()) rows.Add((rd.GetInt64(0), rd.GetString(1), rd.IsDBNull(2) ? null : rd.GetString(2), rd.IsDBNull(3) ? null : rd.GetString(3), rd.GetString(4), rd.GetString(5), rd.GetString(6), rd.IsDBNull(7) ? null : rd.GetString(7), rd.IsDBNull(8) ? null : rd.GetString(8), rd.IsDBNull(9) ? null : rd.GetString(9)));
        }
        foreach (var x in rows)
        {
            var h = AuditChain.Hash(prev, AuditChain.Canonical(x.Item1, x.Item2, x.Item3, x.Item4, x.Item5, x.Item6, x.Item7, x.Item8, x.Item9, x.Item10));
            Exec("UPDATE AuditEvents SET PrevHash=$0, Hash=$1 WHERE Id=$2", prev, h, x.Item1);
            prev = h; last = x.Item1;
        }
        Exec("UPDATE AuditChainHeads SET LastId=$0, LastHash=$1 WHERE ChainId='default'", last, prev);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "db", "schema.sql"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repository root not found");
    }

    private static string? PythonExe()
    {
        foreach (var name in new[] { "python3", "python" })
        {
            try { using var p = Process.Start(new ProcessStartInfo(name, "--version") { RedirectStandardOutput = true, RedirectStandardError = true }); p!.WaitForExit(10_000); if (p.ExitCode == 0) return name; }
            catch (System.ComponentModel.Win32Exception) { /* not on the path */ }
        }
        return null;
    }

    private static (int Exit, string Output) Run(string python, string script, params string[] args)
    {
        var psi = new ProcessStartInfo(python) { RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add("-I"); psi.ArgumentList.Add(script);
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit(30_000);
        return (p.ExitCode, output);
    }
}
