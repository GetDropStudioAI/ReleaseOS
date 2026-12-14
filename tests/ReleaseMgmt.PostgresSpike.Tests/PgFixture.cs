using System.Diagnostics;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Services;

namespace ReleaseMgmt.PostgresSpike.Tests;

/// <summary>[Fact] that skips itself when no Postgres server is configured (REOS_PG_DSN, the variable the REOS-195 oracle workflow already sets).</summary>
public sealed class PgFactAttribute : FactAttribute
{
    public PgFactAttribute() { if (PgFixture.Dsn is null) Skip = "REOS_PG_DSN is not set: this spike needs a Postgres 16 server (see docs/proposals/postgres-ef-spike-findings.md)"; }
}

/// <summary>[Theory] that skips itself when no Postgres server is configured.</summary>
public sealed class PgTheoryAttribute : TheoryAttribute
{
    public PgTheoryAttribute() { if (PgFixture.Dsn is null) Skip = "REOS_PG_DSN is not set: this spike needs a Postgres 16 server (see docs/proposals/postgres-ef-spike-findings.md)"; }
}

/// <summary>The spike's Npgsql context. Everything the SQLite build gets for free from the provider is spelled out here, so the list of conventions IS the finding:
/// <list type="bullet">
/// <item><c>bool</c>: schema.sql (and the generated Postgres schema) keep booleans as 0/1 integers; Npgsql would send <c>boolean</c>.</item>
/// </list>
/// <c>int</c> needs nothing: the generated schema types every INTEGER as <c>bigint</c>, and Npgsql reads int8 into the entities' <c>int</c> properties and writes int4 parameters into them (probed, see ProviderTests).
/// Timestamps and dates need nothing new: <see cref="AppDbContext"/>'s UtcTextConverter / DateTextConverter produce text, and the column is text.</summary>
public sealed class PgReleaseDbContext(DbContextOptions options) : ReleaseDbContext(options)
{
    protected override void ConfigureConventions(ModelConfigurationBuilder b)
    {
        base.ConfigureConventions(b);
        b.Properties<bool>().HaveConversion<BoolToZeroOneConverter<long>>();
    }

    protected override void OnModelCreating(ModelBuilder mb)
    {
        base.OnModelCreating(mb);
        mb.HasDbFunction(typeof(PgFunctions).GetMethod(nameof(PgFunctions.Glob))!).HasName(PgGlob.Name);
    }
}

/// <summary>The name of the Postgres function that stands in for SQLite's <c>X GLOB P</c>: <c>app_glob(val, pat)</c>, which <c>tools/gen_pg_schema.py</c> already emits into the generated schema
/// (the translated triggers use it). <c>PgGlobTests</c> compares it with SQLite's own <c>glob()</c>.</summary>
public static class PgGlob
{
    public const string Name = "app_glob";
}

/// <summary>The Postgres twin of <c>EF.Functions.Glob</c> (a SQLite-only method with seven call sites in the shipped services): a plain static method mapped to the SQL function <c>app_glob</c>.</summary>
public static class PgFunctions
{
    public static bool Glob(string? matchExpression, string? pattern) => throw new NotSupportedException("translated to app_glob(...) by EF; not callable client-side");
}

/// <summary>Rewrites every <c>EF.Functions.Glob(value, pattern)</c> in a query to <see cref="PgFunctions.Glob"/> before EF translates it. A <c>IQueryExpressionInterceptor</c> (public EF API):
/// the shape the provider seam can take in the app, shown here without touching shipped code.</summary>
public sealed class PgGlobRewriter : IQueryExpressionInterceptor
{
    private static readonly System.Reflection.MethodInfo Sqlite = typeof(SqliteDbFunctionsExtensions).GetMethod(nameof(SqliteDbFunctionsExtensions.Glob), [typeof(DbFunctions), typeof(string), typeof(string)])!;
    private static readonly System.Reflection.MethodInfo Pg = typeof(PgFunctions).GetMethod(nameof(PgFunctions.Glob))!;

    public Expression QueryCompilationStarting(Expression queryExpression, QueryExpressionEventData eventData) => new Visitor().Visit(queryExpression);

    private sealed class Visitor : ExpressionVisitor
    {
        protected override Expression VisitMethodCall(MethodCallExpression node) =>
            node.Method == Sqlite ? Expression.Call(Pg, Visit(node.Arguments[1]), Visit(node.Arguments[2])) : base.VisitMethodCall(node);
    }
}

/// <summary>The same context with NO Postgres conventions: what you get by swapping UseSqlite for UseNpgsql and changing nothing else.</summary>
public sealed class PgNaiveContext(DbContextOptions options) : ReleaseDbContext(options);

public sealed class PgFixture : IAsyncLifetime
{
    /// <summary>Npgsql connection string for the admin database, from REOS_PG_DSN (a postgresql:// URL, as the Python oracle takes it, or an Npgsql key=value string).</summary>
    public static string? Dsn { get; } = Parse(Environment.GetEnvironmentVariable("REOS_PG_DSN"));

