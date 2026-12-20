using System.Collections.Concurrent;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ReleaseMgmt.Infrastructure.Comms;
using ReleaseMgmt.Infrastructure.Email;
using ReleaseMgmt.Infrastructure.Webhooks;

namespace ReleaseMgmt.Api.Tests;

/// <summary>Stands in for the control webhook sender in every test host (REOS-112): records each signed call and answers as told. The real sender has its own tests.</summary>
public sealed class RecordingControlSender : IControlWebhookSender
{
    public ConcurrentQueue<(CommWebhookTarget Target, ControlDelivery Delivery)> Sent { get; } = new();
    public Func<ControlDelivery, ControlSendResult> Answer { get; set; } = _ => new(true, 200, "deploy.example.com", null);
    public Task<ControlSendResult> SendAsync(CommWebhookTarget target, ControlDelivery delivery, CancellationToken ct) { Sent.Enqueue((target, delivery)); return Task.FromResult(Answer(delivery)); }
}

/// <summary>Stands in for the outbound webhook sender in every test host (REOS-164): records each signed request and answers as told. The real sender has its own tests.</summary>
public sealed class RecordingWebhookSender : IWebhookSender
{
    public ConcurrentQueue<(WebhookTarget Target, WebhookRequest Request)> Sent { get; } = new();
    public Func<WebhookRequest, WebhookSendResult> Answer { get; set; } = _ => new(true, 200, null);
    public Task<WebhookSendResult> SendAsync(WebhookTarget target, WebhookRequest request, CancellationToken ct) { Sent.Enqueue((target, request)); return Task.FromResult(Answer(request)); }
}

/// <summary>
/// Test classes run in parallel, and several of them (and every ApiFactory.Dispose) closed ALL pooled SQLite connections to release their database file. A host starting at that moment
/// (migrations, the webhook-address upgrade) could be handed a pooled connection that was being closed: "Cannot access a disposed object. Object name: 'SQLitePCL.sqlite3'" in
/// WebhookUrlProtectionUpgrade (one macOS CI run of a 1457-test suite). Hosts now start under the read side of this lock and a pool clear takes the write side, so a clear never overlaps a start.
/// </summary>
public static class SqlitePoolGate
{
    public static readonly ReaderWriterLockSlim Lock = new(LockRecursionPolicy.SupportsRecursion);
    public static void ClearAll()
    {
        Lock.EnterWriteLock();
        try { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); }
        finally { Lock.ExitWriteLock(); }
    }
}

