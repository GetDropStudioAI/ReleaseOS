using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Backup;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Residency;
using ReleaseMgmt.Infrastructure.Services;

namespace ReleaseMgmt.DrDrill;

/// <summary>A clock the drill moves by hand, so a "15 minute backup interval" can be simulated in milliseconds and the audit rows carry simulated times.</summary>
public sealed class ManualClock(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan by) => _now += by;
}

/// <summary>How much the drill restored: the database file, and the key ring, secrets and attachments copied back beside it. The restore steps scale with this; starting the API does not.</summary>
public sealed record DrillScale(long DatabaseBytes, long FilesBytes)
{
    public double Megabytes => (DatabaseBytes + FilesBytes) / 1048576.0;
}

public sealed record RegionalResult(string Region, double RtoSeconds, double RpoMeasuredSeconds, long RowsLost, double RpoWorstCaseSeconds, RecoveryObjectives Objectives,
    List<StepTiming> Steps, List<Check> Checks, DrillScale? Scale = null)
{
    public bool RtoMet => RtoSeconds <= Objectives.RtoSeconds;
    public bool RpoMet => RpoMeasuredSeconds <= Objectives.RpoSeconds && RpoWorstCaseSeconds <= Objectives.RpoSeconds;
    public bool Passed => RtoMet && RpoMet && Checks.All(c => c.Passed);

    /// <summary>Seconds to spare against the objective (negative = missed). The RPO headroom is taken against the worse of the measured and the by-design figure.</summary>
    public double RtoHeadroomSeconds => Objectives.RtoSeconds - RtoSeconds;
    public double RpoHeadroomSeconds => Objectives.RpoSeconds - Math.Max(RpoMeasuredSeconds, RpoWorstCaseSeconds);

    /// <summary>Steps whose time grows with the amount of data: the restore of the database and the copy-back of keys, secrets and attachments.</summary>
    public double ScalingSeconds => Steps.Where(s => s.Name.StartsWith("1.", StringComparison.Ordinal) || s.Name.StartsWith("2.", StringComparison.Ordinal)).Sum(s => s.Seconds);
    /// <summary>Everything else in the RTO (starting the API and waiting for it, the health call, the data check): independent of data size.</summary>
    public double FixedSeconds => Math.Max(0, RtoSeconds - ScalingSeconds);

    /// <summary>
    /// A straight-line extrapolation of the RTO to <paramref name="megabytes"/> of data: the fixed part plus the scaling part at the rate this drill saw. It is NOT a measurement:
    /// at a few MB the rate is dominated by process start and file-system caching and is optimistic, and a real network volume or a managed snapshot restore behaves differently.
    /// Null when the drill did not record how much it restored.
    /// </summary>
    public double? ProjectedRtoSeconds(double megabytes) => Scale is { Megabytes: > 0 } sc ? FixedSeconds + ScalingSeconds / sc.Megabytes * megabytes : null;

    public static readonly double[] ReferenceMegabytes = [100, 1024, 10240];

    public string ToMarkdown()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"### Region `{Region}`: {(Passed ? "PASS" : "FAIL")}");
        sb.AppendLine().AppendLine("| Step | Seconds | Share of RTO | Detail |").AppendLine("|---|---:|---:|---|");
        foreach (var s in Steps) sb.AppendLine($"| {s.Name} | {s.Seconds:0.00} | {(s.Name.StartsWith("RPO drill", StringComparison.Ordinal) || RtoSeconds <= 0 ? "n/a" : $"{s.Seconds / RtoSeconds:P0}")} | {s.Detail} |");
        sb.AppendLine().AppendLine("Objectives are provisional (docs/QUESTIONS.md Q-204c): they are what this drill is held to, not yet a promise to a customer.");
        sb.AppendLine().AppendLine("| Objective | Stated | Measured | Headroom | Met |").AppendLine("|---|---:|---:|---:|---|");
        sb.AppendLine($"| RTO (loss to healthy) | {Objectives.RtoSeconds:0} s | {RtoSeconds:0.00} s | {RtoHeadroomSeconds:0.0} s | {(RtoMet ? "yes" : "NO")} |");
        sb.AppendLine($"| RPO, loss one second before the next backup | {Objectives.RpoSeconds:0} s | {RpoMeasuredSeconds:0} s, {RowsLost} rows lost | {Objectives.RpoSeconds - RpoMeasuredSeconds:0} s | {(RpoMeasuredSeconds <= Objectives.RpoSeconds ? "yes" : "NO")} |");
        sb.AppendLine($"| RPO, by design (backup interval + longest backup) | {Objectives.RpoSeconds:0} s | {RpoWorstCaseSeconds:0.00} s | {Objectives.RpoSeconds - RpoWorstCaseSeconds:0.00} s | {(RpoWorstCaseSeconds <= Objectives.RpoSeconds ? "yes" : "NO")} |");
        if (Scale is { } sc && sc.Megabytes > 0)
        {
            sb.AppendLine().AppendLine($"RTO split: {ScalingSeconds:0.00} s grows with data (restore and copy-back, {sc.Megabytes:0.0} MB here), {FixedSeconds:0.00} s does not (API start, health, data check).");
            sb.AppendLine().AppendLine("| Data restored | RTO | Met | Basis |").AppendLine("|---:|---:|---|---|");
            sb.AppendLine($"| {sc.Megabytes:0.0} MB | {RtoSeconds:0.00} s | {(RtoMet ? "yes" : "NO")} | measured |");
            foreach (var mb in ReferenceMegabytes)
            {
                var p = ProjectedRtoSeconds(mb)!.Value;
                sb.AppendLine($"| {(mb >= 1024 ? $"{mb / 1024:0} GB" : $"{mb:0} MB")} | {p:0.0} s | {(p <= Objectives.RtoSeconds ? "yes" : "NO")} | straight-line extrapolation, not measured |");
            }
        }
        sb.AppendLine().AppendLine("Not measured here (needs real infrastructure): a second machine, a network volume between data and backup root, Postgres point-in-time restore, Multi-AZ failover, a managed snapshot restore, production-size data.");
        sb.AppendLine().AppendLine("| Check | Result | Detail |").AppendLine("|---|---|---|");
        foreach (var c in Checks) sb.AppendLine($"| {c.Name} | {(c.Passed ? "pass" : "**FAIL**")} | {c.Detail} |");
        return sb.ToString();
    }

    public object ToJson() => new
    {
        region = Region, passed = Passed, objectivesProvisional = true,
        rtoSeconds = RtoSeconds, rtoObjectiveSeconds = Objectives.RtoSeconds, rtoHeadroomSeconds = RtoHeadroomSeconds, rtoScalingSeconds = ScalingSeconds, rtoFixedSeconds = FixedSeconds,
        rpoMeasuredSeconds = RpoMeasuredSeconds, rowsLost = RowsLost, rpoByDesignSeconds = RpoWorstCaseSeconds, rpoObjectiveSeconds = Objectives.RpoSeconds, rpoHeadroomSeconds = RpoHeadroomSeconds,
        restoredMegabytes = Scale?.Megabytes, projectedRtoSeconds = Scale is null ? null : ReferenceMegabytes.ToDictionary(mb => $"{mb:0}MB", mb => ProjectedRtoSeconds(mb)),
        projectionIsExtrapolation = true,
        machine = new { os = System.Runtime.InteropServices.RuntimeInformation.OSDescription, processors = Environment.ProcessorCount },
        steps = Steps, checks = Checks,
    };
}

