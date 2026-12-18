using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Provisioning;
using ReleaseMgmt.Infrastructure.Residency;

namespace ReleaseMgmt.Infrastructure.Tests.Residency;

/// <summary>
/// REOS-221: a tenant is created with a region (US or EU), the region is stored and never changes, the stack refuses a tenant of the other region, and a new EU tenant's data, backup and log places resolve only
/// inside the EU roots (and a file system walk of the US roots finds nothing of it). The rules behind the column are in tests/reference/test_schema.py (upgrade 037); the configuration audit is
/// <see cref="ResidencyPolicy.AuditTenants"/> (and <c>residency-audit</c> on the CLI). Real directories under a temp root, the migrated database of <see cref="TriggerSuiteFixture"/>.
/// </summary>
public sealed class TenantProvisioningTests(TriggerSuiteFixture fx) : IClassFixture<TriggerSuiteFixture>, IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("reos-prov-").FullName;
    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } }
    private static readonly Actor Operator = new("op");

    private sealed class Factory(string path) : IDbContextFactory<ReleaseDbContext>
    {
        public ReleaseDbContext CreateDbContext() => new(new DbContextOptionsBuilder<ReleaseDbContext>().UseSqlite($"Data Source={path};Pooling=False").AddInterceptors(new SqliteConnectionInterceptor()).Options);
    }

    private ResidencyPolicy Policy(string stack)
    {
        RegionDefinition Def(string id, string zone) => new(id, Dir(id, "data"), Dir(id, "backups"), Dir(id, "logs"), Dir(id, "support"), [zone]);
        return new(true, stack, stack, [Def("us", "us-east-1"), Def("eu", "eu-central-1")], new Dictionary<string, string>(), new(900, 1800));
    }
    private string Dir(string region, string kind) { var p = Path.Combine(_root, region, kind); Directory.CreateDirectory(p); return p; }

    private (TenantProvisioningService Svc, string Db, ResidencyPolicy Policy) Make(string stack, bool enabled = true, bool residency = true)
    {
        var path = fx.FreshPath();
        var time = new FakeTimeProvider(); time.SetUtcNow(DateTimeOffset.Parse("2026-12-18T10:00:00Z", null, System.Globalization.DateTimeStyles.AssumeUniversal));
        var policy = residency ? Policy(stack) : new ResidencyPolicy(false, "", "us", [], new Dictionary<string, string>(), new(900, 1800));
        return (new TenantProvisioningService(new Factory(path), time, new ProvisioningOptions(enabled), policy), path, policy);
    }

    private static string Sql(string path, string sql)
    {
        using var c = TriggerSuiteFixture.Open(path); using var cmd = c.CreateCommand(); cmd.CommandText = sql;
        var v = cmd.ExecuteScalar(); return v is null or DBNull ? "" : Convert.ToString(v)!;
    }
    private static string Fail<T>(ServiceResult<T> r) => r.IsOk ? "(ok)" : string.Join(" | ", r.Failures.Select(f => $"{f.Guard}: {f.Message}"));
    private static IEnumerable<string> Files(string root) => Directory.Exists(root) ? Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories) : [];

    [Fact]
    public async Task A_new_EU_tenant_is_stored_in_eu_and_every_place_it_has_is_inside_the_EU_roots_and_nothing_is_in_the_US_roots()
    {
        var (svc, db, policy) = Make("eu");
        var r = await svc.ProvisionAsync("Acme GmbH", "acme-gmbh", "eu", "admin@acme.example", "Acme Admin", Operator);
        Assert.True(r.IsOk, Fail(r));
        var t = r.Value!;
        Assert.Equal("eu", t.Region);
        Assert.Equal("eu", Sql(db, $"SELECT Region FROM Tenants WHERE Id='{t.Id}'"));
        Assert.Equal(t.Id, Sql(db, "SELECT TenantId FROM Workspaces WHERE Slug='acme-gmbh'"));
        Assert.Equal("RTE", Sql(db, $"SELECT Role FROM WorkspaceMembers WHERE WorkspaceId='{t.WorkspaceId}'"));
        // Tenant/Provision, Workspace/Create, WorkspaceMember/Add, and the release types seeded for the new workspace: all in the new tenant, none in another
        Assert.Equal("3", Sql(db, $"SELECT COUNT(*) FROM AuditEvents WHERE TenantId='{t.Id}' AND EntityType IN ('Tenant','Workspace','WorkspaceMember')"));
        Assert.Equal("0", Sql(db, $"SELECT COUNT(*) FROM AuditEvents WHERE WorkspaceId='{t.WorkspaceId}' AND TenantId<>'{t.Id}'"));
        Assert.Equal("eu", policy.RegionOf(t.Id));
        // data, backups and logs: the folders exist and each is inside the EU root for its kind
        var eu = policy.Region("eu"); var us = policy.Region("us");
        foreach (var kind in new[] { ResidencyKind.Data, ResidencyKind.Backups, ResidencyKind.Logs })
        {
            var p = policy.PathFor(t.Id, kind, "x.bin");
            Assert.True(ResidencyPolicy.IsInside(eu.RootOf(kind), p), $"{kind}: {p}");
            Assert.All(us.Roots, x => Assert.False(ResidencyPolicy.IsInside(x.Root, p)));
            Assert.True(Directory.Exists(t.Places[kind.ToString()]));
        }
        Assert.NotEmpty(Files(eu.DataRoot)); Assert.NotEmpty(Files(eu.BackupRoot)); Assert.NotEmpty(Files(eu.LogRoot));
        Assert.All(us.Roots, x => Assert.Empty(Files(x.Root)));   // the walk of the other region's roots finds nothing: the tenant never touched them
        Assert.Empty(policy.AuditTenants([("default", "us"), (t.Id, "eu")]));
        Assert.Contains(Operator.UserId, Sql(db, $"SELECT ActorUserId FROM AuditEvents WHERE EntityType='Tenant' AND EntityId='{t.Id}'"));
    }

    [Fact]
    public async Task A_US_stack_refuses_an_EU_tenant_and_writes_nothing_and_an_EU_stack_refuses_a_US_one()
    {
        foreach (var (stack, other) in new[] { ("us", "eu"), ("eu", "us") })
        {
            var (svc, db, policy) = Make(stack);
            var before = Sql(db, "SELECT COUNT(*) FROM Tenants");
            var r = await svc.ProvisionAsync("Other", "other-" + other, other, "o@example.com", "O", Operator);
            Assert.False(r.IsOk);
            Assert.Equal(ProvisioningGuards.WrongStack, r.Failures.Single().Guard);
            Assert.Contains($"{other.ToUpperInvariant()} stack", r.Failures.Single().Message);
            Assert.Equal(before, Sql(db, "SELECT COUNT(*) FROM Tenants"));
            Assert.Equal("0", Sql(db, "SELECT COUNT(*) FROM Users WHERE Email='o@example.com'"));
            Assert.All(policy.Regions, x => Assert.All(x.Roots, y => Assert.Empty(Files(y.Root))));
        }
    }

    [Theory]
    [InlineData("apac")] [InlineData("")] [InlineData("EU-West")] [InlineData("us-east-1")]
    public async Task Only_us_and_eu_are_regions(string region)
    {
        var (svc, _, _) = Make("eu");
        var r = await svc.ProvisionAsync("X", "x-tenant", region, "x@example.com", "X", Operator);
        Assert.Equal(ProvisioningGuards.Region, r.Failures.Single().Guard);
    }

    [Fact]
    public async Task Region_is_case_insensitive_on_input_and_stored_lower_case()
    {
        var (svc, db, _) = Make("eu");
        var r = await svc.ProvisionAsync("X", "x-tenant", " EU ", "x@example.com", "X", Operator);
        Assert.True(r.IsOk, Fail(r));
        Assert.Equal("eu", Sql(db, "SELECT Region FROM Tenants WHERE Slug='x-tenant'"));
    }

    [Fact]
    public async Task Provisioning_is_off_until_the_host_switches_it_on()
    {
        var (svc, db, _) = Make("eu", enabled: false);
        var r = await svc.ProvisionAsync("X", "x-tenant", "eu", "x@example.com", "X", Operator);
        Assert.Equal(ProvisioningGuards.Disabled, r.Failures.Single().Guard);
        Assert.Equal("1", Sql(db, "SELECT COUNT(*) FROM Tenants"));
    }

    [Fact]
    public async Task Without_residency_a_tenant_of_either_region_is_created_and_nothing_is_enforced_or_written_to_disk()
    {
        var (svc, db, _) = Make("", residency: false);
        Assert.True((await svc.ProvisionAsync("Us One", "us-one", "us", "u@example.com", "U", Operator)).IsOk);
        var eu = await svc.ProvisionAsync("Eu One", "eu-one", "eu", "e@example.com", "E", Operator);
        Assert.True(eu.IsOk, Fail(eu));
        Assert.False(eu.Value!.ResidencyEnforced); Assert.Empty(eu.Value.Places);
        Assert.Equal("eu", Sql(db, "SELECT Region FROM Tenants WHERE Slug='eu-one'"));
    }

    [Fact]
    public async Task A_taken_short_name_or_email_is_refused_and_creates_nothing()
    {
        var (svc, db, _) = Make("eu");
        Assert.True((await svc.ProvisionAsync("A", "same", "eu", "a@example.com", "A", Operator)).IsOk);
        Assert.Equal(ProvisioningGuards.Taken, (await svc.ProvisionAsync("B", "SAME", "eu", "b@example.com", "B", Operator)).Failures.Single().Guard);
        Assert.Equal(ProvisioningGuards.EmailTaken, (await svc.ProvisionAsync("C", "other", "eu", "A@example.com", "C", Operator)).Failures.Single().Guard);
        Assert.Equal(ProvisioningGuards.Taken, (await svc.ProvisionAsync("D", "default", "eu", "d@example.com", "D", Operator)).Failures.Single().Guard);
        Assert.Equal("2", Sql(db, "SELECT COUNT(*) FROM Tenants"));   // default + the first
    }

    [Fact]
    public async Task A_region_cannot_be_changed_by_anyone_not_even_by_SQL_and_the_service_reports_a_DbRule()
    {
        var (svc, db, _) = Make("eu");
        var id = (await svc.ProvisionAsync("A", "a-tenant", "eu", "a@example.com", "A", Operator)).Value!.Id;
        var ex = Assert.ThrowsAny<Exception>(() => Sql(db, $"UPDATE Tenants SET Region='us' WHERE Id='{id}'"));
        Assert.Contains("fixed at creation", ex.Message);
        Assert.Equal("eu", Sql(db, $"SELECT Region FROM Tenants WHERE Id='{id}'"));
    }

    [Fact]
    public void A_pin_to_another_region_is_refused_never_silently_changed_and_the_same_pin_is_a_no_op()
    {
        var p = Policy("eu");
        p.Pin("acme", "eu"); p.Pin("acme", "eu");
        var ex = Assert.Throws<ResidencyViolationException>(() => p.Pin("acme", "us"));
        Assert.Contains("fixed at creation", ex.Message);
        Assert.Equal("eu", p.RegionOf("acme"));
        Assert.Throws<ResidencyViolationException>(() => p.Pin("acme2", "apac"));
    }

    [Fact]
    public void The_audit_finds_a_US_tenant_in_an_EU_database_and_the_start_up_guard_refuses_it()
    {
        var p = Policy("eu");
        var findings = p.AuditTenants([("default", "us"), ("good-eu", "eu"), ("bad-us", "us"), ("odd", "apac")]);
        Assert.Contains(findings, f => f.Rule == "tenant-in-stack-region" && f.Subject == "Tenants:bad-us");
        Assert.Contains(findings, f => f.Rule == "tenant-region-defined" && f.Subject == "Tenants:odd");
        Assert.DoesNotContain(findings, f => f.Subject.Contains("good-eu") || f.Subject.Contains("default"));
        Assert.Throws<ResidencyViolationException>(() => p.EnforceStoredTenants([("bad-us", "us")]));
        var clean = Policy("eu");
        clean.EnforceStoredTenants([("default", "us"), ("good-eu", "eu")]);   // clean: pinned, no throw
        Assert.Equal("eu", clean.TenantRegions["good-eu"]);
        var cfgPin = new ResidencyPolicy(true, "eu", "eu", Policy("eu").Regions, new Dictionary<string, string> { ["mismatch"] = "us" }, new(900, 1800));
        Assert.Contains(cfgPin.AuditTenants([("mismatch", "eu")]), f => f.Rule == "tenant-pin-matches-row");
    }

    [Fact]
    public async Task The_operator_listing_marks_a_tenant_that_this_stack_must_not_serve()
    {
        var (svc, db, _) = Make("eu");
        Assert.True((await svc.ProvisionAsync("A", "a-tenant", "eu", "a@example.com", "A", Operator)).IsOk);
        // a US tenant that reached this database by a restore or a raw write: the listing says it is not served here
        Sql(db, "INSERT INTO Tenants(Id,Name,Slug,CreatedAt,Region) VALUES('stray','Stray','stray','2026-12-18T10:00:00Z','us')");
        var list = await svc.ListAsync();
        Assert.True(list.Single(t => t.Id == "stray").ServedHere is false);
        Assert.True(list.Single(t => t.Slug == "a-tenant").ServedHere);
    }
}