public sealed class ApiFactory(string environment = "Development", bool demoData = false, string? passwordResetUrl = null, bool requireIfMatch = false, long? attachmentMaxBytes = null, IReadOnlyDictionary<string, string>? settings = null) : WebApplicationFactory<Program>
{
    private readonly string _dir = Directory.CreateTempSubdirectory("reos-api-").FullName;
    private readonly string? _pgDb = PgTestDb.Enabled ? PgTestDb.Create() : null;   // REOS-198: REOS_TEST_PROVIDER=Postgres runs this host on its own cloned Postgres database
    public string? PgDb => _pgDb;   // REOS-226: the cloned Postgres database name on a Postgres host, else null
    public string DbPath => Path.Combine(_dir, "app.db");
    /// <summary>REOS-225: a raw, unpooled connection to this host's own database on either provider (the SQLite file, or the Postgres database cloned for this host). Pair with <see cref="RawSql"/> (positional '?').</summary>
    public System.Data.Common.DbConnection OpenDb()
    {
        System.Data.Common.DbConnection c = _pgDb is not null
            ? new Npgsql.NpgsqlConnection(PgTestDb.RawConnectionString(_pgDb))
            : new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={DbPath};Pooling=False");
        c.Open();
        return c;
    }
    /// <summary>REOS-226: whether any byte of this host's database holds the text. SQLite: the file and its write-ahead log, read shared. Postgres has no file the test may read, so every value of every table is searched (text, and bytea as Latin-1).</summary>
    public bool DatabaseHolds(params string[] needles)
    {
        if (_pgDb is null)
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            foreach (var file in new[] { DbPath, DbPath + "-wal" }.Where(File.Exists))
            {
                using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var ms = new MemoryStream(); fs.CopyTo(ms);
                var bytes = ms.ToArray();
                if (needles.Any(n => bytes.AsSpan().IndexOf(System.Text.Encoding.UTF8.GetBytes(n)) >= 0)) return true;
            }
            return false;
        }
        using var c = OpenDb();
        foreach (var t in RawSql.Tables(c))
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = $"SELECT * FROM \"{t}\"";
            using var r = cmd.ExecuteReader();
            while (r.Read())
                for (var i = 0; i < r.FieldCount; i++)
                {
                    if (r.IsDBNull(i)) continue;
                    var v = r.GetValue(i);
                    var text = v is byte[] b ? System.Text.Encoding.Latin1.GetString(b) : Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture)!;
                    if (needles.Any(n => text.Contains(n, StringComparison.Ordinal))) return true;
                }
        }
        return false;
    }
    public string AttachmentsDir => Path.Combine(_dir, "attachments");
    public const string TestHosts = "localhost;releases.example.com";
    public RecordingControlSender ControlSender { get; } = new();
    public RecordingWebhookSender WebhookSender { get; } = new();
    /// <summary>REOS-167: stands in for the email provider in every test host. No test sends mail; the real SMTP and cloud providers have their own tests against a fake server and a stub handler.</summary>
    public FakeEmailProvider EmailProvider { get; } = new();
    /// <summary>A fixed clock for tests whose data carries absolute dates (otherwise the real date turns "not yet due" rows overdue).</summary>
    public TimeProvider? Clock { get; init; }
    /// <summary>REOS-174: a test replaces a service (the module entitlements) after the host's own registrations.</summary>
    public Action<IServiceCollection>? ConfigureServices { get; init; }

    protected override IHost CreateHost(IHostBuilder builder)
    {
        SqlitePoolGate.Lock.EnterReadLock();   // see SqlitePoolGate
        try { return base.CreateHost(builder); }
        finally { SqlitePoolGate.Lock.ExitReadLock(); }
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(environment);
        var web = Path.Combine(_dir, "wwwroot");
        Directory.CreateDirectory(web);
        File.WriteAllText(Path.Combine(web, "index.html"), "<html>spa</html>");
        File.WriteAllText(Path.Combine(web, "probe.js"), "// asset");
        builder.UseWebRoot(web);
        // UseSetting, not ConfigureAppConfiguration: Program reads these while building, before late config sources apply.
        builder.UseSetting("Db:Path", DbPath);
        if (_pgDb is not null) { builder.UseSetting("Db:Provider", "Postgres"); builder.UseSetting("Db:Postgres:ConnectionString", PgTestDb.ConnectionString(_pgDb)); builder.UseSetting("Db:Postgres:HostConnectionString", PgTestDb.HostConnectionString(_pgDb)); builder.UseSetting("Db:Postgres:ApplicationRole", PgTestDb.AppRole); }
        builder.UseSetting("Seed:Demo", demoData ? "true" : "false");
        if (passwordResetUrl is not null) builder.UseSetting("Auth:PasswordResetUrl", passwordResetUrl);
        builder.UseSetting("Api:RequireIfMatch", requireIfMatch ? "true" : "false");   // existing contract tests predate Q-004; the 428 tests opt in
        builder.UseSetting("Realtime:ServerTimeSeconds", "1");
        builder.UseSetting("Attachments:Directory", AttachmentsDir);
        if (attachmentMaxBytes is long mb) builder.UseSetting("Attachments:MaxBytes", mb.ToString());
        // REOS-111 to 114: the background workers (audit sealing and verification, telemetry housekeeping) are driven by their own tests; running them in every host would change rows under tests that compare databases.
        builder.UseSetting("Audit:Seal:Enabled", "false");
        builder.UseSetting("Telemetry:Maintenance:Enabled", "false");
        builder.UseSetting("Notifications:ScheduledReports:Worker:Enabled", "false");   // REOS-217: the scheduled report clock is driven by its own tests with a frozen clock
        builder.UseSetting("Notifications:ExecDigest:Worker:Enabled", "false");   // REOS-214: the digest clock is driven by its own tests with a frozen clock
        builder.UseSetting("Notifications:Email:Worker:Enabled", "false");   // REOS-167: email is off by default; the tests that turn it on drive the processor with a frozen clock
        builder.UseSetting("Notifications:Email:CredentialsDirectory", Path.Combine(_dir, "email-credentials"));
        builder.UseSetting("Webhooks:In:Worker:Enabled", "false");   // REOS-166: the retention worker is driven by its own test
        builder.UseSetting("Webhooks:Out:Worker:Enabled", "false");   // REOS-164: the sender is driven by its own tests (processor + frozen clock)
        // REOS-116: with release types seeded, a release inserted by SQL without one is refused (trg_Train_TypeRules_Insert), as it should be; the many contract tests that build rows by SQL start without types, and the tests of the type rule opt in.
        builder.UseSetting("ReleaseTypes:SeedAtStart", "false");
        builder.UseSetting("Ai:CredentialsDirectory", Path.Combine(_dir, "ai"));   // REOS-202: an AI key file is an envelope under this host's own tenant key; a shared directory would hand one host another host's file (a sweep then fails authentication). A test may override it below.
        foreach (var (k, v) in settings ?? new Dictionary<string, string>()) builder.UseSetting(k, v);
        builder.UseSetting("Notifications:ScanSeconds", "3600");   // the scheduler is driven by its own tests; keep it quiet here
        builder.UseSetting("Backup:Directory", Path.Combine(_dir, "bk"));
        builder.UseSetting("Logging:File", Path.Combine(_dir, "log-.txt"));
        // REOS-68: outside Development the app refuses to start unless AllowedHosts names its host. The test server's own host is localhost;
        // releases.example.com is the deployment name the proxy tests send. Any other Host is still refused with 400.
        if (environment != "Development") builder.UseSetting("AllowedHosts", TestHosts);
        // REOS-74: outside Development an unencrypted key ring refuses to start; tests that boot Production opt in (KeyRingEncryptionTests cover the refusal).
        builder.UseSetting("DataProtection:AllowUnprotectedKeys", "true");
        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<IControlWebhookSender>(ControlSender);
            services.AddSingleton<IWebhookSender>(WebhookSender);
            services.AddSingleton<IEmailProvider>(EmailProvider);
            if (Clock is not null) { services.RemoveAll<TimeProvider>(); services.AddSingleton(Clock); }
            ConfigureServices?.Invoke(services);
        });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        SqlitePoolGate.ClearAll();
        if (_pgDb is not null) PgTestDb.Drop(_pgDb);
        KeepLogOfUnhandledException();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    /// <summary>
    /// CI run 90 (macOS): a request answered 500 and the cause was lost with this host's temporary directory. A host log that records an unhandled
    /// exception is copied to <c>logs/api-tests/</c> at the repository root, which CI uploads when a step fails. Tests that provoke errors on purpose
    /// log them as handled errors, not unhandled exceptions, so they are not copied.
    /// </summary>
    private void KeepLogOfUnhandledException()
    {
        try
        {
            var root = new DirectoryInfo(AppContext.BaseDirectory);
            while (root != null && !File.Exists(Path.Combine(root.FullName, "db", "schema.sql"))) root = root.Parent;
            if (root is null || !Directory.Exists(_dir)) return;
            foreach (var log in Directory.GetFiles(_dir, "log-*.txt"))
            {
                if (!File.ReadAllText(log).Contains("An unhandled exception has occurred", StringComparison.Ordinal)) continue;
                var keep = Directory.CreateDirectory(Path.Combine(root.FullName, "logs", "api-tests")).FullName;
                File.Copy(log, Path.Combine(keep, $"{Path.GetFileName(_dir)}-{Path.GetFileName(log)}"), overwrite: true);
            }
        }
        catch (IOException) { }   // best effort: never turn a passing test into a failure over a diagnostic copy
    }
}
