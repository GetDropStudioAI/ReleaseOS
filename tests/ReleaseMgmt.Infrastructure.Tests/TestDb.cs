using System.Collections.Concurrent;
using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using ReleaseMgmt.Tests.Shared;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Services;

namespace ReleaseMgmt.Infrastructure.Tests;

/// <summary>
/// REOS-225: the one place the Infrastructure tests learn which database they run on (<see cref="TestProvider"/>: SQLite by default, Postgres with <c>REOS_TEST_PROVIDER=Postgres</c> and <c>REOS_PG_DSN</c>).
/// A test holds an opaque <b>handle</b> to one isolated database: on SQLite it is the file path (the string tests always called <c>path</c>), on Postgres it is the database name. Everything provider specific goes through here:
/// <list type="bullet">
/// <item><see cref="Context"/> / <see cref="Factory"/>: a <see cref="ReleaseDbContext"/> over the handle (SQLite with the PRAGMA interceptor, or the Postgres context with the Glob rewriter, the same wiring the host uses).</item>
/// <item><see cref="Open"/> / <see cref="Run"/> / <see cref="Bind"/>: raw SQL, positional <c>?</c> parameters, on either provider.</item>
/// <item><see cref="CreateTemplate"/> / <see cref="CloneTemplate"/>: a migrated, seeded database made once, then cloned per test (a file copy on SQLite, <c>CREATE DATABASE ... TEMPLATE</c> on Postgres, measured in docs/reviews/REOS-225.md).</item>
/// </list>
/// Tests that cannot be provider neutral (they open the file, use a PRAGMA, a SQLite backup or the SQLite migrations) carry <see cref="SqliteOnlyFactAttribute"/> with the reason.
/// </summary>
public static class TestDb
{
    public static bool IsPostgres => TestProvider.IsPostgres;

    private static readonly Lazy<string> AdminCs = new(() => DbSettings.NormalizePostgres(TestProvider.Dsn!));
    private static readonly Lazy<string> AppCs = new(() => DbSettings.NormalizePostgres(TestProvider.AppDsn!));
    private static readonly Lazy<string> HostCs = new(() => DbSettings.NormalizePostgres(TestProvider.HostDsn!));
    private static readonly ConcurrentDictionary<string, byte> Created = new();
    private static int _n;
    private static int _hooked;

    // ---- Postgres plumbing ------------------------------------------------------------------------
    private static NpgsqlConnectionStringBuilder Pg(string db, bool pooling) => new(AdminCs.Value) { Database = db, Pooling = pooling, MaxPoolSize = 6, MinPoolSize = 0, ConnectionIdleLifetime = 3, ConnectionPruningInterval = 1, Timeout = 30 };

    private static NpgsqlConnectionStringBuilder PgRole(string cs, string db, bool pooling) => new(cs) { Database = db, Pooling = pooling, MaxPoolSize = 6, MinPoolSize = 0, ConnectionIdleLifetime = 3, ConnectionPruningInterval = 1, Timeout = 30 };
    private static string AppRoleName => new NpgsqlConnectionStringBuilder(AppCs.Value).Username!;
    private static string HostRoleName => new NpgsqlConnectionStringBuilder(HostCs.Value).Username!;