    private static string? Parse(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        if (!s.StartsWith("postgres", StringComparison.OrdinalIgnoreCase)) return s;
        var u = new Uri(s);
        var b = new NpgsqlConnectionStringBuilder { Host = u.Host, Port = u.Port > 0 ? u.Port : 5432, Database = u.AbsolutePath.Trim('/'), Pooling = false };
        if (!string.IsNullOrEmpty(u.UserInfo)) { var p = u.UserInfo.Split(':', 2); b.Username = Uri.UnescapeDataString(p[0]); if (p.Length > 1) b.Password = Uri.UnescapeDataString(p[1]); }
        return b.ConnectionString;
    }

    public const string Now = "2026-10-20T14:00:00Z";
    private readonly string _template, _schemaTemplate;
    public PgFixture() { var tag = Guid.NewGuid().ToString("N")[..8]; _template = "reos_spike_tpl_" + tag; _schemaTemplate = "reos_spike_bare_" + tag; }
    private readonly List<string> _created = [];
    private int _n;

    public static string RepoRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "ReleaseMgmt.sln"))) return d.FullName;
        throw new InvalidOperationException("repository root not found");
    }

    /// <summary>The Postgres schema as REOS-195's generator derives it from db/schema.sql (never committed; db/schema.sql is untouched).</summary>
    public static string GenerateSchema()
    {
        var psi = new ProcessStartInfo("python3", $"\"{Path.Combine(RepoRoot(), "tools", "gen_pg_schema.py")}\"") { RedirectStandardOutput = true, RedirectStandardError = true };
        using var p = Process.Start(psi)!;
        var sql = p.StandardOutput.ReadToEnd();
        var err = p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0) throw new InvalidOperationException("gen_pg_schema.py failed: " + err);
        return sql;
    }

    public static NpgsqlConnectionStringBuilder For(string db) => new(Dsn!) { Database = db, Pooling = false };

    public async Task InitializeAsync()
    {
        if (Dsn is null) return;
        await using var admin = new NpgsqlConnection(Dsn);
        await admin.OpenAsync();
        // two templates: the bare schema (what the shipped migrations give an empty SQLite file: schema.sql's own seed rows only), and that plus the trigger suite's seed
        await ExecAsync(admin, $"CREATE DATABASE \"{_schemaTemplate}\"");
        _created.Add(_schemaTemplate);
        await using (var c = new NpgsqlConnection(For(_schemaTemplate).ConnectionString))
        {
            await c.OpenAsync();
            await ExecAsync(c, GenerateSchema());   // Npgsql runs the whole multi-statement script, $f$ / $fn$ bodies included (MigrationTests proves it)
        }
        await ExecAsync(admin, $"CREATE DATABASE \"{_template}\" TEMPLATE \"{_schemaTemplate}\"");
        _created.Add(_template);
        await using var s = new NpgsqlConnection(For(_template).ConnectionString);
        await s.OpenAsync();
        await ExecAsync(s, Seed);
    }

    public async Task DisposeAsync()
    {
        if (Dsn is null) return;
        await using var admin = new NpgsqlConnection(Dsn);
        await admin.OpenAsync();
        foreach (var db in _created) await ExecAsync(admin, $"DROP DATABASE IF EXISTS \"{db}\" WITH (FORCE)");
    }

    public static async Task ExecAsync(NpgsqlConnection c, string sql)
    {
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>The trigger suite's seed (rte/rm/gov1/gov2/dev, train t1, gates g1 Code Freeze + g2 Compliance), written with quoted identifiers.</summary>
    public const string Seed = $@"
        INSERT INTO ""Users""(""Id"",""Email"",""DisplayName"",""Role"") VALUES
          ('rte','rte@x.com','Rae T.','RTE'),('rm','rm@x.com','Rel Mgr','ReleaseManager'),('gov1','g1@x.com','Gov One','GovernanceOfficer'),
          ('gov2','g2@x.com','Gov Two','GovernanceOfficer'),('dev','dev@x.com','Dev','Viewer');
        INSERT INTO ""ReleaseTrains""(""Id"",""Title"",""TargetReleaseDate"",""RiskTier"",""CreatedAt"",""UpdatedAt"") VALUES('t1','R26.10','2026-10-30','High','{Now}','{Now}');
        INSERT INTO ""BundledProducts""(""Id"",""ReleaseTrainId"",""ProductName"",""VersionTag"",""ProjectCode"") VALUES('p1','t1','Payments API','4.5.0','PAY'),('p2','t1','Card Portal','2.1.0','CRD');
        INSERT INTO ""StageGates""(""Id"",""ReleaseTrainId"",""GateName"",""GateClass"",""SequenceOrder"",""OffsetDays"",""DueOn"",""RequiredBeforeStatus"",""OwnerUserId"",""Status"",""LastChangedByUserId"") VALUES
          ('g1','t1','Code Freeze','Standard',1,5,'2026-10-23','Gated','rte','Pending','rte'),
          ('g2','t1','Compliance Sign-off','Compliance',2,2,'2026-10-28','Executing','gov1','InProgress','gov1');
        INSERT INTO ""ChecklistTasks""(""Id"",""StageGateId"",""TaskDescription"",""OwnerUserId"",""SequenceOrder"") VALUES('k1','g1','Tag repos','rte',1),('k2','g2','SOX evidence uploaded','gov1',1);
        INSERT INTO ""RunbookSteps""(""Id"",""ReleaseTrainId"",""BundledProductId"",""StepCode"",""Section"",""Title"",""OwnerUserId"",""PlannedStartAt"",""PlannedDurationMin"") VALUES
          ('s1','t1','p1','R-001','PreCheck','Health check','rte','2026-10-30T02:00:00Z',10),('s2','t1','p1','R-002','Deploy','Deploy Payments API','rte','2026-10-30T02:10:00Z',30);
        INSERT INTO ""StepDependencies""(""StepId"",""DependsOnStepId"") VALUES('s2','s1');
        INSERT INTO ""WorkspaceMembers""(""WorkspaceId"",""UserId"",""Role"",""AddedAt"") SELECT 'default', ""Id"", ""Role"", '{Now}' FROM ""Users"";";

    /// <summary>A fresh database cloned from the seeded template (CREATE DATABASE … TEMPLATE: milliseconds, and every test is isolated).</summary>
    public Task<PgEnv> NewEnvAsync(string? connectionOptions = null) => CloneAsync(_template, connectionOptions);

    /// <summary>A fresh database with the schema and nothing else: the Postgres twin of "a migrated empty database" for scenarios that insert their own users and trains.</summary>
    public Task<PgEnv> NewEmptyEnvAsync(string? connectionOptions = null) => CloneAsync(_schemaTemplate, connectionOptions);

    private async Task<PgEnv> CloneAsync(string template, string? connectionOptions)
    {
        var name = $"{_template}_{Interlocked.Increment(ref _n)}";
        await using (var admin = new NpgsqlConnection(Dsn))
        {
            await admin.OpenAsync();
            await ExecAsync(admin, $"CREATE DATABASE \"{name}\" TEMPLATE \"{template}\"");
        }
        lock (_created) _created.Add(name);
        return new PgEnv(For(name).ConnectionString + (connectionOptions is null ? "" : ";" + connectionOptions));
    }
}