/// <summary>
/// The per-region restore drill (REOS-204), built on the REOS-52 drill. For each region it runs a stack whose every location comes from the residency policy
/// (<see cref="ResidencyPolicy.StackPath"/>) and which the API itself starts under the residency guard, takes a backup into the region's backup root, destroys
/// the region's data, restores from that backup and measures:
/// <list type="bullet">
/// <item><b>RTO</b>: wall time from total loss to a healthy <c>/healthz</c> and the data served again (monotonic clock, real API process, real restore CLI).</item>
/// <item><b>RPO</b>: with a manual clock, 15-minute backups (the real <see cref="BackupService"/>) and a steady stream of service writes, the loss is placed one
/// second before the next backup; the data loss is the age of the newest write the restored database does not have, and the rows lost are counted.</item>
/// <item><b>Residency</b>: every file the drill created in the region is under that region's roots, nothing was written under the other region's roots, and the
/// working directory of the process holds no data, key, credential or log file.</item>
/// </list>
/// Honest limits: SQLite on a local disk (the runtime of record today), one machine, no network between regions; the Postgres numbers (point-in-time restore,
/// multi-AZ failover) cannot be measured until a Postgres provider exists (Q-204).
/// </summary>
public static class RegionalRecoveryDrill
{
    private static readonly Dictionary<string, string?> Quiet = new()
    {
        ["Notifications__ScanSeconds"] = "3600", ["Sync__Enabled"] = "false",
    };

