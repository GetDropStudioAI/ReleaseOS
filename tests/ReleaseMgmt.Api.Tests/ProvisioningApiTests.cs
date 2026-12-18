using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using static ReleaseMgmt.Api.Tests.LifecycleContractTests;

namespace ReleaseMgmt.Api.Tests;

/// <summary>
/// REOS-221: creating a tenant with a region over HTTP. Only the operator (an administrator of the default tenant) may, the host must have switched it on, the region is US or EU and stored on the row, and no endpoint changes it.
/// The residency rules (a stack refuses the other region's tenant; paths stay in the region) are in tests/ReleaseMgmt.Infrastructure.Tests/Residency/TenantProvisioningTests.cs.
/// </summary>
public class ProvisioningApiTests
{
    private const string T = "2026-12-01T00:00:00Z";
    private static ApiFactory Host(bool enabled = true) => new(settings: new Dictionary<string, string> { ["Provisioning:Enabled"] = enabled ? "true" : "false" });
    private static async Task<JsonElement> Json(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.Clone();
    private static object Body(string slug = "acme-eu", string region = "eu", string email = "boss@acme-eu.example") => new { name = "Acme EU", slug, region, adminEmail = email, adminName = "Boss" };

    [Fact]
    public async Task Only_the_operator_creates_a_tenant_and_nobody_without_a_session_or_an_admin_role_can()
    {
        await using var f = Host();
        var anonymous = f.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync("/api/v1/tenants", Body())).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/v1/tenants")).StatusCode);
        var viewer = await As(f, "Viewer", "viewer@corp.example");
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync("/api/v1/tenants", Body())).StatusCode);
        // an administrator of another tenant is not the operator
        using var started = f.CreateClient();
        Sql(f, $@"INSERT OR IGNORE INTO Tenants(Id,Name,Slug,CreatedAt) VALUES('tn-acme','Acme','acme','{T}');
                 INSERT OR IGNORE INTO Workspaces(Id,Name,Slug,CreatedAt,TenantId) VALUES('w-acme','Acme prod','acme-prod','{T}','tn-acme');
                 INSERT INTO Users(Id,Email,DisplayName,Role,Handle,TenantId) VALUES('u-acme','rte@acme.example','RTE of Acme','RTE','acme-rte','tn-acme');
                 INSERT INTO WorkspaceMembers(WorkspaceId,UserId,Role,AddedAt,TenantId) VALUES('w-acme','u-acme','RTE','{T}','tn-acme');");
        var acme = await As(f, "RTE", "rte@acme.example");
        var refused = await acme.PostAsJsonAsync("/api/v1/tenants", Body());
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal("NotOperator", (await Json(refused)).GetProperty("guard").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await acme.GetAsync("/api/v1/tenants")).StatusCode);
        Assert.False((await Json(await acme.GetAsync("/api/v1/tenants/regions"))).GetProperty("enabled").GetBoolean());
    }

    [Fact]
    public async Task The_operator_creates_an_EU_tenant_and_it_is_listed_with_its_region_and_the_region_form_is_offered()
    {
        await using var f = Host();
        var op = await As(f, "RTE", "operator@corp.example");
        var form = await Json(await op.GetAsync("/api/v1/tenants/regions"));
        Assert.True(form.GetProperty("enabled").GetBoolean());
        Assert.Equal(new[] { "us", "eu" }, form.GetProperty("regions").EnumerateArray().Select(r => r.GetProperty("id").GetString()).ToArray());
        var created = await op.PostAsJsonAsync("/api/v1/tenants", Body());
        Assert.True(created.IsSuccessStatusCode, await created.Content.ReadAsStringAsync());
        var t = await Json(created);
        Assert.Equal("eu", t.GetProperty("region").GetString());
        var list = await Json(await op.GetAsync("/api/v1/tenants"));
        var row = list.EnumerateArray().Single(x => x.GetProperty("slug").GetString() == "acme-eu");
        Assert.Equal("eu", row.GetProperty("region").GetString());
        Assert.True(row.GetProperty("servedHere").GetBoolean());
        Assert.Equal("us", list.EnumerateArray().Single(x => x.GetProperty("slug").GetString() == "default").GetProperty("region").GetString());
        // the tenant's first administrator can sign in, and sees only their own tenant
        var boss = await As(f, "RTE", "boss@acme-eu.example");
        var mine = await Json(await boss.GetAsync("/api/v1/workspaces"));
        Assert.Equal("EU", mine.EnumerateArray().Single().GetProperty("region").GetString());
    }

    [Fact]
    public async Task A_bad_region_a_taken_name_and_a_switched_off_host_are_refused_with_a_reason()
    {
        await using var f = Host();
        var op = await As(f, "RTE", "operator@corp.example");
        foreach (var region in new[] { "apac", "", "EU-West" })
        {
            var r = await op.PostAsJsonAsync("/api/v1/tenants", Body(region: region));
            Assert.Equal(HttpStatusCode.UnprocessableEntity, r.StatusCode);
            Assert.Equal("InvalidRegion", (await Json(r)).GetProperty("guard").GetString());
        }
        Assert.True((await op.PostAsJsonAsync("/api/v1/tenants", Body("dup", "us", "a@dup.example"))).IsSuccessStatusCode);
        Assert.Equal("SlugTaken", (await Json(await op.PostAsJsonAsync("/api/v1/tenants", Body("dup", "us", "b@dup.example")))).GetProperty("guard").GetString());

        await using var off = Host(enabled: false);
        var op2 = await As(off, "RTE", "operator@corp.example");
        var refused = await op2.PostAsJsonAsync("/api/v1/tenants", Body());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        Assert.Equal("ProvisioningDisabled", (await Json(refused)).GetProperty("guard").GetString());
        Assert.False((await Json(await op2.GetAsync("/api/v1/tenants/regions"))).GetProperty("enabled").GetBoolean());
    }

    [Fact]
    public async Task No_endpoint_changes_a_tenants_region_or_deletes_a_tenant()
    {
        await using var f = Host();
        var op = await As(f, "RTE", "operator@corp.example");
        var id = (await Json(await op.PostAsJsonAsync("/api/v1/tenants", Body()))).GetProperty("id").GetString();
        foreach (var m in new[] { HttpMethod.Put, HttpMethod.Patch, HttpMethod.Delete })
            foreach (var url in new[] { $"/api/v1/tenants/{id}", "/api/v1/tenants", $"/api/v1/tenants/{id}/region" })
            {
                using var req = new HttpRequestMessage(m, url) { Content = m == HttpMethod.Delete ? null : JsonContent.Create(new { region = "us" }) };
                Assert.True((await op.SendAsync(req)).StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed, $"{m} {url}");
            }
    }
}
