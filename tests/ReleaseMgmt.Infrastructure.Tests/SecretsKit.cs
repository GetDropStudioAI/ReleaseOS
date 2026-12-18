using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using ReleaseMgmt.Domain.Ai;
using ReleaseMgmt.Domain.Secrets;
using ReleaseMgmt.Domain.Sync;
using ReleaseMgmt.Infrastructure.Ai;
using ReleaseMgmt.Infrastructure.GitHub;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Secrets;
using ReleaseMgmt.Infrastructure.Sync;

namespace ReleaseMgmt.Infrastructure.Tests;

/// <summary>Captures every log line and exception (as text) so a test can prove no secret reached a log.</summary>
public sealed class CapturedLogs : ILoggerProvider
{
    public List<string> Lines { get; } = [];
    public ILogger CreateLogger(string categoryName) => new L(this);
    public void Dispose() { }
    private sealed class L(CapturedLogs o) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        { lock (o.Lines) o.Lines.Add(formatter(state, exception) + (exception is null ? "" : "\n" + exception)); }
    }
}

/// <summary>The REOS-202 services wired the way the host wires them (AddTenantSecrets), over a migrated SQLite database, a Data Protection ring in a folder, a fake clock and captured logs.</summary>
internal sealed class SecretsKit : IDisposable
{
    public required string Dir { get; init; }
    public required string DbPath { get; init; }
    public required string SecretsDir { get; init; }
    public required string AiDir { get; init; }
    public required ServiceProvider Sp { get; init; }
    public required FakeTimeProvider Time { get; init; }
    public required CapturedLogs Logs { get; init; }
    private readonly bool _ownsDir;
    private SecretsKit(bool ownsDir) => _ownsDir = ownsDir;

    public ITenantKeyService Keys => Sp.GetRequiredService<ITenantKeyService>();
    public ISecretEnvelope Envelope => Sp.GetRequiredService<ISecretEnvelope>();
    public SecretFileStore Files => Sp.GetRequiredService<SecretFileStore>();
    public SecretMigrator Migrator => Sp.GetRequiredService<SecretMigrator>();
    public ICredentialStore Credentials => Sp.GetRequiredService<ICredentialStore>();
    public IAiKeyStore Ai => Sp.GetRequiredService<IAiKeyStore>();
    public IGitHubAppCredentials GitHub => Sp.GetRequiredService<IGitHubAppCredentials>();
    public SyncOptions Sync => Sp.GetRequiredService<SyncOptions>();
    public SecretOptions Options => Sp.GetRequiredService<SecretOptions>();

    private static readonly Lazy<string> Template = new(() =>
    {
        var path = TestDb.CreateMigrated(Directory.CreateTempSubdirectory("reos-secrets-tpl-").FullName);   // a file on SQLite, a database name on Postgres (REOS-225)
        using var c = TriggerSuiteFixture.Open(path);
        TriggerSuiteFixture.Run(c, "INSERT INTO Users(Id,Email,DisplayName,Role) VALUES ('op','op@x.com','Operator','GovernanceOfficer'),('op2','op2@x.com','Operator Two','GovernanceOfficer')");
        return path;
    });

