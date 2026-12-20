using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Services;

namespace ReleaseMgmt.PostgresSpike.Tests;

/// <summary>REOS-198 step 1, the app-layer seam on the shipped code: the provider switch (<see cref="DbSettings"/>, <see cref="DbRegistration"/>), the Postgres schema path (<see cref="PgSchemaMigrator"/>), and
/// the raw-SQL spots that had no Postgres spelling (<see cref="AuditChainService"/>). The configuration tests need no server.</summary>
public sealed class AppSeamTests(PgFixture fx) : IClassFixture<PgFixture>
{
    private static IConfiguration Cfg(params (string, string?)[] kv) => new ConfigurationBuilder().AddInMemoryCollection(kv.Select(x => new KeyValuePair<string, string?>(x.Item1, x.Item2))).Build();

    [Fact]
    public void Sqlite_is_the_default_and_Postgres_needs_a_connection_string()
    {
        var d = DbSettings.From(Cfg());
        Assert.Equal(DbProvider.Sqlite, d.Provider);
        Assert.Equal("Data Source=data/releasemgmt.db", d.ConnectionString);
        Assert.Equal("Data Source=x.db", DbSettings.From(Cfg(("Db:Path", "x.db"))).ConnectionString);

        var pg = DbSettings.From(Cfg(("Db:Provider", "postgres"), ("Db:Postgres:ConnectionString", "postgresql://u:p%40ss@db.example:6543/reos"), ("Db:Postgres:HostConnectionString", "postgresql://h:hp@db.example:6543/reos")));
        Assert.True(pg.IsPostgres);
        var b = new NpgsqlConnectionStringBuilder(pg.ConnectionString);
        Assert.Equal(("db.example", 6543, "reos", "u", "p@ss"), (b.Host, b.Port, b.Database, b.Username, b.Password));
        Assert.Equal("Host=h;Database=d", DbSettings.From(Cfg(("Db:Provider", "Postgres"), ("Db:Postgres:ConnectionString", "Host=h;Database=d"), ("Db:Postgres:HostConnectionString", "Host=h;Database=d;Username=host"))).ConnectionString);
        // REOS-229: the host role is a separate connection string; a Postgres host without one stops at start
        Assert.Contains("Db:Postgres:HostConnectionString", Assert.Throws<InvalidOperationException>(() => DbSettings.From(Cfg(("Db:Provider", "Postgres"), ("Db:Postgres:ConnectionString", "Host=h;Database=d")))).Message);

        var missing = Assert.Throws<InvalidOperationException>(() => DbSettings.From(Cfg(("Db:Provider", "Postgres"))));
        Assert.Contains("Db:Postgres:ConnectionString", missing.Message);
        Assert.Contains("Db:Provider", Assert.Throws<InvalidOperationException>(() => DbSettings.From(Cfg(("Db:Provider", "Oracle")))).Message);
    }

    [PgFact]
    public async Task AddReleaseMgmtDb_with_Postgres_settings_serves_contexts_with_the_conventions()
    {
        var e = await fx.NewEnvAsync();
        await using var sp = new ServiceCollection().AddReleaseMgmtDb(new DbSettings(DbProvider.Postgres, e.ConnectionString)).BuildServiceProvider();
        var dbf = sp.GetRequiredService<IDbContextFactory<ReleaseDbContext>>();
        await using var db = await dbf.CreateDbContextAsync();
        Assert.True(db.Database.IsNpgsql());
        Assert.Equal(5, await db.Set<Users>().CountAsync());
        Assert.False((await db.Set<ChecklistTasks>().SingleAsync(t => t.Id == "k1")).IsCompleted);   // the bool convention (0/1 bigint)
        Assert.Single(await db.Set<Workspaces>().Where(w => w.Id == "default").ToListAsync());
    }

