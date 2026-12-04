using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ReleaseMgmt.Domain.Secrets;
using ReleaseMgmt.Domain.Services;
using static ReleaseMgmt.Api.Tests.LifecycleContractTests;

namespace ReleaseMgmt.Api.Tests;

/// <summary>
/// REOS-202 step 3: the operator API of per-tenant secrets. The role matrix classifies every route (Admin: RTE and Release Manager); the tenant is the signed-in person's own and cannot be named; a stale
/// version is 409 with the current row; a shred without the typed slug or a reason is 422 and destroys nothing; the service's exceptions are 404 and 422, never 500; and no response, however many
/// are collected, carries a wrapped key, a data key or a secret.
/// </summary>
public class TenantSecretsApiTests
{
    private const string Acme = "tn-acme", WsAcme = "w-acme", T = "2026-12-01T00:00:00Z";
    private const string Canary = "CANARY-TENANT-SECRET-7f3a9c1e-DoNotLogMe";

    private static async Task<JsonElement> Json(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.Clone();

    private static async Task<HttpClient> InAcme(ApiFactory f, string role, string email)
    {
        using var started = f.CreateClient();
        Sql(f, $@"INSERT OR IGNORE INTO Tenants(Id,Name,Slug,CreatedAt) VALUES('{Acme}','Acme','acme','{T}');
                 INSERT OR IGNORE INTO Workspaces(Id,Name,Slug,CreatedAt,TenantId) VALUES('{WsAcme}','Acme prod','acme-prod','{T}','{Acme}');
                 INSERT OR IGNORE INTO Users(Id,Email,DisplayName,Role,Handle,TenantId) VALUES('u-{role}-acme','{email}','{role} of Acme','{role}','acme-{role.ToLowerInvariant()}','{Acme}');
                 INSERT OR IGNORE INTO WorkspaceMembers(WorkspaceId,UserId,Role,AddedAt,TenantId) VALUES('{WsAcme}','u-{role}-acme','{role}','{T}','{Acme}');");
        return await As(f, role, email);
    }

    private static Task<HttpResponseMessage> Post(HttpClient c, string url, object? body = null, string? ifMatch = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body ?? new { }) };
        if (ifMatch is not null) req.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        return c.SendAsync(req);
    }

    private static ITenantKeyService Keys(ApiFactory f) => f.Services.GetRequiredService<ITenantKeyService>();