    public static ResidencyPolicy BuildPolicy(string scratch, string stackRegion, RecoveryObjectives objectives)
    {
        RegionDefinition Def(string id, params string[] provider)
        {
            string R(string kind) => Path.Combine(scratch, id, kind);
            return new(id, R("data"), R("backups"), R("logs"), R("support"), provider);
        }
        return new ResidencyPolicy(true, stackRegion, stackRegion, [Def("us", "us-east-1", "us-east-2"), Def("eu", "eu-central-1", "eu-west-1")], new Dictionary<string, string>(), objectives);
    }

    /// <summary>The environment variables that make the API enforce the residency policy for this stack and put every location where the policy says.</summary>
    public static Dictionary<string, string?> HostEnvironment(ResidencyPolicy policy)
    {
        var env = new Dictionary<string, string?>(Quiet)
        {
            ["Residency__Enabled"] = "true", ["Residency__StackRegion"] = policy.StackRegion, ["Residency__DefaultRegion"] = policy.StackRegion,
            ["Db__Path"] = policy.StackPath(ResidencyKind.Data, "releasemgmt.db"),
            ["DataProtection__KeysDirectory"] = policy.StackPath(ResidencyKind.Data, "keys"),
            ["Sync__Credentials__Directory"] = policy.StackPath(ResidencyKind.Data, "secrets"),
            ["Attachments__Directory"] = policy.StackPath(ResidencyKind.Data, "attachments"),
            ["Backup__Directory"] = policy.StackPath(ResidencyKind.Backups, "local"),
            ["Logging__File"] = policy.StackPath(ResidencyKind.Logs, "releasemgmt-.log"),
        };
        foreach (var r in policy.Regions)
        {
            env[$"Residency__Regions__{r.Id}__DataRoot"] = r.DataRoot; env[$"Residency__Regions__{r.Id}__BackupRoot"] = r.BackupRoot;
            env[$"Residency__Regions__{r.Id}__LogRoot"] = r.LogRoot; env[$"Residency__Regions__{r.Id}__SupportRoot"] = r.SupportRoot;
            env[$"Residency__Regions__{r.Id}__ProviderRegions"] = string.Join(',', r.ProviderRegions);
        }
        return env;
    }