    private static void Admin(string sql)
    {
        using var c = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(AdminCs.Value) { Pooling = false }.ConnectionString);
        c.Open();
        using var cmd = new NpgsqlCommand(sql, c) { CommandTimeout = 120 };
        cmd.ExecuteNonQuery();
    }

    private static string NewName(string kind)
    {
        if (Interlocked.Exchange(ref _hooked, 1) == 0)
            AppDomain.CurrentDomain.ProcessExit += (_, _) => { foreach (var n in Created.Keys) DropPg(n); };   // best effort; a crash leaves reos_it_<pid>_* behind (psql -c "select datname ..." to find them)
        var name = $"reos_it_{Environment.ProcessId}_{kind}{Interlocked.Increment(ref _n)}";
        Created[name] = 0;
        return name;
    }

    private static void DropPg(string db)
    {
        try { NpgsqlConnection.ClearPool(new NpgsqlConnection(Pg(db, true).ConnectionString)); NpgsqlConnection.ClearPool(new NpgsqlConnection(PgRole(AppCs.Value, db, true).ConnectionString)); NpgsqlConnection.ClearPool(new NpgsqlConnection(PgRole(HostCs.Value, db, true).ConnectionString)); Admin($"DROP DATABASE IF EXISTS \"{db}\" WITH (FORCE)"); }
        catch (NpgsqlException) { /* best effort: nothing else holds this database */ }
        Created.TryRemove(db, out _);
    }

    // ---- handles ----------------------------------------------------------------------------------
    /// <summary>A new empty database with the schema applied and nothing else in it. SQLite: <paramref name="dir"/>/<paramref name="file"/> migrated by EF. Postgres: a new database holding the generated schema.</summary>
    public static string CreateMigrated(string dir, string file = "template.db")
    {
        if (!IsPostgres)
        {
            var path = Path.Combine(dir, file);
            using var ctx = Context(path);
            ctx.Database.Migrate();
            return path;
        }
        var name = NewName("tpl");
        Admin($"CREATE DATABASE \"{name}\" OWNER \"{HostRoleName}\"");   // REOS-229: the host role owns it and applies the schema; the application role is granted its rights
        PgSchemaMigrator.ApplyAsync(PgRole(HostCs.Value, name, false).ConnectionString, RawSql.PostgresSchema, NullLogger.Instance, default, AppRoleName).GetAwaiter().GetResult();
        return name;
    }

    /// <summary>A copy of a template database. SQLite: a file copy into <paramref name="dir"/>. Postgres: <c>CREATE DATABASE ... TEMPLATE</c> (the template must have no open connections: raw ones are not pooled, EF ones are cleared first).</summary>
    public static string CloneTemplate(string template, string dir, string file)
    {
        if (!IsPostgres)
        {
            var path = Path.Combine(dir, file);
            File.Copy(template, path);
            return path;
        }
        foreach (var cs in new[] { AdminCs.Value, AppCs.Value, HostCs.Value }) NpgsqlConnection.ClearPool(new NpgsqlConnection(PgRole(cs, template, true).ConnectionString));
        var name = NewName("c");
        Admin($"CREATE DATABASE \"{name}\" TEMPLATE \"{template}\" OWNER \"{HostRoleName}\"");
        return name;
    }

    /// <summary>Drop one database handle (SQLite files go with their folder).</summary>
    public static void Drop(string handle) { if (IsPostgres) DropPg(handle); }

    public static void DropAll(IEnumerable<string> handles) { foreach (var h in handles) Drop(h); }

    /// <summary>SQLite: close every pooled connection so the folder can be deleted. Postgres: nothing to do (databases are dropped by <see cref="Drop"/>).</summary>
    public static void ReleaseFiles() { if (!IsPostgres) SqliteConnection.ClearAllPools(); }

    // ---- EF ---------------------------------------------------------------------------------------
    public static ReleaseDbContext Context(string handle)
    {
        if (IsPostgres) return Factories.GetOrAdd(handle, h => PostgresContextFactory.Create(Settings(h), unscopedAsHost: true)).CreateDbContext();   // the host's own routing: application role, or the host role for host-wide work
        return new ReleaseDbContext(new DbContextOptionsBuilder<ReleaseDbContext>()
            .UseSqlite($"Data Source={handle};Pooling=False").AddInterceptors(new SqliteConnectionInterceptor()).Options);
    }

    /// <summary>The analytics connection the host would register for a handle (Program.cs): the SQLite read-only file, or the Postgres read-only session (REOS-198).</summary>
    public static ReleaseMgmt.Infrastructure.Analytics.IAnalyticsConnectionFactory AnalyticsFactory(string handle) => IsPostgres
        ? new ReleaseMgmt.Infrastructure.Analytics.PostgresAnalyticsConnectionFactory(Settings(handle).HostConnectionString!)   // REOS-229: the harness reads unscoped (host role); the host registers the application role with the flow's tenant
        : new ReleaseMgmt.Infrastructure.Analytics.SqliteAnalyticsConnectionFactory(handle);

    /// <summary>The host's own provider settings for a handle, for tests that register the database the way the host does (<c>AddReleaseMgmtDb</c>).</summary>
    private static readonly ConcurrentDictionary<string, PostgresContextFactory> Factories = new();

    public static DbSettings Settings(string handle) => IsPostgres ? new DbSettings(DbProvider.Postgres, PgRole(AppCs.Value, handle, true).ConnectionString, PgRole(HostCs.Value, handle, true).ConnectionString, AppRoleName) : new DbSettings(DbProvider.Sqlite, $"Data Source={handle};Pooling=False");

    /// <summary>REOS-229: an open raw connection as the <b>application role</b> (no tenant set): what a query that forgot its tenant looks like.</summary>
    public static NpgsqlConnection AppConnection(string handle) { var c = new NpgsqlConnection(PgRole(AppCs.Value, handle, false).ConnectionString); c.Open(); return c; }

    public static IDbContextFactory<ReleaseDbContext> Factory(string handle) => new HandleFactory(handle);

    private sealed class HandleFactory(string handle) : IDbContextFactory<ReleaseDbContext>
    {
        public ReleaseDbContext CreateDbContext() => Context(handle);
    }

    // ---- raw SQL ----------------------------------------------------------------------------------
    /// <summary>An open raw connection (SQLite with the host's PRAGMAs; Postgres unpooled so a template can be cloned right after).</summary>
    public static DbConnection Open(string handle)
    {
        if (IsPostgres)
        {
            var c = new NpgsqlConnection(Pg(handle, false).ConnectionString);   // the administrator: test setup and assertions read and write every tenant (REOS-229; a test of the application role connects with AppConnection)
            c.Open();
            return c;
        }
        var s = new SqliteConnection($"Data Source={handle};Pooling=False");
        s.Open();
        Run(s, SqliteConnectionInterceptor.Pragmas);
        return s;
    }

    public static void Run(DbConnection c, string sql, params object?[] p) => RawSql.Run(c, sql, p);

    // ---- raw SQL (shared with Api.Tests: tests/Shared/RawSql.cs) -------------------------------------
    /// <summary>For raw commands a test builds itself (<c>cmd.CommandText = TestDb.Sql(sql)</c>): SQLite text unchanged, Postgres with the schema identifiers quoted.</summary>
    public static string Sql(string sql) => RawSql.Sql(sql);

    public static string QuoteIdentifiers(string sql) => RawSql.QuoteIdentifiers(sql);

    /// <summary>Translates positional '?' into named parameters (@p0, @p1 ...): both providers bind them by name.</summary>
    public static void Bind(DbCommand cmd, string sql, object?[] p) => RawSql.Bind(cmd, sql, p);

    /// <summary>
    /// A database rule or constraint failure (SQLite error 19, or a Postgres rule/constraint SQLSTATE), on either provider. <paramref name="text"/> is the exception's own message
    /// (what SQLite tests always matched against) joined with the rule text the host would report, so one <c>Contains</c> works on both.
    /// </summary>
    public static bool IsRuleViolation(Exception e, out string text)
    {
        if (DbRules.TryGetMessage(e, out var rule)) { text = DbAssert.Normalise(e.Message) + " | " + rule; return true; }
        text = e.Message;
        return false;
    }

    /// <summary>The exception <see cref="ThrowsRule"/> returns: its Message carries the rule text of either provider.</summary>
    public sealed class RuleViolation(string message, Exception inner) : Exception(message, inner);

    /// <summary><c>Assert.Throws&lt;SqliteException&gt;</c> that works on both providers: the action must fail with a database rule or constraint error.</summary>
    public static RuleViolation ThrowsRule(Action action)
    {
        try { action(); }
        catch (Exception e) when (IsRuleViolation(e, out var text)) { return new RuleViolation(text, e); }
        throw new Xunit.Sdk.XunitException("Expected a database rule or constraint failure, but the statement succeeded.");
    }
}