    [PgFact]
    public async Task The_generated_schema_applies_once_to_an_empty_database_and_is_then_a_no_op()
    {
        var name = "reos_seam_" + Guid.NewGuid().ToString("N")[..8];
        await using var admin = new NpgsqlConnection(PgFixture.Dsn);
        await admin.OpenAsync();
        await PgFixture.ExecAsync(admin, $"CREATE DATABASE \"{name}\"");
        try
        {
            var cs = PgFixture.For(name).ConnectionString;
            var ddl = PgSchemaMigrator.LoadSchema(Cfg());   // runs tools/gen_pg_schema.py from the repository
            Assert.True(await PgSchemaMigrator.ApplyAsync(cs, ddl, NullLogger.Instance));
            Assert.False(await PgSchemaMigrator.ApplyAsync(cs, ddl, NullLogger.Instance));

            await using var c = new NpgsqlConnection(cs);
            await c.OpenAsync();
            Assert.True(Convert.ToInt64(await Scalar(c, "SELECT count(*) FROM pg_trigger WHERE NOT tgisinternal")) >= 500);   // the schema's rules, one trigger each
            Assert.Equal(1L, Convert.ToInt64(await Scalar(c, "SELECT count(*) FROM \"Workspaces\" WHERE \"Id\" = 'default'")));
            Assert.Equal(1L, Convert.ToInt64(await Scalar(c, $"SELECT count(*) FROM \"{PgSchemaMigrator.MarkerTable}\"")));

            // forward-only, fail fast: another schema is refused with the reason, and the database is left as it was
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => PgSchemaMigrator.ApplyAsync(cs, ddl + "\n-- a later build", NullLogger.Instance));
            Assert.Contains("forward-only", ex.Message);   // REOS-230: the refusal now also names Db:Postgres:Upgrade
        }
        finally { await PgFixture.ExecAsync(admin, $"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE)"); }
    }

    [PgFact]
    public async Task The_schema_is_refused_over_a_database_that_has_release_tables_but_no_marker()
    {
        var e = await fx.NewEnvAsync();   // built from the generated schema directly, so no marker
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => PgSchemaMigrator.ApplyAsync(e.ConnectionString, "SELECT 1;", NullLogger.Instance));
        Assert.Contains("no __ReosSchema marker", ex.Message);
    }

    private static async Task<object?> Scalar(NpgsqlConnection c, string sql) { await using var cmd = new NpgsqlCommand(sql, c); return await cmd.ExecuteScalarAsync(); }

    /// <summary>AuditChainService seals and verifies through the provider-neutral SQL (quoted identifiers, @parameters, the advisory-lock transaction in place of BEGIN IMMEDIATE). The Id-order versus
    /// commit-order hazard of the spike's AuditChainTests is REOS-197's and is not closed here.</summary>
    [PgFact]
    public async Task Audit_chain_seals_and_verifies_on_Postgres()
    {
        var e = await fx.NewEnvAsync();
        for (var i = 0; i < 5; i++)
            e.Sql("INSERT INTO \"AuditEvents\"(\"OccurredAt\",\"ActorUserId\",\"EntityType\",\"EntityId\",\"Action\",\"WorkspaceId\") VALUES('2026-10-20T14:00:00Z','rte','Probe',$1,'Write','default')", $"p{i}");
        e.Sql("INSERT INTO \"AuditEvents\"(\"OccurredAt\",\"EntityType\",\"EntityId\",\"Action\",\"WorkspaceId\") VALUES('2026-10-20T14:00:00Z','Backup','b','Run',NULL)");   // the host-wide chain
        var svc = new AuditChainService(e.Db, e.Time, Cfg(("Audit:Seal:BatchSize", "10")));

        Assert.Equal(6, await svc.SealPendingAsync());
        Assert.Equal(0, await svc.SealPendingAsync());
        var all = await svc.VerifyAllAsync();
        Assert.Equal(["*", "default"], all.Select(v => v.ChainId).Order(StringComparer.Ordinal));
        Assert.All(all, v => Assert.Equal("Verified", v.Status));
        Assert.Equal(5, all.Single(v => v.ChainId == "default").SealedRows);
        Assert.Equal("Verified", (await new AuditQueryService(e.Db).IntegrityAsync(e.Time, chain: svc, recheck: true)).Status);

        // a second batch continues the chain from the head
        e.Sql("INSERT INTO \"AuditEvents\"(\"OccurredAt\",\"ActorUserId\",\"EntityType\",\"EntityId\",\"Action\",\"WorkspaceId\") VALUES('2026-10-20T14:00:01Z','rte','Probe','p9','Write','default')");
        Assert.Equal(1, await svc.SealPendingAsync());
        Assert.Equal(6, (await svc.VerifyChainAsync_ForTest("default")).SealedRows);
    }

    /// <summary>The "name already taken" checks of the services are <c>Name == x</c> over COLLATE NOCASE columns. On Postgres those are citext, but Npgsql sends the parameter as text and <c>citext = text</c> is
    /// case-SENSITIVE, so the model types the parameters citext (<see cref="SchemaSql.NoCaseColumns"/>). Found by the Api tests (ClientNameTaken came back as DbRule).</summary>
    [PgFact]
    public async Task Equality_over_NOCASE_columns_is_case_insensitive_through_EF_on_Postgres()
    {
        var e = await fx.NewEnvAsync();
        e.Sql("INSERT INTO \"Clients\"(\"Id\",\"Name\",\"Segment\",\"CreatedAt\",\"WorkspaceId\") VALUES('c1','Acme Bank','Standard','2026-10-20T14:00:00Z','default')");
        await using var db = e.Db.CreateDbContext();
        Assert.True(await db.Set<Clients>().AnyAsync(c => c.Name == "ACME bank"));
        Assert.False(await db.Set<Clients>().AnyAsync(c => c.Name == "ACME bank 2"));
    }

    /// <summary>The model's citext list (parsed from db/schema.sql) is exactly the set of citext columns the generated schema creates, so neither can drift from the other.</summary>
    [PgFact]
    public async Task The_model_types_exactly_the_generated_citext_columns_as_citext()
    {
        var e = await fx.NewEnvAsync();
        var inDb = e.Query("SELECT table_name, column_name FROM information_schema.columns WHERE table_schema = 'public' AND udt_name = 'citext'").Select(r => ((string)r[0]!, (string)r[1]!)).Order().ToList();
        Assert.NotEmpty(inDb);
        Assert.Equal(inDb, SchemaSql.NoCaseColumns().Order().ToList());
    }

    /// <summary>Raw statements that touch no real table, written the way the shipped SQL is, run on both providers' syntax: the AiAllowance upsert (<c>ON CONFLICT … DO NOTHING</c> with quoted names).</summary>
    [PgFact]
    public async Task Allowance_period_upsert_is_idempotent_on_Postgres()
    {
        var e = await fx.NewEnvAsync();
        await using var db = e.Db.CreateDbContext();
        Task<int> Insert(string id) => db.Database.ExecuteSqlInterpolatedAsync(
            $"""
             INSERT INTO "AiAllowancePeriods" ("Id", "WorkspaceId", "TenantId", "PeriodStart", "PeriodEnd", "IncludedMicroUsd", "SoftCapPercent", "ChatSharePercent", "OpenedAt", "LastChangedAt")
             VALUES ({id}, 'default', COALESCE((SELECT "TenantId" FROM "Workspaces" WHERE "Id" = 'default'), 'default'), '2026-10-01', '2026-11-01', 1000, 80, 50, '2026-10-20T14:00:00Z', '2026-10-20T14:00:00Z')
             ON CONFLICT("WorkspaceId", "PeriodStart") DO NOTHING
             """);
        Assert.Equal(1, await Insert("a1"));
        Assert.Equal(0, await Insert("a2"));
    }
}

internal static class AuditChainServiceTestExtensions
{
    public static async Task<ChainVerification> VerifyChainAsync_ForTest(this AuditChainService svc, string chain) => (await svc.VerifyAllAsync()).Single(v => v.ChainId == chain);
}