    /// <summary>A kit in <paramref name="dir"/> (a new temp folder by default). Two kits over one folder share the database and the key folder; give the second its own ring to model a restore without the key ring.</summary>
    public static SecretsKit Create(IDataProtectionProvider? ring = null, string? dir = null, Dictionary<string, string?>? cfg = null, Action<IServiceCollection>? configure = null, string now = "2026-12-04T10:00:00Z")
    {
        var owns = dir is null;
        dir ??= Directory.CreateTempSubdirectory("reos-secrets-").FullName;
        var dbFile = Path.Combine(dir, "data", "releasemgmt.db");   // Db:Path: names the data directory on either provider
        Directory.CreateDirectory(Path.GetDirectoryName(dbFile)!);
        var db = dbFile;   // the database handle: this file on SQLite, a cloned database's name on Postgres (remembered beside the data so a second kit over the same folder shares it)
        if (!TestDb.IsPostgres) { if (!File.Exists(dbFile)) File.Copy(Template.Value, dbFile); }
        else
        {
            var marker = Path.Combine(dir, "data", "pg-database.txt");
            if (File.Exists(marker)) db = File.ReadAllText(marker);
            else { db = TestDb.CloneTemplate(Template.Value, dir, "unused.db"); File.WriteAllText(marker, db); }
        }
        var aiDir = Path.Combine(dir, "data", "ai");
        var values = new Dictionary<string, string?> { ["Db:Path"] = dbFile, ["Sync:Credentials:Directory"] = Path.Combine(dir, "data", "secrets"), ["Secrets:DekCacheSeconds"] = "0" };
        if (cfg is not null) foreach (var (k, v) in cfg) values[k] = v;
        var secrets = values["Sync:Credentials:Directory"]!;
        var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var time = new FakeTimeProvider(DateTimeOffset.Parse(now, null, System.Globalization.DateTimeStyles.AssumeUniversal));
        var logs = new CapturedLogs();
        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(logs));
        services.AddSingleton<IConfiguration>(config);
        services.AddSingleton<TimeProvider>(time);
        services.AddSingleton(ring ?? DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(dir, "keys")), o => o.SetApplicationName("ReleaseMgmt")));
        services.AddReleaseMgmtDb(TestDb.Settings(db));
        services.AddSingleton(SyncOptions.From(config));
        services.Configure<AiOptions>(o => o.CredentialsDirectory = aiDir);
        configure?.Invoke(services);
        services.AddTenantSecrets(config);
        services.AddSingleton<ICredentialStore, DataProtectionCredentialStore>();
        services.AddSingleton<IAiKeyStore, DataProtectionAiKeyStore>();
        services.AddSingleton<IGitHubAppCredentials, DataProtectionGitHubAppCredentials>();
        return new SecretsKit(owns) { Dir = dir, DbPath = db, SecretsDir = secrets, AiDir = aiDir, Sp = services.BuildServiceProvider(), Time = time, Logs = logs };
    }

    public void Sql(string sql, params object?[] p) { using var c = TriggerSuiteFixture.Open(DbPath); TriggerSuiteFixture.Run(c, sql, p); }

    public List<object?[]> Query(string sql, params object?[] p)
    {
        using var c = TriggerSuiteFixture.Open(DbPath);
        using var cmd = c.CreateCommand();
        TriggerSuiteFixture.Bind(cmd, sql, p);
        using var r = cmd.ExecuteReader();
        var rows = new List<object?[]>();
        while (r.Read()) { var row = new object?[r.FieldCount]; r.GetValues(row!); rows.Add(row.Select(v => v is DBNull ? null : v is short or int or byte ? Convert.ToInt64(v) : v).ToArray()); }
        return rows;
    }

    public long Count(string sql, params object?[] p) => Convert.ToInt64(Query(sql, p)[0][0]);

    public void AddTenant(string id, string slug) => Sql("INSERT INTO Tenants(Id,Name,Slug,CreatedAt) VALUES(?,?,?,'2026-12-01T00:00:00Z')", id, slug, slug);
    public void AddWorkspace(string id, string tenant) => Sql("INSERT INTO Workspaces(Id,Name,Slug,CreatedAt,TenantId) VALUES(?,?,?,'2026-12-01T00:00:00Z',?)", id, id, id, tenant);

    public static string ReadShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var sr = new StreamReader(fs, Encoding.UTF8);
        return sr.ReadToEnd();
    }

    public static byte[] ReadSharedBytes(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var ms = new MemoryStream(); fs.CopyTo(ms); return ms.ToArray();
    }

    public void Dispose()
    {
        Sp.Dispose();
        TestDb.ReleaseFiles();
        if (_ownsDir && TestDb.IsPostgres) TestDb.Drop(DbPath);
        if (_ownsDir) try { Directory.Delete(Dir, true); } catch (IOException) { /* temp */ }
    }
}
