using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using static ReleaseMgmt.Api.Tests.LifecycleContractTests;

namespace ReleaseMgmt.Api.Tests;

/// <summary>
/// REOS-205: tenant export, deletion and offboarding over HTTP. Everything is Admin and about the caller's own tenant; there is no endpoint that deletes (a deletion is a recorded request the queue carries out
/// later); legal holds are the operator's (an administrator of the default tenant) and 403 for everyone else; nothing is reachable anonymously. The rules are in tests/ReleaseMgmt.Infrastructure.Tests/OffboardingTests.cs.
/// </summary>
public class OffboardingApiTests
{
    private const string T = "2026-12-01T00:00:00Z";
    private static ApiFactory Host(bool enabled = true) => new(settings: new Dictionary<string, string> { ["Offboarding:Enabled"] = enabled ? "true" : "false", ["Jobs:PollSeconds"] = "1", ["Offboarding:RetentionDays"] = "30" });
    private static async Task<JsonElement> Json(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.Clone();

    private static async Task<HttpClient> InAcme(ApiFactory f, string role, string email)
    {
        using var started = f.CreateClient();
        Sql(f, $@"INSERT OR IGNORE INTO Tenants(Id,Name,Slug,CreatedAt) VALUES('tn-acme','Acme','acme','{T}');
                 INSERT OR IGNORE INTO Workspaces(Id,Name,Slug,CreatedAt,TenantId) VALUES('w-acme','Acme prod','acme-prod','{T}','tn-acme');
                 INSERT INTO Users(Id,Email,DisplayName,Role,Handle,TenantId) VALUES('u-{role}','{email}','{role} of Acme','{role}','acme-{role.ToLowerInvariant()}','tn-acme');
                 INSERT INTO WorkspaceMembers(WorkspaceId,UserId,Role,AddedAt,TenantId) VALUES('w-acme','u-{role}','{role}','{T}','tn-acme');");
        return await As(f, role, email);
    }

    private static async Task<HttpResponseMessage> Send(HttpClient c, HttpMethod m, string url, object? body = null, int? ifMatch = null)
    {
        using var req = new HttpRequestMessage(m, url) { Content = m == HttpMethod.Get ? null : JsonContent.Create(body ?? new { }) };
        if (ifMatch is int v) req.Headers.IfMatch.Add(new EntityTagHeaderValue($"\"{v}\""));
        return await c.SendAsync(req);
    }

    private static readonly (HttpMethod Method, string Url)[] All =
    [
        (HttpMethod.Get, "/api/v1/offboarding"), (HttpMethod.Post, "/api/v1/offboarding"), (HttpMethod.Post, "/api/v1/offboarding/steps/billing-settled:complete"), (HttpMethod.Post, "/api/v1/offboarding:cancel"),
        (HttpMethod.Post, "/api/v1/offboarding/deletion-request"), (HttpMethod.Post, "/api/v1/offboarding/exports"), (HttpMethod.Get, "/api/v1/offboarding/exports/x/file"),
        (HttpMethod.Get, "/api/v1/operator/tenants/tn-acme/legal-holds"), (HttpMethod.Post, "/api/v1/operator/tenants/tn-acme/legal-holds"), (HttpMethod.Post, "/api/v1/operator/tenants/tn-acme/legal-holds/h:release"),
    ];

    [Fact]
    public async Task Nothing_here_is_reachable_without_signing_in_or_as_anyone_but_an_administrator()
    {
        await using var f = Host();
        var anonymous = f.CreateClient();
        foreach (var (m, url) in All) Assert.True((await Send(anonymous, m, url)).StatusCode == HttpStatusCode.Unauthorized, $"anonymous {m} {url}");
        foreach (var role in new[] { "Viewer", "GovernanceOfficer" })
        {
            var c = await InAcme(f, role, $"{role.ToLowerInvariant()}@acme.example");
            foreach (var (m, url) in All) Assert.True((await Send(c, m, url)).StatusCode == HttpStatusCode.Forbidden, $"{role} {m} {url}");
        }
    }

    [Fact]
    public async Task There_is_no_way_to_delete_a_tenant_by_request_and_a_deletion_is_not_triggerable_before_it_is_due()
    {
        await using var f = Host();
        var rte = await InAcme(f, "RTE", "rte@acme.example");
        foreach (var url in new[] { "/api/v1/offboarding", "/api/v1/offboarding/delete", "/api/v1/offboarding:delete", "/api/v1/tenant", "/api/v1/tenants/tn-acme", "/api/v1/offboarding/deletion-request" })
            foreach (var m in new[] { HttpMethod.Delete, HttpMethod.Put, HttpMethod.Patch })
                Assert.True((await Send(rte, m, url)).StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed, $"{m} {url}");
        foreach (var url in new[] { "/api/v1/offboarding/delete", "/api/v1/offboarding:delete-now" })
            Assert.True((await Send(rte, HttpMethod.Post, url)).StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed, url);
    }

    [Fact]
    public async Task Switched_off_by_default_the_summary_says_so_and_every_action_is_refused_with_a_reason()
    {
        await using var f = Host(enabled: false);
        var rte = await InAcme(f, "RTE", "rte@acme.example");
        var s = await Json(await rte.GetAsync("/api/v1/offboarding"));
        Assert.False(s.GetProperty("enabled").GetBoolean());
        var open = await Send(rte, HttpMethod.Post, "/api/v1/offboarding", new { reason = "x" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, open.StatusCode); Assert.Equal("OffboardingDisabled", (await Json(open)).GetProperty("guard").GetString());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Send(rte, HttpMethod.Post, "/api/v1/offboarding/exports")).StatusCode);
    }

    [Fact]
    public async Task The_tenant_is_the_signed_in_persons_own_the_default_tenant_cannot_be_offboarded_and_holds_are_the_operators()
    {
        await using var f = Host();
        var acme = await InAcme(f, "RTE", "rte@acme.example");
        var op = await As(f, "RTE", "operator@default.example");
        // no header, query value or body names a tenant
        using (var req = new HttpRequestMessage(HttpMethod.Get, "/api/v1/offboarding?tenant=default&tenantId=default")) { req.Headers.Add("X-Tenant", "default"); Assert.Equal("tn-acme", (await Json(await acme.SendAsync(req))).GetProperty("tenantId").GetString()); }
        // the default tenant is never offboarded
        var refused = await Send(op, HttpMethod.Post, "/api/v1/offboarding", new { });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode); Assert.Equal("OffboardingDefaultTenant", (await Json(refused)).GetProperty("guard").GetString());
        // the tenant that is leaving cannot place or list holds on itself
        foreach (var (m, url) in All.Where(a => a.Url.Contains("/operator/")))
        {
            var r = await Send(acme, m, url, new { scope = "All", reference = "x", reason = "y" });
            Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode); Assert.Equal("NotOperator", (await Json(r)).GetProperty("guard").GetString());
        }
        // the operator places, lists and releases (If-Match); the tenant sees only that a hold applies
        var placed = await Send(op, HttpMethod.Post, "/api/v1/operator/tenants/tn-acme/legal-holds", new { scope = "All", reference = "CASE-1", reason = "Inquiry" });
        Assert.Equal(HttpStatusCode.OK, placed.StatusCode); var hold = await Json(placed);
        var listed = await Json(await op.GetAsync("/api/v1/operator/tenants/tn-acme/legal-holds")); Assert.Equal("CASE-1", listed[0].GetProperty("reference").GetString());
        var seen = (await Json(await acme.GetAsync("/api/v1/offboarding"))).GetProperty("holds")[0];
        Assert.Equal("All", seen.GetProperty("scope").GetString()); Assert.Equal(JsonValueKind.Null, seen.GetProperty("reference").ValueKind);
        var stale = await Send(op, HttpMethod.Post, $"/api/v1/operator/tenants/tn-acme/legal-holds/{hold.GetProperty("id").GetString()}:release", new { }, ifMatch: 7);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var released = await Send(op, HttpMethod.Post, $"/api/v1/operator/tenants/tn-acme/legal-holds/{hold.GetProperty("id").GetString()}:release", new { note = "closed" }, ifMatch: 1);
        Assert.Equal(HttpStatusCode.OK, released.StatusCode); Assert.Equal("Released", (await Json(released)).GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await Send(op, HttpMethod.Post, "/api/v1/operator/tenants/nobody/legal-holds", new { scope = "All", reference = "x", reason = "y" })).StatusCode);
    }

    [SqliteOnlyFact("by design: the tenant export reads the SQLite database and answers 501 NotSupportedOnProvider on Postgres (Q-224d)")]
    public async Task Open_export_check_download_confirm_and_record_a_deletion_request_end_to_end_with_the_data_still_there_until_it_is_due()
    {
        await using var f = Host();
        var rte = await InAcme(f, "RTE", "rte@acme.example");
        Assert.Equal(HttpStatusCode.OK, (await Send(rte, HttpMethod.Post, "/api/v1/offboarding", new { reason = "Moving on" })).StatusCode);
        var accepted = await Send(rte, HttpMethod.Post, "/api/v1/offboarding/exports"); Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        var id = (await Json(accepted)).GetProperty("id").GetString()!;
        JsonElement export = default;
        for (var i = 0; i < 60; i++)
        {
            export = (await Json(await rte.GetAsync("/api/v1/offboarding"))).GetProperty("exports").EnumerateArray().Single(e => e.GetProperty("id").GetString() == id);
            if (export.GetProperty("status").GetString() is "Done" or "Failed") break;
            await Task.Delay(500);
        }
        Assert.True(export.GetProperty("status").GetString() == "Done", export.ToString());
        Assert.False(string.IsNullOrEmpty(export.GetProperty("verifyOutcome").GetString()));
        var file = await rte.GetAsync($"/api/v1/offboarding/exports/{id}/file");
        Assert.Equal(HttpStatusCode.OK, file.StatusCode); Assert.Equal("application/zip", file.Content.Headers.ContentType!.MediaType);
        Assert.Equal(export.GetProperty("archiveSha256").GetString(), file.Headers.GetValues("X-Content-SHA256").Single());
        Assert.Equal(export.GetProperty("archiveSha256").GetString(), Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(await file.Content.ReadAsByteArrayAsync())));
        // the checklist, then a recorded request (a typed confirmation is needed)
        foreach (var k in new[] { "integrations-disconnected", "billing-settled" }) Assert.Equal(HttpStatusCode.OK, (await Send(rte, HttpMethod.Post, $"/api/v1/offboarding/steps/{k}:complete", new { note = "ok" })).StatusCode);
        var wrong = await Send(rte, HttpMethod.Post, "/api/v1/offboarding/deletion-request", new { confirmation = "wrong" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, wrong.StatusCode); Assert.Equal("OffboardingConfirmation", (await Json(wrong)).GetProperty("guard").GetString());
        var ok = await Send(rte, HttpMethod.Post, "/api/v1/offboarding/deletion-request", new { confirmation = "acme" });
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var cur = (await Json(ok)).GetProperty("current"); Assert.Equal("DeletionRequested", cur.GetProperty("status").GetString());
        Assert.False(string.IsNullOrEmpty(cur.GetProperty("deleteNotBefore").GetString()));
        await Task.Delay(3000);                                                                                        // the worker is running: it must NOT delete early
        Assert.Equal("1", Scalar(f, "SELECT count(*) FROM Users WHERE TenantId='tn-acme'")); Assert.Equal("DeletionRequested", Scalar(f, "SELECT Status FROM TenantOffboardings"));
        Assert.Equal("0", Scalar(f, "SELECT count(*) FROM TenantDeletionCertificates"));
        Assert.Equal(HttpStatusCode.OK, (await Send(rte, HttpMethod.Post, "/api/v1/offboarding:cancel")).StatusCode);   // and it can still be canceled
    }
}