public sealed class PgFactory<TContext>(string cs) : IDbContextFactory<ReleaseDbContext> where TContext : ReleaseDbContext
{
    private static readonly PgGlobRewriter GlobRewriter = new();
    private static DbContextOptions<TContext> Options(string cs) => new DbContextOptionsBuilder<TContext>().UseNpgsql(cs).AddInterceptors(GlobRewriter).Options;

    public ReleaseDbContext CreateDbContext() =>
        (ReleaseDbContext)Activator.CreateInstance(typeof(TContext), Options(cs))!;
}

public sealed class PgEnv(string cs)
{
    public string ConnectionString { get; } = cs;
    public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 10, 20, 14, 0, 0, TimeSpan.Zero));
    public IDbContextFactory<ReleaseDbContext> Db { get; } = new PgFactory<PgReleaseDbContext>(cs);
    public TrainLifecycleService Trains => new(Db, Time);
    public GateService Gates => new(Db, Time);
    public WaiverService Waivers => new(Db, Time);
    public TaskService Tasks => new(Db, Time);
    public BaselineService Baselines => new(Db, Time);
    public ScheduleService Schedule => new(Db, Time);

    public NpgsqlConnection Open() { var c = new NpgsqlConnection(ConnectionString); c.Open(); return c; }

    public void Sql(string sql, params object?[] p) { using var c = Open(); using var cmd = Cmd(c, sql, p); cmd.ExecuteNonQuery(); }

    public List<object?[]> Query(string sql, params object?[] p)
    {
        using var c = Open();
        using var cmd = Cmd(c, sql, p);
        using var r = cmd.ExecuteReader();
        var rows = new List<object?[]>();
        while (r.Read()) { var row = new object?[r.FieldCount]; r.GetValues(row!); rows.Add(row.Select(v => v is DBNull ? null : v).ToArray()); }
        return rows;
    }

    public long Count(string sql, params object?[] p) => Convert.ToInt64(Query(sql, p)[0][0]);
    public object? Scalar(string sql, params object?[] p) => Query(sql, p).Single()[0];

    private static NpgsqlCommand Cmd(NpgsqlConnection c, string sql, object?[] p)
    {
        var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var v in p) cmd.Parameters.Add(new NpgsqlParameter { Value = v ?? DBNull.Value });
        return cmd;
    }
}