    [Fact]
    public async Task Only_RTE_and_Release_Manager_pass_and_nobody_signed_out()
    {
        await using var f = new ApiFactory();
        var viewer = await As(f, "Viewer", "v@x.com"); var gov = await As(f, "GovernanceOfficer", "g@x.com"); var rm = await As(f, "ReleaseManager", "rm@x.com");
        using var anon = f.CreateClient();
        foreach (var url in new[] { "/api/v1/tenant-secrets/keys", "/api/v1/tenant-secrets/access-log" })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync(url)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await gov.GetAsync(url)).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync(url)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await rm.GetAsync(url)).StatusCode);
        }
        foreach (var op in new[] { "rotate", "rewrap", "sweep", "shred" })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await Post(viewer, $"/api/v1/tenant-secrets/keys:{op}", new { confirmSlug = "default", reason = "x" }, "1")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await Post(gov, $"/api/v1/tenant-secrets/keys:{op}", new { confirmSlug = "default", reason = "x" }, "1")).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await Post(anon, $"/api/v1/tenant-secrets/keys:{op}", new { confirmSlug = "default", reason = "x" }, "1")).StatusCode);
        }
        Assert.Equal("0", Scalar(f, "SELECT COUNT(*) FROM TenantKeys"));   // the refused calls changed nothing
    }

    [Fact]
    public async Task The_tenant_is_the_persons_own_so_each_tenant_sees_only_its_own_keys_and_log()
    {
        await using var f = new ApiFactory();
        var acme = await InAcme(f, "RTE", "rte@acme.example");
        var rte = await As(f, "RTE", "rte@default.example");
        var def = await Keys(f).EnsureKeyAsync("default"); var ac = await Keys(f).EnsureKeyAsync(Acme);

        var mine = await Json(await acme.GetAsync("/api/v1/tenant-secrets/keys?tenant=default&tenantId=default"));   // a request value changes nothing
        Assert.Equal(Acme, mine.GetProperty("tenant").GetProperty("id").GetString());
        Assert.Equal("acme", mine.GetProperty("tenant").GetProperty("slug").GetString());
        Assert.Equal("Local", mine.GetProperty("provider").GetString());
        var rows = mine.GetProperty("keys").EnumerateArray().ToList();
        Assert.Single(rows);
        Assert.Equal(ac.Id, rows[0].GetProperty("id").GetString());
        Assert.Equal("Active", rows[0].GetProperty("status").GetString());
        Assert.Equal(1, rows[0].GetProperty("keyVersion").GetInt32());
        Assert.Equal("Local", rows[0].GetProperty("providerKind").GetString());
        Assert.True(rows[0].TryGetProperty("kekVersion", out _) && rows[0].TryGetProperty("createdAt", out _) && rows[0].TryGetProperty("rewrappedAt", out _));

        var theirs = await Json(await rte.GetAsync("/api/v1/tenant-secrets/keys"));
        Assert.Equal("default", theirs.GetProperty("tenant").GetProperty("id").GetString());
        Assert.Equal(def.Id, theirs.GetProperty("keys").EnumerateArray().Single().GetProperty("id").GetString());

        // Acme rotates: only Acme's key moves.
        var rot = await Post(acme, "/api/v1/tenant-secrets/keys:rotate", ifMatch: rows[0].GetProperty("version").GetInt32().ToString());
        Assert.Equal(HttpStatusCode.OK, rot.StatusCode);
        Assert.Equal("1", Scalar(f, "SELECT COUNT(*) FROM TenantKeys WHERE TenantId='default'"));
        Assert.Equal("2", Scalar(f, $"SELECT COUNT(*) FROM TenantKeys WHERE TenantId='{Acme}'"));

        // The access log is the tenant's own, names only.
        var log = await Json(await acme.GetAsync("/api/v1/tenant-secrets/access-log?limit=10"));
        Assert.NotEmpty(log.EnumerateArray());
        foreach (var e in log.EnumerateArray()) Assert.Equal("tenant-key", e.GetProperty("secretName").GetString());
        Assert.Contains(log.EnumerateArray(), e => e.GetProperty("operation").GetString() == "Rotate" && e.GetProperty("outcome").GetString() == "Ok" && e.GetProperty("actorUserId").GetString() == UserId(f, "rte@acme.example"));
        Assert.Equal(HttpStatusCode.BadRequest, (await acme.GetAsync("/api/v1/tenant-secrets/access-log?limit=0")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await acme.GetAsync("/api/v1/tenant-secrets/access-log?limit=9999")).StatusCode);
    }

    [Fact]
    public async Task A_stale_version_is_409_with_the_current_row_and_a_current_one_rotates_with_audit_and_actor()
    {
        await using var f = new ApiFactory();
        var rte = await As(f, "RTE", "rte@x.com");
        var first = await Keys(f).EnsureKeyAsync("default");

        var stale = await Post(rte, "/api/v1/tenant-secrets/keys:rotate", ifMatch: (first.Version + 5).ToString());
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var body = await Json(stale);
        Assert.Equal(first.Id, body.GetProperty("current").GetProperty("id").GetString());
        Assert.Equal(first.Version, body.GetProperty("current").GetProperty("version").GetInt32());
        Assert.Equal("1", Scalar(f, "SELECT COUNT(*) FROM TenantKeys"));

        var ok = await Post(rte, "/api/v1/tenant-secrets/keys:rotate", ifMatch: first.Version.ToString());
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var now = await Json(ok);
        Assert.Equal(2, now.GetProperty("keyVersion").GetInt32());
        Assert.Equal("Active", now.GetProperty("status").GetString());
        Assert.Equal("Retired", Scalar(f, "SELECT Status FROM TenantKeys WHERE KeyVersion=1"));
        var uid = UserId(f, "rte@x.com");
        Assert.Equal("1", Scalar(f, $"SELECT COUNT(*) FROM AuditEvents WHERE EntityType='TenantKey' AND Action='Rotated' AND ActorUserId='{uid}'"));
        Assert.Equal("1", Scalar(f, $"SELECT COUNT(*) FROM SecretAccessLog WHERE Operation='Rotate' AND Outcome='Ok' AND ActorUserId='{uid}'"));
        Assert.Equal(uid, Scalar(f, "SELECT LastChangedByUserId FROM TenantKeys WHERE KeyVersion=2"));
    }

    [Fact]
    public async Task Rewrap_and_sweep_are_audited_and_the_sweep_moves_the_secrets_still_under_the_old_key()
    {
        await using var f = new ApiFactory();
        var rte = await As(f, "RTE", "rte@x.com");
        Assert.Equal(HttpStatusCode.OK, (await rte.PutAsJsonAsync("/api/v1/connectors/Jira", new { baseUrl = "https://acme.atlassian.net" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await rte.PutAsJsonAsync("/api/v1/connectors/Jira/credentials", new { kind = "ApiToken", username = "u@x.com", secret = Canary })).StatusCode);

        var rw = await Post(rte, "/api/v1/tenant-secrets/keys:rewrap");
        Assert.Equal(HttpStatusCode.OK, rw.StatusCode);
        var rws = await Json(rw);
        Assert.Equal(1, rws.GetProperty("keysRewrapped").GetInt32());
        Assert.True(rws.GetProperty("kekVersion").GetInt32() >= 2);
        Assert.Equal("1", Scalar(f, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='TenantKey' AND Action='Rewrapped'"));

        Assert.Equal(HttpStatusCode.OK, (await Post(rte, "/api/v1/tenant-secrets/keys:rotate", ifMatch: (await Json(await rte.GetAsync("/api/v1/tenant-secrets/keys"))).GetProperty("keys").EnumerateArray().Single().GetProperty("version").GetInt32().ToString())).StatusCode);
        var sweep = await Post(rte, "/api/v1/tenant-secrets/keys:sweep");
        Assert.Equal(HttpStatusCode.OK, sweep.StatusCode);
        Assert.Equal(1, (await Json(sweep)).GetProperty("reencrypted").GetInt32());
        var again = await Json(await Post(rte, "/api/v1/tenant-secrets/keys:sweep"));
        Assert.Equal(0, again.GetProperty("reencrypted").GetInt32());   // nothing left under the old key
        var uid = UserId(f, "rte@x.com");
        Assert.Equal("2", Scalar(f, $"SELECT COUNT(*) FROM AuditEvents WHERE EntityType='TenantKeys' AND Action='Swept' AND ActorUserId='{uid}'"));
        Assert.Contains("\"reencrypted\":1", Scalar(f, "SELECT AfterJson FROM AuditEvents WHERE Action='Swept' ORDER BY OccurredAt, Id LIMIT 1"));
        Assert.NotEqual("0", Scalar(f, $"SELECT COUNT(*) FROM SecretAccessLog WHERE SecretName='tenant-secrets' AND Operation='Rotate' AND ActorUserId='{uid}'"));
    }

    [Fact]
    public async Task A_shred_without_the_typed_slug_or_a_reason_is_422_and_destroys_nothing_and_with_both_it_is_final()
    {
        await using var f = new ApiFactory();
        var acme = await InAcme(f, "RTE", "rte@acme.example");
        await Keys(f).EnsureKeyAsync(Acme);

        foreach (var (slug, reason, guard) in new[] { ("", "leaving", "SlugMismatch"), ("default", "leaving", "SlugMismatch"), ("acme", "", "ReasonRequired"), ("acme", "   ", "ReasonRequired") })
        {
            var r = await Post(acme, "/api/v1/tenant-secrets/keys:shred", new { confirmSlug = slug, reason });
            Assert.Equal(HttpStatusCode.UnprocessableEntity, r.StatusCode);
            var j = await Json(r);
            Assert.Equal(guard, j.GetProperty("guard").GetString());
            Assert.False(string.IsNullOrWhiteSpace(j.GetProperty("message").GetString()));
        }
        var tooLong = await Post(acme, "/api/v1/tenant-secrets/keys:shred", new { confirmSlug = "acme", reason = new string('x', 501) });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, tooLong.StatusCode);
        Assert.Equal("FieldTooLong", (await Json(tooLong)).GetProperty("guard").GetString());
        var empty = await acme.PostAsync("/api/v1/tenant-secrets/keys:shred", JsonContent.Create(new { }));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, empty.StatusCode);
        Assert.Equal("Active", Scalar(f, $"SELECT Status FROM TenantKeys WHERE TenantId='{Acme}'"));

        var done = await Post(acme, "/api/v1/tenant-secrets/keys:shred", new { confirmSlug = "ACME", reason = "Customer left; contract ended" });
        Assert.Equal(HttpStatusCode.OK, done.StatusCode);
        Assert.Equal(1, (await Json(done)).GetProperty("keysDestroyed").GetInt32());
        Assert.Equal("Destroyed", Scalar(f, $"SELECT Status FROM TenantKeys WHERE TenantId='{Acme}'"));
        Assert.Equal("", Scalar(f, $"SELECT WrappedDataKey FROM TenantKeys WHERE TenantId='{Acme}'"));
        var uid = UserId(f, "rte@acme.example");
        Assert.Equal("1", Scalar(f, $"SELECT COUNT(*) FROM AuditEvents WHERE EntityType='TenantKeys' AND Action='Shredded' AND ActorUserId='{uid}'"));
        Assert.Equal("2", Scalar(f, $"SELECT COUNT(*) FROM SecretAccessLog WHERE Operation='Shred' AND Outcome='Denied' AND TenantId='{Acme}' AND ActorUserId='{uid}'"));   // each wrong slug is logged (a missing reason is refused first, before anything is logged)
        Assert.Equal("1", Scalar(f, $"SELECT COUNT(*) FROM SecretAccessLog WHERE Operation='Shred' AND Outcome='Ok' AND TenantId='{Acme}' AND ActorUserId='{uid}'"));

        // Final: the status shows Destroyed, a second shred has nothing to destroy, rotating is refused readably.
        var status = await Json(await acme.GetAsync("/api/v1/tenant-secrets/keys"));
        Assert.Equal("Destroyed", status.GetProperty("keys").EnumerateArray().Single().GetProperty("status").GetString());
        Assert.Equal("NothingToShred", (await Json(await Post(acme, "/api/v1/tenant-secrets/keys:shred", new { confirmSlug = "acme", reason = "again" }))).GetProperty("guard").GetString());
        var rot = await Post(acme, "/api/v1/tenant-secrets/keys:rotate", ifMatch: "1");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, rot.StatusCode);
        Assert.Equal("TenantKeyDestroyed", (await Json(rot)).GetProperty("guard").GetString());
    }

    private sealed class Throwing(Exception ex) : ITenantKeyService
    {
        public Task<TenantKeyInfo> EnsureKeyAsync(string tenantId, Actor? actor = null, CancellationToken ct = default) => throw ex;
        public Task<ServiceResult<TenantKeyInfo>> RotateDataKeyAsync(string tenantId, Actor? actor = null, int? ifMatch = null, CancellationToken ct = default) => throw ex;
        public Task<ServiceResult<RewrapSummary>> RewrapAsync(string tenantId, Actor? actor = null, CancellationToken ct = default) => throw ex;
        public Task<ServiceResult<RewrapSummary>> RewrapAllAsync(Actor? actor = null, CancellationToken ct = default) => throw ex;
        public Task<ServiceResult<ShredResult>> ShredAsync(string tenantId, string confirmSlug, string reason, Actor actor, CancellationToken ct = default) => throw ex;
        public Task<IReadOnlyList<TenantKeyInfo>> ListKeysAsync(string tenantId, CancellationToken ct = default) => throw ex;
    }

    [Fact]
    public async Task The_services_exceptions_are_404_and_422_never_500_and_say_nothing_secret()
    {
        foreach (var (ex, status, guard) in new (Exception, HttpStatusCode, string)[]
        {
            (new SecretTenantMismatchException("The tenant keys of another tenant cannot be used from here"), HttpStatusCode.NotFound, "NotFound"),
            (new TenantKeyDestroyedException("default"), HttpStatusCode.UnprocessableEntity, "TenantKeyDestroyed"),
            (new SecretUnreadableException(SecretUnreadableReason.KeyRingChanged, "The tenant key cannot be unwrapped: the key ring changed"), HttpStatusCode.UnprocessableEntity, "SecretUnreadable"),
        })
        {
            await using var f = new ApiFactory { ConfigureServices = s => { s.RemoveAll<ITenantKeyService>(); s.AddSingleton<ITenantKeyService>(new Throwing(ex)); } };
            var rte = await As(f, "RTE", "rte@x.com");
            foreach (var r in new[] { await Post(rte, "/api/v1/tenant-secrets/keys:rotate", ifMatch: "1"), await Post(rte, "/api/v1/tenant-secrets/keys:rewrap"),
                                      await Post(rte, "/api/v1/tenant-secrets/keys:shred", new { confirmSlug = "default", reason = "x" }), await rte.GetAsync("/api/v1/tenant-secrets/keys") })
            {
                Assert.Equal(status, r.StatusCode);
                Assert.Equal(guard, (await Json(r)).GetProperty("guard").GetString());
            }
        }
    }

    [Fact]
    public async Task No_response_carries_a_wrapped_key_a_data_key_or_a_secret()
    {
        await using var f = new ApiFactory();
        var rte = await As(f, "RTE", "rte@x.com");
        Assert.Equal(HttpStatusCode.OK, (await rte.PutAsJsonAsync("/api/v1/connectors/Jira", new { baseUrl = "https://acme.atlassian.net" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await rte.PutAsJsonAsync("/api/v1/connectors/Jira/credentials", new { kind = "ApiToken", username = "u@x.com", secret = Canary })).StatusCode);

        var bodies = new List<string>();
        async Task Keep(HttpResponseMessage r) => bodies.Add(await r.Content.ReadAsStringAsync());
        await Keep(await rte.GetAsync("/api/v1/tenant-secrets/keys"));
        var version = (await Json(await rte.GetAsync("/api/v1/tenant-secrets/keys"))).GetProperty("keys").EnumerateArray().Single().GetProperty("version").GetInt32();
        await Keep(await Post(rte, "/api/v1/tenant-secrets/keys:rotate", ifMatch: version.ToString()));
        await Keep(await Post(rte, "/api/v1/tenant-secrets/keys:rotate", ifMatch: "1"));   // stale: the 409 body holds the current row
        await Keep(await Post(rte, "/api/v1/tenant-secrets/keys:rewrap"));
        await Keep(await Post(rte, "/api/v1/tenant-secrets/keys:sweep"));
        await Keep(await Post(rte, "/api/v1/tenant-secrets/keys:shred", new { confirmSlug = "nope", reason = "x" }));
        await Keep(await rte.GetAsync("/api/v1/tenant-secrets/access-log?limit=200"));
        await Keep(await rte.GetAsync("/api/v1/audit?limit=200"));

        var wrapped = Scalar(f, "SELECT group_concat(WrappedDataKey, char(10)) FROM TenantKeys").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.NotEmpty(wrapped);
        foreach (var b in bodies)
        {
            Assert.DoesNotContain(Canary, b);
            Assert.DoesNotContain("REOSENV1", b);
            Assert.DoesNotContain("wrappedDataKey", b, StringComparison.OrdinalIgnoreCase);
            foreach (var w in wrapped) Assert.DoesNotContain(w, b);
        }
        Assert.DoesNotContain(Canary, Scalar(f, "SELECT group_concat(COALESCE(BeforeJson,'')||COALESCE(AfterJson,''), char(10)) FROM AuditEvents"));
        Assert.DoesNotContain(Canary, Scalar(f, "SELECT group_concat(SecretName, char(10)) FROM SecretAccessLog"));
    }
}
