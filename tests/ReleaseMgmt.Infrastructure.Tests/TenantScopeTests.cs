using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Infrastructure.Persistence;

namespace ReleaseMgmt.Infrastructure.Tests;

/// <summary>
/// REOS-199 (D45, D66): the tenant context of a database context. Inside a tenant only its rows are visible and every row written takes it; a write for another tenant
/// is refused before the database (and the tenant triggers refuse it behind that); outside a tenant a row takes its workspace's tenant; in strict mode a context with no
/// tenant, no workspace and no host-wide declaration is refused at creation (the test that fails on any query running without a tenant).
/// </summary>
public sealed class TenantScopeTests(TriggerSuiteFixture fx) : IClassFixture<TriggerSuiteFixture>
{
    private const string T = "2026-12-01T00:00:00Z";

    private sealed class Factory(string path) : IDbContextFactory<ReleaseDbContext>
    {
        public ReleaseDbContext CreateDbContext() => TestDb.Context(path);
    }

    private static object? Scalar(DbConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = TestDb.Sql(sql);
        return cmd.ExecuteScalar();
    }

    private (string Path, Factory Db) Seeded()
    {
        var path = fx.FreshPath();
        using var c = TriggerSuiteFixture.Open(path);
        TriggerSuiteFixture.Run(c, $@"INSERT INTO Tenants(Id,Name,Slug,CreatedAt) VALUES('acme','Acme','acme','{T}');
            INSERT INTO Workspaces(Id,Name,Slug,CreatedAt,TenantId) VALUES('wa','Acme prod','acme-prod','{T}','acme');
            INSERT INTO Teams(Id,Handle,Name) VALUES('td','ops','Default ops');
            INSERT INTO Teams(Id,Handle,Name,WorkspaceId,TenantId) VALUES('ta','ops','Acme ops','wa','acme');");
        return (path, new Factory(path));
    }

    [Fact]
    public async Task Inside_a_tenant_only_its_rows_are_visible_and_found_by_id()
    {
        var (_, f) = Seeded();
        using (TenantScope.Enter("acme"))
        {
            await using var db = f.CreateDbContext();
            Assert.Equal(["ta"], await db.Set<Teams>().Select(t => t.Id).ToListAsync());
            Assert.Null(await db.Set<Teams>().FindAsync("td"));
            Assert.Equal(["wa"], await db.Set<Workspaces>().Select(w => w.Id).ToListAsync());
            Assert.Equal(["acme"], await db.Set<Tenants>().Select(t => t.Id).ToListAsync());
            Assert.DoesNotContain(await db.Set<Users>().ToListAsync(), u => u.TenantId != "acme");
        }
        using (TenantScope.Enter("default"))
        {
            await using var db = f.CreateDbContext();
            Assert.Equal(["td"], await db.Set<Teams>().Select(t => t.Id).ToListAsync());
            Assert.Equal(["default"], await db.Set<Workspaces>().Select(w => w.Id).ToListAsync());
        }
        using (TenantScope.HostWide())
        {
            await using var db = f.CreateDbContext();
            Assert.Equal(2, await db.Set<Teams>().CountAsync());
        }
    }

    [Fact]
    public async Task A_child_row_is_visible_only_through_a_parent_of_its_own_tenant()
    {
        var (path, f) = Seeded();
        using (var c = TriggerSuiteFixture.Open(path))
            TriggerSuiteFixture.Run(c, $@"INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,CreatedAt,UpdatedAt,WorkspaceId,TenantId) VALUES('tra','Acme R1','2026-12-30','{T}','{T}','wa','acme');
                INSERT INTO TrainMilestones(Id,ReleaseTrainId,Name,DueOn) VALUES('ma','tra','UAT','2026-12-10');");
        using (TenantScope.Enter("default"))
        {
            await using var db = f.CreateDbContext();
            Assert.Empty(await db.Set<TrainMilestones>().ToListAsync());   // Acme's milestone, a default-tenant context
            // SQLite: only the query filter hides it. Postgres: row-level security (REOS-229) hides it from the application role whatever the application asks for
            var unfiltered = await db.Set<TrainMilestones>().IgnoreQueryFilters().ToListAsync();
            if (TestDb.IsPostgres) Assert.Empty(unfiltered); else Assert.NotEmpty(unfiltered);
        }
        using (TenantScope.Enter("acme"))
        {
            await using var db = f.CreateDbContext();
            Assert.Single(await db.Set<TrainMilestones>().ToListAsync());
        }
    }

    [Fact]
    public async Task A_row_written_inside_a_tenant_takes_it_and_one_written_for_another_is_refused()
    {
        var (path, f) = Seeded();
        using (TenantScope.Enter("acme"))
        using (WorkspaceScope.Enter("wa"))
        {
            await using var db = f.CreateDbContext();
            db.Set<Teams>().Add(new Teams { Id = "t2", Handle = "sre", Name = "Acme SRE" });   // the entity defaults to the default workspace and tenant
            await db.SaveChangesAsync();
        }
        using (var c = TriggerSuiteFixture.Open(path))
            Assert.Equal("wa|acme", (string)Scalar(c, "SELECT WorkspaceId || '|' || TenantId FROM Teams WHERE Id = 't2'")!);

        using (TenantScope.Enter("acme"))
        {
            await using var db = f.CreateDbContext();
            db.Set<Teams>().Add(new Teams { Id = "t3", Handle = "x", Name = "x", WorkspaceId = "default", TenantId = "default" });
            await Assert.ThrowsAnyAsync<InvalidOperationException>(() => db.SaveChangesAsync());   // WorkspaceBoundary or TenantBoundary: the row is not Acme's
        }
        using (TenantScope.Enter("acme"))
        {
            await using var db = f.CreateDbContext();
            var team = await db.Set<Teams>().SingleAsync(t => t.Id == "ta");
            team.TenantId = "default";
            await Assert.ThrowsAsync<TenantBoundaryException>(() => db.SaveChangesAsync());   // a row never changes tenant
        }
    }

    [Fact]
    public async Task Outside_a_tenant_a_row_takes_the_tenant_of_its_workspace()
    {
        var (path, f) = Seeded();
        using (WorkspaceScope.HostWide())
        {
            await using var db = f.CreateDbContext();
            db.Set<Teams>().Add(new Teams { Id = "t4", Handle = "net", Name = "Acme network", WorkspaceId = "wa" });   // TenantId left at its default
            await db.SaveChangesAsync();
        }
        using var c = TriggerSuiteFixture.Open(path);
        Assert.Equal("acme", (string)Scalar(c, "SELECT TenantId FROM Teams WHERE Id = 't4'")!);
    }

    [Fact]
    public async Task Audit_rows_written_by_triggers_carry_the_workspaces_tenant()
    {
        var (path, _) = Seeded();
        using var c = TriggerSuiteFixture.Open(path);
        TriggerSuiteFixture.Run(c, $@"INSERT INTO Users(Id,Email,DisplayName,Role,TenantId) VALUES('ua','ua@acme.example','Acme RTE','RTE','acme');
            INSERT INTO WorkspaceMembers(WorkspaceId,UserId,Role,AddedAt,TenantId) VALUES('wa','ua','RTE','{T}','acme');
            INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,CreatedAt,UpdatedAt,WorkspaceId,TenantId) VALUES('tra','Acme R1','2026-12-30','{T}','{T}','wa','acme');
            INSERT INTO StageGates(Id,ReleaseTrainId,GateName,SequenceOrder,OffsetDays,DueOn,OwnerUserId,Status,CertifiedByUserId,CertifiedAt,LastChangedByUserId,LastChangedAt) VALUES('ga','tra','Readiness',1,3,'2026-12-27','ua','Certified','ua','{T}','ua','{T}');
            INSERT INTO ChecklistTasks(Id,StageGateId,TaskDescription,OwnerUserId,SequenceOrder,IsCompleted,LastChangedByUserId,LastChangedAt) VALUES('ka','ga','x','ua',1,0,'ua','{T}');");
        Assert.Equal("wa|acme", (string)Scalar(c, "SELECT WorkspaceId || '|' || TenantId FROM AuditEvents WHERE EntityId = 'ga' AND Action = 'Decertified'")!);
    }

    [Fact]
    public async Task Strict_mode_refuses_a_context_with_no_tenant_no_workspace_and_no_host_wide_declaration()
    {
        var (_, f) = Seeded();
        using var strict = TenantScope.OverrideStrict(true);
        Assert.Throws<TenantContextMissingException>(() => f.CreateDbContext());
        using (TenantScope.Enter("acme")) { await using var db = f.CreateDbContext(); Assert.Equal("acme", db.TenantId); }
        using (WorkspaceScope.Enter("wa")) { await using var db = f.CreateDbContext(); Assert.Null(db.TenantId); }   // a workspace names its tenant: the rows it writes are stamped from it
        using (TenantScope.HostWide()) { await using var db = f.CreateDbContext(); Assert.Null(db.TenantId); }
        using (WorkspaceScope.HostWide()) { await using var db = f.CreateDbContext(); Assert.Null(db.TenantId); }
        using var lax = TenantScope.OverrideStrict(false);
        await using var open = f.CreateDbContext();   // a self-hosted install: one tenant, nothing to declare
        Assert.Null(open.TenantId);
        await Task.CompletedTask;
    }
}