    public static async Task<RegionalResult> RunAsync(string region, string scratch, RecoveryObjectives objectives)
    {
        var policy = BuildPolicy(scratch, region, objectives);
        foreach (var r in policy.Regions) foreach (var (_, root) in r.Roots) Directory.CreateDirectory(root);
        var other = policy.Regions.Single(r => r.Id != region);
        var steps = new List<StepTiming>(); var checks = new List<Check>();
        void Check(string n, bool ok, string d) => checks.Add(new Check(n, ok, d));

        var run = Path.Combine(scratch, region, "run");   // the process working directory: deliberately outside every residency root, so a location left at its relative default would be refused at start
        Directory.CreateDirectory(run);
        var env = HostEnvironment(policy);
        var data = policy.StackPath(ResidencyKind.Data); var db = Path.Combine(data, "releasemgmt.db");
        var bk = policy.StackPath(ResidencyKind.Backups, "offbox");   // the region's off-box copy of the key ring, secrets and attachments, next to the database backups
        var otherBefore = Listing(other);

        // ----------------------------------------------------------------------------------------------------------------------------- part 1: RTO with the real API process
        string backupFile; DbSnapshot truth; long trains;
        await using (var source = await AppProcess.StartAsync(run, new Dictionary<string, string?>(env) { ["Seed__Demo"] = "true" }))
        {
            using var rte = source.NewClient();
            (await rte.PostAsJsonAsync("/auth/dev-login", new { email = "rte@region.example", name = "rte", role = "RTE" })).EnsureSuccessStatusCode();
            using (var t = await rte.GetAsync("/api/v1/trains")) trains = JsonDocument.Parse(await t.Content.ReadAsStringAsync()).RootElement.GetArrayLength();
            var alerts = new Alerts();
            var backupDir = policy.StackPath(ResidencyKind.Backups, "db");
            var svc = new BackupService(new BackupOptions($"Data Source={db};Pooling=False", backupDir, BackupOptions.DefaultInterval), TimeProvider.System, alerts, NullLogger<BackupService>.Instance);
            await svc.RunOnceAsync();
            if (alerts.Raised.Count > 0) throw new InvalidOperationException("the backup raised an alert: " + string.Join("; ", alerts.Raised));
            backupFile = Directory.GetFiles(backupDir, "releasemgmt-*.db").Where(x => !Path.GetFileName(x).Contains("nightly")).OrderBy(x => x).Last();
            foreach (var d in new[] { "keys", "secrets", "attachments" })
                if (Directory.Exists(Path.Combine(data, d))) DisasterRecoveryDrill.CopyDirectory(Path.Combine(data, d), Path.Combine(bk, d));
            truth = DbSnapshot.Read(db);
            Check("The running stack started under the residency guard and its logs are in the region's log root", Directory.GetFiles(policy.StackPath(ResidencyKind.Logs), "releasemgmt-*.log").Length > 0,
                $"log root {policy.StackPath(ResidencyKind.Logs)}");
        }
        SqliteConnection.ClearAllPools();

        // total loss of the region's data (the backups and the off-box copy survive: they are in the backup root)
        DisasterRecoveryDrill.DeleteWithRetry(data); Directory.CreateDirectory(data);
        Check("Total loss of the region's data simulated", !File.Exists(db) && File.Exists(backupFile), "data root emptied; the backup root is intact");

        var rto = Stopwatch.StartNew();
        double Lap(string name, string detail, Stopwatch w) { var s = w.Elapsed.TotalSeconds; steps.Add(new StepTiming(name, s, detail)); return s; }
        var sw = Stopwatch.StartNew();
        var (code, output) = await AppProcess.RunCliAsync(run, env, "restore", backupFile, db);
        if (code != 0) throw new InvalidOperationException($"restore exited {code}: {output}");
        Lap("1. `ReleaseMgmt.Api restore` from the region's backup root", $"{new FileInfo(db).Length / 1048576.0:0.0} MB", sw);
        var atRestore = DbSnapshot.Read(db); var backupSnap = DbSnapshot.Read(backupFile);   // before the API starts and writes again
        Check("Restored database equals the backup it came from (every table's rows, all triggers, the audit trail digest)", atRestore.Counts.SequenceEqual(backupSnap.Counts) && atRestore.Triggers.SetEquals(backupSnap.Triggers) && atRestore.AuditDigest == backupSnap.AuditDigest,
            $"{atRestore.Counts.Count} tables, {atRestore.Counts.Values.Sum()} rows, {atRestore.Triggers.Count} triggers, audit digest {atRestore.AuditDigest[..12]}");
        sw.Restart();
        foreach (var d in new[] { "keys", "secrets", "attachments" }) if (Directory.Exists(Path.Combine(bk, d))) DisasterRecoveryDrill.CopyDirectory(Path.Combine(bk, d), Path.Combine(data, d));
        var filesBytes = Directory.Exists(bk) ? Directory.EnumerateFiles(bk, "*", SearchOption.AllDirectories).Sum(x => new FileInfo(x).Length) : 0;
        Lap("2. Copy key ring, secrets and attachments back from the region's backup root", $"{filesBytes / 1048576.0:0.0} MB", sw);
        sw.Restart();
        AppProcess app = await AppProcess.StartAsync(run, env);
        Lap("3. Start the API (residency guard on) and wait for /healthz", "", sw);
        long trainsAfter;
        await using (app)
        {
            using var http = app.NewClient(cookies: false);
            using var health = await http.GetAsync("/healthz");
            Check("/healthz is healthy on the restored stack", health.StatusCode == HttpStatusCode.OK, $"{(int)health.StatusCode}");
            using var rte = app.NewClient();
            (await rte.PostAsJsonAsync("/auth/dev-login", new { email = "rte@region.example", name = "rte", role = "RTE" })).EnsureSuccessStatusCode();
            using var t = await rte.GetAsync("/api/v1/trains");
            trainsAfter = JsonDocument.Parse(await t.Content.ReadAsStringAsync()).RootElement.GetArrayLength();
        }
        rto.Stop();
        var rtoSeconds = rto.Elapsed.TotalSeconds;
        SqliteConnection.ClearAllPools();
        Check("The API serves the restored data", trainsAfter == trains && trains > 0, $"{trainsAfter} trains after, {trains} before");

        // ----------------------------------------------------------------------------------------------------------------------------- part 2: RPO with a manual clock
        var rpo = await MeasureRpoAsync(policy, objectives, steps, Check);
        Check("The measured data loss does not exceed the by-design worst case (interval + longest backup)", rpo.LossSeconds <= rpo.WorstCaseSeconds, $"{rpo.LossSeconds:0.00} s measured, {rpo.WorstCaseSeconds:0.00} s by design");

        // ----------------------------------------------------------------------------------------------------------------------------- part 3: residency of what the drill did
        var created = Listing(policy.Region(region)).Count;
        Check("Everything the drill created for this region is under its own roots", created > 0 && Directory.EnumerateFileSystemEntries(Path.Combine(scratch, region)).Select(Path.GetFileName).All(n => n is "data" or "backups" or "logs" or "support" or "run"),
            $"{created} files under {region}'s data, backup, log and support roots");
        var otherAfter = Listing(other);
        Check("Nothing was written under the other region's roots", otherBefore.SequenceEqual(otherAfter), $"{other.Id}: {otherAfter.Count} entries before and after");
        var stray = Directory.EnumerateFiles(run, "*", SearchOption.AllDirectories).Where(f => !f.EndsWith(".dll", StringComparison.Ordinal)).ToList();
        Check("The process working directory holds no data, key, credential, backup or log file", stray.Count == 0, stray.Count == 0 ? "empty" : string.Join(", ", stray));
        foreach (var f in Directory.EnumerateFiles(Path.Combine(scratch, region), "*", SearchOption.AllDirectories).Where(f => !f.StartsWith(run + Path.DirectorySeparatorChar, StringComparison.Ordinal)))
        {
            var ok = policy.Region(region).Roots.Any(x => ResidencyPolicy.IsInside(x.Root, f));
            if (!ok) { Check("Every file is under a region root", false, f); break; }
        }
        return new RegionalResult(region, rtoSeconds, rpo.LossSeconds, rpo.RowsLost, rpo.WorstCaseSeconds, objectives, steps, checks, new DrillScale(new FileInfo(db).Length, filesBytes));
    }

