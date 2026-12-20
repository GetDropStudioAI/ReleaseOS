using Microsoft.Extensions.Configuration;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Infrastructure.Backup;

namespace ReleaseMgmt.Infrastructure.Tests;

public class BackupTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("reos-bk-").FullName;
    private string Db => Path.Combine(_dir, "live.db");
    private string Conn => $"Data Source={Db};Pooling=False";

    public BackupTests()
    {
        using var c = new SqliteConnection(Conn); c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "PRAGMA journal_mode=WAL; CREATE TABLE T (V TEXT); INSERT INTO T VALUES ('hello');";
        cmd.ExecuteNonQuery();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var name in _pgDatabases) try { Pg("postgres", $"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE)"); } catch (Npgsql.NpgsqlException) { /* best effort */ }
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private sealed class RecordingAlerts : IAlertSink
    {
        public List<(string Source, string Kind)> Raised { get; } = [];
        public Task RaiseAsync(string s, string k, string key, string m, CancellationToken ct = default) { Raised.Add((s, k)); return Task.CompletedTask; }
    }

    [SqliteOnlyFact("BackupRunner copies a SQLite file; Postgres has PgBackupRunner and its own tests below (REOS-230)")]
    public void Backup_then_restore_yields_an_intact_copy()
    {
        var file = BackupRunner.Backup(Conn, Path.Combine(_dir, "bk"), new DateTime(2026, 9, 29, 1, 0, 0, DateTimeKind.Utc));
        var target = Path.Combine(_dir, "restored", "r.db");
        BackupRunner.Restore(file, target);
        Assert.Equal("ok", BackupRunner.IntegrityCheck(target));
        using var c = new SqliteConnection($"Data Source={target};Pooling=False"); c.Open();
        using var cmd = c.CreateCommand(); cmd.CommandText = "SELECT V FROM T";
        Assert.Equal("hello", cmd.ExecuteScalar());
    }

    [SqliteOnlyFact("BackupRunner copies a SQLite file; Postgres has PgBackupRunner and its own tests below (REOS-230)")]
    public void Restore_refuses_a_corrupt_backup()
    {
        var bad = Path.Combine(_dir, "bad.db");
        File.WriteAllText(bad, "not a database");
        Assert.ThrowsAny<Exception>(() => BackupRunner.Restore(bad, Path.Combine(_dir, "t.db")));
        Assert.False(File.Exists(Path.Combine(_dir, "t.db")));
    }

    [SqliteOnlyFact("BackupRunner copies a SQLite file; Postgres has PgBackupRunner and its own tests below (REOS-230)")]
    public void Prune_keeps_frequent_backups_2_days_and_nightlies_30_days()
    {
        var bk = Path.Combine(_dir, "bk"); Directory.CreateDirectory(bk);
        var now = new DateTime(2026, 9, 29, 12, 0, 0, DateTimeKind.Utc);
        string Make(string name, int ageDays) { var p = Path.Combine(bk, name); File.WriteAllText(p, "x"); File.SetLastWriteTimeUtc(p, now.AddDays(-ageDays)); return p; }
        var oldFreq = Make("releasemgmt-a.db", 3);
        var newFreq = Make("releasemgmt-b.db", 1);
        var oldNightly = Make("releasemgmt-nightly-c.db", 31);
        var newNightly = Make("releasemgmt-nightly-d.db", 20);
        Assert.Equal(2, BackupRunner.Prune(bk, now));
        Assert.False(File.Exists(oldFreq)); Assert.True(File.Exists(newFreq));
        Assert.False(File.Exists(oldNightly)); Assert.True(File.Exists(newNightly));
    }

    [SqliteOnlyFact("BackupRunner copies a SQLite file; Postgres has PgBackupRunner and its own tests below (REOS-230)")]
    public async Task Service_writes_frequent_and_one_nightly_per_day()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 9, 29, 1, 0, 0, TimeSpan.Zero));
        var alerts = new RecordingAlerts();
        var opts = new BackupOptions(Conn, Path.Combine(_dir, "bk"), TimeSpan.FromMinutes(15));
        var svc = new BackupService(opts, time, alerts, NullLogger<BackupService>.Instance);
        await svc.RunOnceAsync();
        time.Advance(TimeSpan.FromMinutes(15));
        await svc.RunOnceAsync();
        var files = Directory.GetFiles(opts.Directory).Select(Path.GetFileName).ToList();
        Assert.Equal(2, files.Count(f => !f!.Contains("nightly")));
        Assert.Single(files, f => f!.Contains("nightly"));
        Assert.Empty(alerts.Raised);
        Assert.NotNull(svc.LastSuccessUtc);
    }

    [SqliteOnlyFact("BackupRunner copies a SQLite file; Postgres has PgBackupRunner and its own tests below (REOS-230)")]
    public async Task Failed_backup_raises_a_BackupFailed_alert()
    {
        var alerts = new RecordingAlerts();
        var opts = new BackupOptions($"Data Source={Path.Combine(_dir, "missing", "nope.db")};Mode=ReadOnly;Pooling=False", Path.Combine(_dir, "bk"), TimeSpan.FromMinutes(15));
        var svc = new BackupService(opts, new FakeTimeProvider(DateTimeOffset.UtcNow), alerts, NullLogger<BackupService>.Instance);
        await svc.RunOnceAsync();
        Assert.Equal([("Backup", "BackupFailed")], alerts.Raised);
        Assert.Null(svc.LastSuccessUtc);
    }

    // ---- Postgres (REOS-230): PgBackupRunner, pg_dump --------------------------------------------------------------------------------------

    private readonly List<string> _pgDatabases = [];
    private static PgBackupRunner.Tools Tools => new();

    private static string PgCs(string db) => new Npgsql.NpgsqlConnectionStringBuilder(ReleaseMgmt.Infrastructure.Persistence.DbSettings.NormalizePostgres(TestProvider.Dsn!)) { Database = db, Pooling = false }.ConnectionString;
    private static void Pg(string db, string sql) { using var c = new Npgsql.NpgsqlConnection(PgCs(db)); c.Open(); using var cmd = new Npgsql.NpgsqlCommand(sql, c) { CommandTimeout = 120 }; cmd.ExecuteNonQuery(); }
    private static string? PgScalar(string db, string sql) { using var c = new Npgsql.NpgsqlConnection(PgCs(db)); c.Open(); using var cmd = new Npgsql.NpgsqlCommand(sql, c); return Convert.ToString(cmd.ExecuteScalar()); }

    /// <summary>A new empty database; returns its name.</summary>
    private string NewPgDb() { var name = "reos_bk_" + Guid.NewGuid().ToString("N")[..10]; Pg("postgres", $"CREATE DATABASE \"{name}\""); _pgDatabases.Add(name); return name; }

    [PostgresOnlyFact("PgBackupRunner runs pg_dump; the SQLite copy has its own tests above")]
    public void A_postgres_backup_restores_into_an_empty_database_with_its_rows()
    {
        var src = NewPgDb();
        Pg(src, "CREATE TABLE bk_t (id text PRIMARY KEY, v text NOT NULL); INSERT INTO bk_t VALUES ('1', 'hello'), ('2', 'wörld')");
        var file = PgBackupRunner.Backup(PgCs(src), Path.Combine(_dir, "pgbk"), new DateTime(2026, 12, 20, 1, 0, 0, DateTimeKind.Utc), Tools);
        Assert.EndsWith(PgBackupRunner.Extension, file); Assert.True(new FileInfo(file).Length > 0);
        var target = NewPgDb();
        PgBackupRunner.Restore(file, PgCs(target), Tools);
        Assert.Equal("hello|wörld", PgScalar(target, "SELECT string_agg(v, '|' ORDER BY id) FROM bk_t"));
        Assert.Contains("nightly", Path.GetFileName(PgBackupRunner.Backup(PgCs(src), Path.Combine(_dir, "pgbk"), new DateTime(2026, 12, 20, 1, 0, 1, DateTimeKind.Utc), Tools, nightly: true)));
    }

    [PostgresOnlyFact("PgBackupRunner runs pg_dump; the SQLite copy has its own tests above")]
    public void A_postgres_restore_refuses_a_corrupt_file_and_a_backup_that_fails_leaves_no_file()
    {
        var bad = Path.Combine(_dir, "bad.dump"); File.WriteAllText(bad, "not a dump");
        var target = NewPgDb();
        Assert.ThrowsAny<InvalidOperationException>(() => PgBackupRunner.Restore(bad, PgCs(target), Tools));
        Assert.Equal("0", PgScalar(target, "SELECT count(*) FROM information_schema.tables WHERE table_schema = 'public'"));   // nothing was restored
        var ex = Assert.Throws<InvalidOperationException>(() => PgBackupRunner.Backup(PgCs(target), Path.Combine(_dir, "pgbk2"), DateTime.UtcNow, new PgBackupRunner.Tools("/no/such/pg_dump", "pg_restore")));
        Assert.Contains("needs /no/such/pg_dump", ex.Message);
        Assert.Empty(Directory.Exists(Path.Combine(_dir, "pgbk2")) ? Directory.GetFiles(Path.Combine(_dir, "pgbk2")) : []);
    }

    [PostgresOnlyFact("PgBackupRunner runs pg_dump; the SQLite copy has its own tests above")]
    public async Task The_postgres_service_keeps_one_nightly_a_day_prunes_by_the_same_ages_and_raises_the_alert_when_a_dump_fails()
    {
        var src = PgCs(NewPgDb());
        var dir = Path.Combine(_dir, "pgsvc");
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 1, 0, 0, TimeSpan.Zero));
        var alerts = new RecordingAlerts();
        var svc = new BackupService(new BackupOptions(src, dir, TimeSpan.FromMinutes(15), ReleaseMgmt.Infrastructure.Persistence.DbProvider.Postgres), time, alerts, NullLogger<BackupService>.Instance);
        await svc.RunOnceAsync();
        time.Advance(TimeSpan.FromMinutes(15)); await svc.RunOnceAsync();
        Assert.Equal(3, Directory.GetFiles(dir, "*" + PgBackupRunner.Extension).Length);                                  // two rolling, one nightly
        Assert.Single(Directory.GetFiles(dir, "releasemgmt-nightly-*" + PgBackupRunner.Extension));
        Assert.Empty(alerts.Raised); Assert.NotNull(svc.LastSuccessUtc);
        foreach (var f in Directory.GetFiles(dir)) File.SetLastWriteTimeUtc(f, time.GetUtcNow().UtcDateTime.AddDays(-3));   // older than a rolling file's 2 days, younger than a nightly's 30
        time.Advance(TimeSpan.FromMinutes(15)); await svc.RunOnceAsync();
        Assert.Equal(2, Directory.GetFiles(dir, "*" + PgBackupRunner.Extension).Length);                                  // the aged nightly stays, the aged rolling files went, one new rolling file
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Backup:Postgres:PgDump"] = "/no/such/pg_dump" }).Build();
        var broken = new BackupService(new BackupOptions(src, dir, TimeSpan.FromMinutes(15), ReleaseMgmt.Infrastructure.Persistence.DbProvider.Postgres), time, alerts, NullLogger<BackupService>.Instance, config);
        await broken.RunOnceAsync();
        Assert.Equal([("Backup", "BackupFailed")], alerts.Raised);
    }
}
