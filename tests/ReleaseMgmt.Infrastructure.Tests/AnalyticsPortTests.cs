using ReleaseMgmt.Infrastructure.Analytics;

namespace ReleaseMgmt.Infrastructure.Tests;

/// <summary>REOS-198, the analytics port: db/analytics.pg.sql is generated from db/analytics.sql (tools/gen_pg_analytics.py), embedded, and every metric in it runs on the provider under test.</summary>
public sealed class AnalyticsPortTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "reos-analytics-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly List<string> _handles = [];

    public AnalyticsPortTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        TestDb.DropAll(_handles);
        TestDb.ReleaseFiles();
        try { Directory.Delete(_dir, true); } catch (IOException) { /* best effort: a temp folder */ }
    }

    private static string RepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "db", "schema.sql"))) d = d.Parent;
        return d?.FullName ?? throw new InvalidOperationException("db/schema.sql not found above the test binaries");
    }

    [Fact]
    public void The_postgres_file_has_exactly_the_sqlite_files_metrics()
    {
        Assert.Equal(36, AnalyticsSql.Names.Count);
        Assert.Equal(AnalyticsSql.Names.Order(), AnalyticsSql.PostgresNames.Order());
    }

    [Fact]
    public void The_embedded_postgres_file_is_the_file_on_disk_and_uses_postgres_parameters_only()
    {
        var onDisk = AnalyticsSql.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "db", "analytics.pg.sql")));
        foreach (var name in AnalyticsSql.PostgresNames)
        {
            var sql = AnalyticsSql.Get(name, AnalyticsDialect.Postgres);
            Assert.Equal(onDisk[name], sql);
            Assert.DoesNotContain(" :ws", sql);   // a SQLite-style :name would reach Npgsql as text
            Assert.DoesNotContain("julianday(", sql);
            Assert.DoesNotMatch(@"(?<![_\w])json_each\(", sql);   // app_json_each( is the schema's own helper and is the one to see
        }
    }

    [Fact]
    public async Task Every_metric_runs_on_the_provider_under_test_and_an_empty_database_answers_without_an_error()
    {
        var handle = TestDb.CreateMigrated(_dir);
        _handles.Add(handle);
        var service = new AnalyticsService(TestDb.AnalyticsFactory(handle));
        var w = new AnalyticsWindow(new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), new DateTime(2026, 9, 28, 12, 0, 0, DateTimeKind.Utc))
        { GroupBy = ["workspace", "team", "quarter"], FiscalYearStartMonth = 10 };
        foreach (var m in AnalyticsService.Catalog)
        {
            var rows = await service.RunAsync(m.Id, w);
            Assert.NotNull(rows);   // the statement ran; an empty history gives no rows or a row of zeros, never an error
        }
    }

    [Fact]
    public async Task The_analytics_connection_cannot_write_on_either_provider()
    {
        var handle = TestDb.CreateMigrated(_dir);
        _handles.Add(handle);
        await using var c = await TestDb.AnalyticsFactory(handle).OpenAsync();
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM \"Blockers\"";   // quoted: valid on both, and on Postgres an unquoted name would fail for another reason (no such table)
        var e = Assert.ThrowsAny<Exception>(() => cmd.ExecuteNonQuery());
        Assert.Contains("read", e.Message, StringComparison.OrdinalIgnoreCase);   // "attempt to write a readonly database" / "cannot execute DELETE in a read-only transaction"
    }

    [Fact]
    public async Task The_due_date_maps_read_their_records_on_either_provider()
    {
        var handle = TestDb.CreateMigrated(_dir);
        _handles.Add(handle);
        await using var c = await TestDb.AnalyticsFactory(handle).OpenAsync();
        var scope = new[] { "default" };
        Assert.Equal("{}", await new GateAgeMap().JsonAsync(c, scope, "2026-09-28"));
        Assert.Equal("{}", await new PirDueMap(new ReleaseMgmt.Infrastructure.Reminders.DisplayClock(TimeZoneInfo.Utc), 1).JsonAsync(c, scope));
    }
}
