using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using Microsoft.Data.Sqlite;

namespace ReleaseMgmt.DrDrill;

/// <summary>
/// REOS-201 (finish C), docs/LOAD_TEST.md section 7. Several REAL API processes (the built ReleaseMgmt.Api.dll, started as an operator would, <see cref="AppProcess"/>) share ONE SQLite database file with the durable queue on, and the
/// test proves, from outside, what the in-process multi-host tests could only approximate:
///  1. every one of hundreds of jobs runs exactly once (queue rows AND an append-only run log written by the jobs themselves, <c>loadtest.probe</c>, which exists only when <c>Jobs:LoadProbe:LogPath</c> is set),
///  2. a process that is killed (SIGKILL, no shutdown) while it holds leases loses nothing: the survivors take its jobs back after the lease ends and each completes once (second attempt, one LeaseExpired audit row),
///  3. SQLite busy/locked never escapes as a 5xx while the API is read and written through all processes during the run, nor appears in a log or process output.
/// Sizes: <c>REOS_MP_JOBS</c> (default 300), <c>REOS_MP_PROCESSES</c> (default 3). <c>REOS_MP_REPORT</c> names a markdown file to write the timings to.
/// </summary>
public class MultiProcessJobQueueTests
{
    private static int Env(string name, int fallback) => int.TryParse(Environment.GetEnvironmentVariable(name), out var n) && n > 0 ? n : fallback;

    private sealed record Node(AppProcess App, string Root, HttpClient Http);

