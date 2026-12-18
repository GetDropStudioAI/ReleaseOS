using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using static ReleaseMgmt.Api.Tests.LifecycleContractTests;

namespace ReleaseMgmt.Api.Tests;

/// <summary>
/// REOS-199 acceptance (D45): the tenant is the signed-in person's own, so a person of tenant Acme reaches nothing of the default tenant, whatever the request names,
/// and a person of the default tenant reaches nothing of Acme. The rows the two tenants share a database with are refused to each other by the query filters, the
/// workspace resolution and, behind them, the tenant triggers (tests/reference and TriggerSuiteTests prove those on every table).
/// </summary>
public class TenantIsolationTests
{
    private const string Acme = "tn-acme";
    private const string WsAcme = "w-acme";
    private const string T = "2026-12-01T00:00:00Z";

    /// <summary>Tenant Acme with one workspace and one person (their account is in the tenant, a member of its workspace only), signed in.</summary>
    private static async Task<HttpClient> InAcme(ApiFactory f, string role, string email)
    {
        using var started = f.CreateClient();   // starts the host, which creates and migrates the database
        Sql(f, $@"INSERT OR IGNORE INTO Tenants(Id,Name,Slug,CreatedAt) VALUES('{Acme}','Acme','acme','{T}');
                 INSERT OR IGNORE INTO Workspaces(Id,Name,Slug,CreatedAt,TenantId) VALUES('{WsAcme}','Acme prod','acme-prod','{T}','{Acme}');
                 INSERT INTO Users(Id,Email,DisplayName,Role,Handle,TenantId) VALUES('u-{role}','{email}','{role} of Acme','{role}','acme-{role.ToLowerInvariant()}','{Acme}');
                 INSERT INTO WorkspaceMembers(WorkspaceId,UserId,Role,AddedAt,TenantId) VALUES('{WsAcme}','u-{role}','{role}','{T}','{Acme}');");
        return await As(f, role, email);
    }

    private static async Task<JsonElement> Json(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.Clone();

    [Fact]
    public async Task The_tenant_is_the_persons_own_and_no_request_value_changes_it()
    {
        await using var f = new ApiFactory();
        var acme = await InAcme(f, "RTE", "rte@acme.example");
        var me = await Json(await acme.GetAsync("/api/v1/me"));
        Assert.Equal(Acme, me.GetProperty("tenantId").GetString());
        Assert.Equal(WsAcme, me.GetProperty("workspaceId").GetString());

        foreach (var attempt in new Action<HttpRequestMessage>[]
        {
            r => r.Headers.Add("X-Tenant", "default"), r => r.Headers.Add("X-Tenant-Id", "default"), r => r.Headers.Add("Tenant", "default"),
            r => r.Headers.Add("Cookie", "reos.tenant=default; tenant=default"),
        })
        {
            var req = new HttpRequestMessage(HttpMethod.Get, "/api/v1/me?tenant=default&tenantId=default");
            attempt(req);
            var again = await Json(await acme.SendAsync(req));
            Assert.Equal(Acme, again.GetProperty("tenantId").GetString());
        }

        var rte = await As(f, "RTE", "rte@default.example");
        var req2 = new HttpRequestMessage(HttpMethod.Get, "/api/v1/me?tenant=" + Acme);
        req2.Headers.Add("X-Tenant", Acme);
        var mine = await Json(await rte.SendAsync(req2));
        Assert.Equal("default", mine.GetProperty("tenantId").GetString());
    }

    [Fact]
    public async Task Naming_a_workspace_of_another_tenant_is_the_same_404_as_one_that_does_not_exist()
    {
        await using var f = new ApiFactory();
        var acme = await InAcme(f, "RTE", "rte@acme.example");
        var rte = await As(f, "RTE", "rte@default.example");
        foreach (var (client, other) in new[] { (acme, "default"), (rte, WsAcme) })
        {
            foreach (var path in new[] { "/api/v1/trains", $"/api/v1/w/{other}/trains" })
            {
                var req = new HttpRequestMessage(HttpMethod.Get, path);
                req.Headers.Add("X-Workspace", other);
                var r = await client.SendAsync(req);
                Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
                Assert.Equal(Auth_WorkspaceNotFound, (await Json(r)).GetProperty("guard").GetString());
            }
            var ghost = new HttpRequestMessage(HttpMethod.Get, "/api/v1/trains");
            ghost.Headers.Add("X-Workspace", "no-such-workspace");
            var gone = await client.SendAsync(ghost);
            Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
        }
    }

    private const string Auth_WorkspaceNotFound = "WorkspaceNotFound";

    [Fact]
    public async Task Lists_and_lookups_show_only_the_tenants_own_rows()
    {
        await using var f = new ApiFactory();
        var rte = await As(f, "RTE", "rte@default.example");
        var gov = await As(f, "GovernanceOfficer", "gov@default.example");
        SeedTrain(f, UserId(f, "rte@default.example"), UserId(f, "gov@default.example"));
        var acme = await InAcme(f, "RTE", "rte@acme.example");
        Sql(f, $@"INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,RiskTier,CreatedAt,UpdatedAt,WorkspaceId,TenantId) VALUES('t-acme','Acme release','2026-12-30','Low','{T}','{T}','{WsAcme}','{Acme}')");

        var acmeTrains = await acme.GetStringAsync("/api/v1/trains");
        Assert.Contains("Acme release", acmeTrains);
        Assert.DoesNotContain("R26.10", acmeTrains);
        Assert.Equal(HttpStatusCode.NotFound, (await acme.GetAsync("/api/v1/trains/t1")).StatusCode);   // the default tenant's train, by id

        var defaultTrains = await rte.GetStringAsync("/api/v1/trains");
        Assert.DoesNotContain("Acme release", defaultTrains);
        Assert.Equal(HttpStatusCode.NotFound, (await rte.GetAsync("/api/v1/trains/t-acme")).StatusCode);

        var workspaces = await acme.GetStringAsync("/api/v1/workspaces");
        Assert.Contains(WsAcme, workspaces);
        Assert.DoesNotContain("\"default\"", workspaces);
        var mine = await rte.GetStringAsync("/api/v1/workspaces");
        Assert.DoesNotContain(WsAcme, mine);

        var acmeUsers = await acme.GetStringAsync("/api/v1/users");
        Assert.Contains("rte@acme.example", acmeUsers);
        Assert.DoesNotContain("default.example", acmeUsers);
        Assert.DoesNotContain("acme.example", await rte.GetStringAsync("/api/v1/users"));
        _ = gov;
    }

    [Fact]
    public async Task A_row_written_in_a_tenant_carries_that_tenant()
    {
        await using var f = new ApiFactory();
        var acme = await InAcme(f, "RTE", "rte@acme.example");
        var r = await acme.PostAsJsonAsync("/api/v1/teams", new { handle = "ops", name = "Acme ops" });
        Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
        Assert.Equal($"{WsAcme}|{Acme}", Scalar(f, "SELECT WorkspaceId || '|' || TenantId FROM Teams WHERE Handle = 'ops'"));
        Assert.Equal(Acme, Scalar(f, "SELECT TenantId FROM AuditEvents WHERE EntityType = 'Team' ORDER BY Id DESC LIMIT 1"));

        var rte = await As(f, "RTE", "rte@default.example");
        var d = await rte.PostAsJsonAsync("/api/v1/teams", new { handle = "ops", name = "Default ops" });   // the same handle: unique per workspace, so per tenant
        Assert.True(d.IsSuccessStatusCode, await d.Content.ReadAsStringAsync());
        Assert.Equal("default|default", Scalar(f, "SELECT WorkspaceId || '|' || TenantId FROM Teams WHERE Name = 'Default ops'"));
    }

    [Fact]
    public async Task A_suspended_tenant_is_refused_and_its_data_is_kept()
    {
        await using var f = new ApiFactory();
        var acme = await InAcme(f, "RTE", "rte@acme.example");
        Assert.Equal(HttpStatusCode.OK, (await acme.GetAsync("/api/v1/me")).StatusCode);
        Sql(f, $"UPDATE Tenants SET Status = 'Suspended' WHERE Id = '{Acme}'");
        var r = await acme.GetAsync("/api/v1/me");
        Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        Assert.Equal("TenantSuspended", (await Json(r)).GetProperty("guard").GetString());
        var rte = await As(f, "RTE", "rte@default.example");
        Assert.Equal(HttpStatusCode.OK, (await rte.GetAsync("/api/v1/me")).StatusCode);   // another tenant is not affected
        Assert.Equal("1", Scalar(f, $"SELECT COUNT(*) FROM Workspaces WHERE TenantId = '{Acme}'"));
    }

    [SqliteOnlyFact("opens the SQLite database file directly (app.db); needs the provider-neutral SQL helper of REOS-225 step 2")]
    public async Task The_database_refuses_a_person_of_one_tenant_in_a_workspace_of_another()
    {
        await using var f = new ApiFactory();
        _ = await As(f, "RTE", "rte@default.example");
        _ = await InAcme(f, "RTE", "rte@acme.example");
        var e = Assert.Throws<SqliteException>(() => Sql(f, $"INSERT INTO WorkspaceMembers(WorkspaceId,UserId,Role,AddedAt,TenantId) VALUES('{WsAcme}','{UserId(f, "rte@default.example")}','RTE','{T}','{Acme}')"));
        Assert.Contains("own tenant", e.Message);
        var e2 = Assert.Throws<SqliteException>(() => Sql(f, $"INSERT INTO Teams(Id,Handle,Name,WorkspaceId) VALUES('tx','x','x','{WsAcme}')"));   // no tenant given: the default is refused for Acme's workspace
        Assert.Contains("must belong to the tenant of its workspace", e2.Message);
    }
}
