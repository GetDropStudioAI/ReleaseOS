using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Infrastructure.Persistence;

namespace ReleaseMgmt.Infrastructure.Tests;

/// <summary>
/// REOS-229: the tenant row-level-security policies are in use by the app, not only proven in the oracle (tests/reference/test_rls.py). On Postgres the application role (no BYPASSRLS) runs every
/// context; <see cref="PgTenantConnectionInterceptor"/> and <see cref="PgTenantTransactionInterceptor"/> tell the database whose transaction it is; the host role (BYPASSRLS) serves host-wide flows only.
/// SQLite has no row-level security (its filters, stamping and triggers hold the tenant, TenantScopeTests), so each test returns at once there.
/// </summary>
public sealed class TenantRlsRuntimeTests(TriggerSuiteFixture fx) : IClassFixture<TriggerSuiteFixture>
{
    private const string T = "2026-12-01T00:00:00Z";
    private const string NoTenant = "RE002";

    /// <summary>The host's own factory wiring: an unscoped flow gets the application role and no tenant (the harness factory would give it the host role).</summary>
    private static PostgresContextFactory HostFactory(string db) => PostgresContextFactory.Create(TestDb.Settings(db));

    private string Seeded()
    {
        var db = fx.FreshPath();
        using var c = TriggerSuiteFixture.Open(db);
        TriggerSuiteFixture.Run(c, $@"INSERT INTO Tenants(Id,Name,Slug,CreatedAt) VALUES('acme','Acme','acme','{T}');
            INSERT INTO Workspaces(Id,Name,Slug,CreatedAt,TenantId) VALUES('wa','Acme prod','acme-prod','{T}','acme');
            INSERT INTO Teams(Id,Handle,Name) VALUES('td','ops','Default ops');
            INSERT INTO Teams(Id,Handle,Name,WorkspaceId,TenantId) VALUES('ta','ops','Acme ops','wa','acme');
            INSERT INTO Users(Id,Email,DisplayName,Role,TenantId) VALUES('ua','a@acme.test','Acme RTE','RTE','acme');");
        return db;
    }

    private static async Task<string> CurrentUser(ReleaseDbContext db) =>
        await db.Database.SqlQueryRaw<string>("SELECT current_user AS \"Value\"").SingleAsync();

    private static async Task<string?> SqlState(Func<Task> action)
    {
        try { await action(); return null; }
        catch (Exception e) { return (e as PostgresException ?? e.InnerException as PostgresException)?.SqlState ?? e.GetType().Name; }
    }

    [Fact]
    public async Task The_application_and_host_roles_are_what_the_docs_say()
    {
        if (!TestDb.IsPostgres) return;
        var db = Seeded();
        await using var c = (NpgsqlConnection)TestDb.Open(db);
        await using var cmd = new NpgsqlCommand("SELECT rolname, rolsuper, rolbypassrls FROM pg_roles WHERE rolname IN (@a, @h) ORDER BY rolname", c);
        cmd.Parameters.AddWithValue("a", TestDb.Settings(db).ApplicationRole);
        cmd.Parameters.AddWithValue("h", new NpgsqlConnectionStringBuilder(TestDb.Settings(db).HostConnectionString).Username!);
        await using var r = await cmd.ExecuteReaderAsync();
        var roles = new Dictionary<string, (bool Super, bool Bypass)>();
        while (await r.ReadAsync()) roles[r.GetString(0)] = (r.GetBoolean(1), r.GetBoolean(2));
        Assert.Equal(2, roles.Count);
        Assert.False(roles[TestDb.Settings(db).ApplicationRole].Super);
        Assert.False(roles[TestDb.Settings(db).ApplicationRole].Bypass);   // the application role is held by the policies
        Assert.True(roles[new NpgsqlConnectionStringBuilder(TestDb.Settings(db).HostConnectionString).Username!].Bypass);
    }

    [Fact]
    public async Task A_request_with_no_tenant_fails_with_RE002_and_does_not_quietly_return_nothing()
    {
        if (!TestDb.IsPostgres) return;
        var db = Seeded();
        // 1. the application role on a raw connection, nothing set
        await using (var c = TestDb.AppConnection(db))
        {
            await using var cmd = new NpgsqlCommand("SELECT count(*) FROM \"Teams\"", c);
            Assert.Equal(NoTenant, await SqlState(async () => await cmd.ExecuteScalarAsync()));
        }
        // 2. the host's own factory: a flow that entered no tenant, no workspace and did not declare itself host-wide
        await using (var ctx = HostFactory(db).CreateDbContext())
        {
            Assert.Equal(NoTenant, await SqlState(async () => await ctx.Set<Teams>().CountAsync()));
            Assert.Equal(NoTenant, await SqlState(async () => await ctx.Set<Users>().IgnoreQueryFilters().ToListAsync()));   // forgetting the filter changes nothing
        }
        // 3. a write with no tenant is refused too, and a transaction does not help
        await using (var ctx = HostFactory(db).CreateDbContext())
        {
            ctx.Set<Teams>().Add(new Teams { Id = "tx", Handle = "tx", Name = "x" });
            Assert.Equal(NoTenant, await SqlState(async () => await ctx.SaveChangesAsync()));
        }
        // 4. a workspace that names no tenant (it does not exist) resolves to none: RE002, never a guess
        using (WorkspaceScope.Enter("no-such-workspace"))
        {
            await using var ctx = HostFactory(db).CreateDbContext();
            Assert.Equal(NoTenant, await SqlState(async () => await ctx.Set<Teams>().CountAsync()));
        }
    }

    [Fact]
    public async Task A_cross_tenant_read_returns_nothing_even_when_the_application_forgets_its_filter()
    {
        if (!TestDb.IsPostgres) return;
        var db = Seeded();
        var f = HostFactory(db);
        using (TenantScope.Enter("default"))
        {
            await using var ctx = f.CreateDbContext();
            Assert.Equal(TestDb.Settings(db).ApplicationRole, await CurrentUser(ctx));
            Assert.Equal(["td"], await ctx.Set<Teams>().IgnoreQueryFilters().Select(t => t.Id).ToListAsync());   // no filter, no WHERE: the database holds the line
            Assert.Null(await ctx.Set<Teams>().IgnoreQueryFilters().FirstOrDefaultAsync(t => t.Id == "ta"));   // another tenant's row, asked for by id
            Assert.Empty(await ctx.Set<Workspaces>().IgnoreQueryFilters().Where(w => w.Id == "wa").ToListAsync());
            Assert.DoesNotContain(await ctx.Set<Users>().IgnoreQueryFilters().ToListAsync(), u => u.Id == "ua");
            Assert.Equal(["default"], await ctx.Set<Tenants>().IgnoreQueryFilters().Select(t => t.Id).ToListAsync());
        }
        using (TenantScope.Enter("acme"))
        {
            await using var ctx = f.CreateDbContext();
            Assert.Equal(["ta"], await ctx.Set<Teams>().IgnoreQueryFilters().Select(t => t.Id).ToListAsync());
        }
    }

    [Fact]
    public async Task A_row_cannot_be_written_for_another_tenant_and_another_tenants_row_cannot_be_changed()
    {
        if (!TestDb.IsPostgres) return;
        var db = Seeded();
        var f = HostFactory(db);
        using (TenantScope.Enter("default"))
        {
            await using var add = f.CreateDbContext();
            add.Set<Teams>().Add(new Teams { Id = "tz", Handle = "tz", Name = "Planted", TenantId = "acme" });
            Assert.NotNull(await SqlState(async () => await add.SaveChangesAsync()));   // WITH CHECK (or the tenant trigger behind it)
            Assert.Equal(0, await ExecuteUpdate(f, "UPDATE \"Teams\" SET \"Name\" = 'hijacked' WHERE \"Id\" = 'ta'"));   // invisible, so zero rows, not an error
        }
        await using var c = (NpgsqlConnection)TestDb.Open(db);
        await using var cmd = new NpgsqlCommand("SELECT \"Name\" FROM \"Teams\" WHERE \"Id\" = 'ta'", c);
        Assert.Equal("Acme ops", await cmd.ExecuteScalarAsync());
    }

    private static async Task<int> ExecuteUpdate(PostgresContextFactory f, string sql)
    {
        await using var ctx = f.CreateDbContext();
        return await ctx.Database.ExecuteSqlRawAsync(sql);
    }

    [Fact]
    public async Task The_tenant_is_set_per_transaction_and_a_pooled_connection_never_carries_it_to_the_next_flow()
    {
        if (!TestDb.IsPostgres) return;
        var db = Seeded();
        var f = HostFactory(db);
        using (TenantScope.Enter("acme"))
        {
            await using var ctx = f.CreateDbContext();
            await using var tx = await ctx.Database.BeginTransactionAsync();
            Assert.Equal("acme", await ctx.Database.SqlQueryRaw<string>("SELECT current_setting('app.tenant_id') AS \"Value\"").SingleAsync());
            await tx.CommitAsync();
        }
        // the same pool, many flows, none with a tenant: none may see the previous one's
        for (var i = 0; i < 12; i++)
        {
            await using var ctx = f.CreateDbContext();
            Assert.Equal(NoTenant, await SqlState(async () => await ctx.Set<Teams>().CountAsync()));
        }
    }

    [Fact]
    public async Task A_background_pass_inside_a_workspace_runs_in_that_workspaces_tenant_and_the_outer_loop_runs_as_the_host_role()
    {
        if (!TestDb.IsPostgres) return;
        var db = Seeded();
        var f = HostFactory(db);
        using (TenantScope.HostWide())
        {
            await using (var outer = f.CreateDbContext())
            {
                Assert.Equal(new NpgsqlConnectionStringBuilder(TestDb.Settings(db).HostConnectionString).Username, await CurrentUser(outer));
                Assert.Equal(2, await outer.Set<Workspaces>().IgnoreQueryFilters().CountAsync());   // the outer loop lists every tenant's workspaces
            }
            using (WorkspaceScope.Enter("wa"))   // per workspace: no tenant named, the workspace's is resolved
            {
                await using var inner = f.CreateDbContext();
                Assert.Equal(TestDb.Settings(db).ApplicationRole, await CurrentUser(inner));
                Assert.Equal(["ta"], await inner.Set<Teams>().IgnoreQueryFilters().Select(t => t.Id).ToListAsync());
            }
        }
    }

    [Fact]
    public async Task The_sign_in_lookup_before_a_tenant_is_known_goes_through_the_host_role()
    {
        if (!TestDb.IsPostgres) return;
        var db = Seeded();
        var f = HostFactory(db);
        using (TenantScope.HostWide())
        {
            await using var ctx = f.CreateDbContext();
            Assert.Equal("acme", await ctx.Set<Users>().IgnoreQueryFilters().Where(u => u.Email == "a@acme.test").Select(u => u.TenantId).SingleAsync());
        }
        // the same lookup from the application role with no tenant is refused: that is why the sign-in path declares itself host-wide
        await using var app = f.CreateDbContext();
        Assert.Equal(NoTenant, await SqlState(async () => await app.Set<Users>().IgnoreQueryFilters().Where(u => u.Email == "a@acme.test").ToListAsync()));
    }
}