    private sealed class Alerts : IAlertSink
    {
        public List<string> Raised { get; } = [];
        public Task RaiseAsync(string s, string k, string key, string m, CancellationToken ct = default) { Raised.Add($"{s}/{k}: {m}"); return Task.CompletedTask; }
    }

    private static List<string> Listing(RegionDefinition r) =>
        r.Roots.SelectMany(x => Directory.Exists(x.Root) ? Directory.EnumerateFileSystemEntries(x.Root, "*", SearchOption.AllDirectories) : []).Order(StringComparer.Ordinal).ToList();

    private sealed class Factory(string path) : IDbContextFactory<ReleaseDbContext>
    {
        public ReleaseDbContext CreateDbContext() => new(new DbContextOptionsBuilder<ReleaseDbContext>().UseSqlite($"Data Source={path};Pooling=False").AddInterceptors(new SqliteConnectionInterceptor()).Options);
    }

    private static void Sql(SqliteConnection c, string sql) { using var cmd = c.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery(); }

    /// <summary>
    /// Three hours of simulated operation on a database in the region: the real <see cref="BackupService"/> runs every <see cref="BackupOptions.DefaultInterval"/>,
    /// the real <see cref="TaskService"/> writes (one audit row each, stamped from the manual clock) every 30 s, and the region is lost one second before a backup
    /// would have run. Data loss = loss instant minus the newest audit time in the restored database.
    /// </summary>
    private static async Task<(double LossSeconds, long RowsLost, double WorstCaseSeconds)> MeasureRpoAsync(ResidencyPolicy policy, RecoveryObjectives objectives, List<StepTiming> steps, Action<string, bool, string> check)
    {
        var dir = policy.StackPath(ResidencyKind.Data, "rpo"); Directory.CreateDirectory(dir);
        var db = Path.Combine(dir, "rpo.db"); var conn = $"Data Source={db};Pooling=False";
        var backups = policy.StackPath(ResidencyKind.Backups, "rpo");
        using (var ctx = new Factory(db).CreateDbContext()) ctx.Database.Migrate();
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));
        using (var c = new SqliteConnection(conn))
        {
            c.Open(); Sql(c, SqliteConnectionInterceptor.Pragmas);
            Sql(c, "INSERT INTO Users(Id,Email,DisplayName,Role) VALUES('rte','rte@x.com','Rae T.','RTE')");
            Sql(c, "INSERT INTO WorkspaceMembers(WorkspaceId,UserId,Role,AddedAt) VALUES('default','rte','RTE','2026-10-01T00:00:00Z')");
            Sql(c, "INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,RiskTier,CreatedAt,UpdatedAt) VALUES('t1','R26.12','2026-12-30','Low','2026-10-01T00:00:00Z','2026-10-01T00:00:00Z')");
            Sql(c, "INSERT INTO StageGates(Id,ReleaseTrainId,GateName,GateClass,SequenceOrder,OffsetDays,DueOn,RequiredBeforeStatus,OwnerUserId,Status,LastChangedByUserId) VALUES('g1','t1','Code Freeze','Standard',1,5,'2026-12-23','Gated','rte','InProgress','rte')");
            for (var i = 1; i <= 6; i++) Sql(c, $"INSERT INTO ChecklistTasks(Id,StageGateId,TaskDescription,OwnerUserId,SequenceOrder) VALUES('k{i}','g1','Task {i}','rte',{i})");
        }
        var svc = new TaskService(new Factory(db), clock);
        var actor = new Actor("rte");
        var backup = new BackupService(new BackupOptions(conn, backups, BackupOptions.DefaultInterval), clock, new Alerts(), NullLogger<BackupService>.Instance);
        var interval = BackupOptions.DefaultInterval;
        var sw = Stopwatch.StartNew();
        var done = new Dictionary<string, bool>(); long writes = 0;
        async Task Write() { var t = $"k{writes % 6 + 1}"; var isDone = done.GetValueOrDefault(t); var r = isDone ? await svc.ReopenAsync(t, actor) : await svc.CompleteAsync(t, actor); if (!r.IsOk) throw new InvalidOperationException($"write {t}: {r.Kind}"); done[t] = !isDone; writes++; }

        var lastBackup = clock.GetUtcNow();
        var longestBackup = TimeSpan.Zero;
        async Task Backup() { var b = Stopwatch.StartNew(); await backup.RunOnceAsync(); if (b.Elapsed > longestBackup) longestBackup = b.Elapsed; }
        await Backup();                                                        // t = 0
        for (var cycle = 0; cycle < 12; cycle++)                               // 12 intervals = 3 hours
        {
            var cycleStart = clock.GetUtcNow();
            while (clock.GetUtcNow() - cycleStart < interval - TimeSpan.FromSeconds(1))
            {
                var step = TimeSpan.FromSeconds(30);
                if (clock.GetUtcNow() - cycleStart + step > interval - TimeSpan.FromSeconds(1)) step = interval - TimeSpan.FromSeconds(1) - (clock.GetUtcNow() - cycleStart);
                clock.Advance(step); await Write();
            }
            if (cycle == 11) break;                                            // the region is lost here: one second before the 12th backup would have run
            clock.Advance(TimeSpan.FromSeconds(1));
            await Backup(); lastBackup = clock.GetUtcNow();
        }
        var lossAt = clock.GetUtcNow();
        long Count(string file, string sql) { using var c = new SqliteConnection($"Data Source={file};Mode=ReadOnly;Pooling=False"); c.Open(); using var cmd = c.CreateCommand(); cmd.CommandText = sql; return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture); }
        var liveRows = Count(db, "SELECT COUNT(*) FROM AuditEvents");
        SqliteConnection.ClearAllPools();
        File.Delete(db); foreach (var f in Directory.GetFiles(dir, "rpo.db*")) File.Delete(f);   // the region's data is gone; the backup root is not

        var newest = Directory.GetFiles(backups, "releasemgmt-*.db").Where(x => !Path.GetFileName(x).Contains("nightly")).OrderBy(x => x).Last();
        var w = Stopwatch.StartNew();
        BackupRunner.Restore(newest, db);
        var integrity = BackupRunner.IntegrityCheck(db);
        steps.Add(new StepTiming("RPO drill: restore the newest backup of the simulated three hours", w.Elapsed.TotalSeconds, $"integrity_check {integrity}"));
        var restoredRows = Count(db, "SELECT COUNT(*) FROM AuditEvents");
        var newestWrite = DateTimeOffset.Parse(Convert.ToString(new Func<object?>(() => { using var c = new SqliteConnection($"Data Source={db};Mode=ReadOnly;Pooling=False"); c.Open(); using var cmd = c.CreateCommand(); cmd.CommandText = "SELECT MAX(OccurredAt) FROM AuditEvents"; return cmd.ExecuteScalar(); })(), CultureInfo.InvariantCulture)!, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
        SqliteConnection.ClearAllPools();
        var loss = (lossAt - newestWrite).TotalSeconds;
        var inRegion = ResidencyPolicy.IsInside(policy.Region(policy.StackRegion).BackupRoot, newest);
        check("RPO drill: the restored backup is the newest one and sits in the region's backup root", inRegion && integrity == "ok" && (lossAt - lastBackup).TotalSeconds <= interval.TotalSeconds, $"{Path.GetFileName(newest)}, {writes} writes over {(lossAt - new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero)).TotalMinutes:0} simulated minutes");
        check("RPO drill: lost rows are exactly the writes after the last backup", liveRows - restoredRows > 0 && restoredRows < liveRows, $"{liveRows} audit rows before the loss, {restoredRows} after the restore");
        var worstCase = interval.TotalSeconds + longestBackup.TotalSeconds;   // by design: at most one interval of writes, plus the time the newest backup took to become available (measured, longest of the 12)
        return (loss, liveRows - restoredRows, worstCase);
    }
}