    [Fact]
    public async Task Several_processes_on_one_database_run_each_job_once_recover_a_killed_processs_leases_and_never_surface_busy()
    {
        var jobs = Env("REOS_MP_JOBS", 300); var procs = Math.Max(2, Env("REOS_MP_PROCESSES", 3));
        var scratch = Directory.CreateTempSubdirectory("reos-mp-").FullName;
        var db = Path.Combine(scratch, "shared", "releasemgmt.db");
        var probeLog = Path.Combine(scratch, "shared", "probe.log");
        Directory.CreateDirectory(Path.GetDirectoryName(db)!);
        var env = new Dictionary<string, string?>
        {
            ["Db__Path"] = db, ["Jobs__LoadProbe__LogPath"] = probeLog, ["Jobs__Worker__Enabled"] = "true",
            ["Jobs__PollSeconds"] = "1", ["Jobs__LeaseSeconds"] = "20", ["Jobs__MaxConcurrentPerHost"] = "8", ["Jobs__PerTenantMax"] = "64", ["Jobs__Concurrency__loadtest.probe"] = "64",
            ["Notifications__ScanSeconds"] = "3600", ["Sync__Enabled"] = "false",
        };
        var nodes = new List<Node>();
        var report = new StringBuilder();
        var polling = new CancellationTokenSource();
        var statuses = new List<int>(); Task apiLoad = Task.CompletedTask;
        try
        {
            // ---- start: the first process alone (it applies the schema; two empty-database starts at once is not a case the product promises), then the others
            var started = Stopwatch.StartNew();
            for (var i = 0; i < procs; i++)
            {
                var root = Path.Combine(scratch, "node" + i); Directory.CreateDirectory(root);
                var app = await AppProcess.StartAsync(root, env);
                var http = app.NewClient();
                (await http.PostAsJsonAsync("/auth/dev-login", new { email = $"rte{i}@mp.example", name = "rte", role = "RTE" })).EnsureSuccessStatusCode();
                nodes.Add(new Node(app, root, http));
            }
            report.AppendLine($"- {procs} real API processes started on one database file in {started.Elapsed.TotalSeconds:0.0} s (first start applies the schema).");

            // ---- ordinary API traffic through every process while the queue works: reads and a write, so the API and the workers share the one writer slot
            apiLoad = Task.WhenAll(nodes.Select((n, i) => Task.Run(async () =>
            {
                while (!polling.IsCancellationRequested)
                {
                    foreach (var path in new[] { "/api/v1/jobs/summary", "/api/v1/jobs?limit=20", "/api/v1/trains", "/api/v1/me" })
                    {
                        try { using var r = await n.Http.GetAsync(path, polling.Token); lock (statuses) statuses.Add((int)r.StatusCode); }
                        catch (OperationCanceledException) { return; }
                        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { lock (statuses) statuses.Add(-1); }   // that node was killed on purpose
                    }
                    try { using var w = await n.Http.PostAsJsonAsync("/auth/dev-login", new { email = $"rte{i}@mp.example", name = "rte", role = "RTE" }, polling.Token); lock (statuses) statuses.Add((int)w.StatusCode); }   // a write (the session row) beside the workers' writes
                    catch (OperationCanceledException) { return; }
                    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { lock (statuses) statuses.Add(-1); }
                    await Task.Delay(20);
                }
            })));

            // ---- 1. exactly once
            var t0 = Stopwatch.StartNew();
            var first = Enqueue(db, jobs, holdMs: 20, tag: "a");
            report.AppendLine($"- {jobs} jobs inserted by an outside writer in {t0.Elapsed.TotalMilliseconds:0} ms while the processes poll.");
            var drain = Stopwatch.StartNew();
            await WaitAsync(() => Count(db, "SELECT COUNT(*) FROM Jobs WHERE Type='loadtest.probe' AND Status NOT IN ('Done')") == 0, TimeSpan.FromSeconds(120), "all jobs Done", nodes);
            var drainSeconds = drain.Elapsed.TotalSeconds;
            var lines = ReadLog(probeLog);
            foreach (var id in first)
            {
                Assert.Equal(1, lines.Count(l => l.Kind == 'S' && l.Job == id));
                Assert.Equal(1, lines.Count(l => l.Kind == 'E' && l.Job == id));
            }
            Assert.Equal(0, Count(db, "SELECT COUNT(*) FROM Jobs WHERE Type='loadtest.probe' AND (AttemptCount <> 1 OR Status <> 'Done' OR LeaseOwner IS NOT NULL)"));
            Assert.Equal(0, Count(db, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='Job' AND Action='LeaseExpired'"));   // no live worker lost a lease during the flood (lease 20 s; see docs/LOAD_TEST.md section 7 for what 5 s did)
            var byWorker = lines.Where(l => l.Kind == 'S').GroupBy(l => l.Worker.Split(':')[1]).ToDictionary(g => g.Key, g => g.Count());
            Assert.True(byWorker.Count >= 2, "the work was done by more than one process: " + string.Join(", ", byWorker));
            report.AppendLine($"- Exactly once: {jobs} jobs Done in {drainSeconds:0.0} s ({jobs / drainSeconds:0} jobs/s across {procs} processes), every job has one start line, one end line and AttemptCount 1; per-process starts: {string.Join(", ", byWorker.OrderBy(k => k.Key).Select(k => $"pid {k.Key}: {k.Value}"))}.");

            // ---- 2. kill a process that holds leases
            var victim = nodes[^1]; var survivors = nodes.Take(nodes.Count - 1).ToList();
            var held = Math.Max(jobs / 5, 60);
            var second = Enqueue(db, held, holdMs: 4000, tag: "b");
            await WaitAsync(() => Count(db, $"SELECT COUNT(*) FROM Jobs WHERE Status='Running' AND LeaseOwner LIKE '%:{victim.App.Pid}:%'") >= 1, TimeSpan.FromSeconds(60), "the victim to hold leases", nodes);
            var leased = Strings(db, $"SELECT Id FROM Jobs WHERE Status='Running' AND LeaseOwner LIKE '%:{victim.App.Pid}:%'");
            var victimPid = victim.App.Pid; var killed = Stopwatch.StartNew();
            await victim.App.DisposeAsync();   // Process.Kill(entireProcessTree): SIGKILL, no graceful shutdown, no lease released
            await WaitAsync(() => Count(db, "SELECT COUNT(*) FROM Jobs WHERE Type='loadtest.probe' AND Status NOT IN ('Done')") == 0, TimeSpan.FromSeconds(180), "all jobs Done after the kill", survivors);
            var recoverSeconds = killed.Elapsed.TotalSeconds;
            lines = ReadLog(probeLog);
            Assert.NotEmpty(leased);
            foreach (var id in leased)
            {
                Assert.Equal(2, Count(db, $"SELECT AttemptCount FROM Jobs WHERE Id='{id}'"));   // the lost attempt counts, the second completes
                Assert.Equal(1, Count(db, $"SELECT COUNT(*) FROM AuditEvents WHERE EntityType='Job' AND EntityId='{id}' AND Action='LeaseExpired'"));
                Assert.Equal("Done", Strings(db, $"SELECT Status FROM Jobs WHERE Id='{id}'")[0]);
            }
            foreach (var id in second.Except(leased)) Assert.True(lines.Count(l => l.Kind == 'E' && l.Job == id) == 1, $"job {id} completed once");
            foreach (var id in second) Assert.Equal(1, lines.Count(l => l.Kind == 'E' && l.Job == id));   // however many starts, exactly one completion line each
            Assert.Equal(0, Count(db, "SELECT COUNT(*) FROM Jobs WHERE Status IN ('DeadLetter','Retrying')"));
            report.AppendLine($"- Kill: pid {victimPid} was SIGKILLed holding {leased.Count} leased jobs (of {held} queued with a 4 s hold, lease 20 s); {survivors.Count} survivors finished all {held} jobs {recoverSeconds:0.0} s after the kill; every leased job has AttemptCount 2, one LeaseExpired audit row and one completion line; none dead-lettered.");

            // ---- 3. no busy escapes
            polling.Cancel(); await apiLoad;
            var five = statuses.Count(s => s >= 500); var network = statuses.Count(s => s == -1);
            Assert.Equal(0, five);
            var logs = string.Join("\n", nodes.Select(n => n.App.Output)) + "\n" + string.Join("\n", nodes.SelectMany(n => LogFiles(n.Root)).Select(ReadShared));
            Assert.DoesNotContain("SQLITE_BUSY", logs, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("database is locked", logs, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("SQLITE_LOCKED", logs, StringComparison.OrdinalIgnoreCase);
            report.AppendLine($"- API traffic during the run: {statuses.Count} requests through the processes (jobs summary, job list, trains, me, and a sign-in that writes a session row), {five} answered 5xx, {network} refused by the killed process; no SQLITE_BUSY, SQLITE_LOCKED or \"database is locked\" in any process output or log file.");
        }
        finally
        {
            polling.Cancel(); try { await apiLoad; } catch { /* the assertion above already reported */ }
            foreach (var n in nodes) { n.Http.Dispose(); await n.App.DisposeAsync(); }
            SqliteConnection.ClearAllPools();
            Console.WriteLine(report.ToString());
            if (Environment.GetEnvironmentVariable("REOS_MP_REPORT") is { Length: > 0 } path) File.WriteAllText(path, report.ToString());
            if (Environment.GetEnvironmentVariable("DR_KEEP") != "1") DisasterRecoveryDrill.DeleteWithRetry(scratch);
        }
    }

    /// <summary>A log file a live process still has open (Windows refuses a plain read).</summary>
    private static string ReadShared(string file) { using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); using var sr = new StreamReader(fs); return sr.ReadToEnd(); }

    private static IEnumerable<string> LogFiles(string root) => Directory.Exists(Path.Combine(root, "logs")) ? Directory.GetFiles(Path.Combine(root, "logs"), "*.log") : [];

    private static SqliteConnection Open(string db)
    {
        var c = new SqliteConnection($"Data Source={db};Pooling=False"); c.Open();
        using var p = c.CreateCommand(); p.CommandText = "PRAGMA busy_timeout=10000; PRAGMA foreign_keys=ON;"; p.ExecuteNonQuery();
        return c;
    }

    /// <summary>Queues <paramref name="n"/> probe jobs for the default tenant in one transaction, as the application writes them (UTC text, Version 1).</summary>
    private static List<string> Enqueue(string db, int n, int holdMs, string tag)
    {
        var ids = new List<string>(); var now = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        using var c = Open(db); using var tx = c.BeginTransaction();
        for (var i = 0; i < n; i++)
        {
            var id = Guid.CreateVersion7().ToString(); ids.Add(id);
            using var cmd = c.CreateCommand(); cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO Jobs(Id,Type,Payload,IdempotencyKey,RunAt,CreatedAt,TenantId,MaxAttempts) VALUES($id,'loadtest.probe',$p,$k,$t,$t,'default',5)";
            cmd.Parameters.AddWithValue("$id", id); cmd.Parameters.AddWithValue("$p", $"{{\"holdMs\":{holdMs}}}"); cmd.Parameters.AddWithValue("$k", $"{tag}-{i}"); cmd.Parameters.AddWithValue("$t", now);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
        return ids;
    }

    private static long Count(string db, string sql) { using var c = Open(db); using var cmd = c.CreateCommand(); cmd.CommandText = sql; return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture); }
    private static List<string> Strings(string db, string sql) { using var c = Open(db); using var cmd = c.CreateCommand(); cmd.CommandText = sql; using var r = cmd.ExecuteReader(); var l = new List<string>(); while (r.Read()) l.Add(r.GetString(0)); return l; }

    private sealed record Line(char Kind, string Job, int Attempt, string Worker);
    /// <summary>Every process writes its own file (<c>probe.log.&lt;pid&gt;</c>); together they are the run log.</summary>
    private static List<Line> ReadLog(string path)
    {
        var list = new List<Line>();
        foreach (var file in Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + ".*"))
        {
            using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite); using var sr = new StreamReader(fs);
            foreach (var raw in sr.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var p = raw.Split(' ');
                Assert.True(p.Length == 4 && p[0].Length == 1, "an intact run-log line: " + raw);
                list.Add(new Line(p[0][0], p[1], int.Parse(p[2], CultureInfo.InvariantCulture), p[3]));
            }
        }
        return list;
    }

    private static async Task WaitAsync(Func<bool> done, TimeSpan timeout, string what, IEnumerable<Node> nodes)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout) { if (done()) return; await Task.Delay(250); }
        throw new TimeoutException($"timed out after {timeout.TotalSeconds:0} s waiting for {what}. Process output tails:\n" + string.Join("\n---\n", nodes.Select(n => string.Join('\n', n.App.Output.Split('\n').TakeLast(15)))));
    }
}
