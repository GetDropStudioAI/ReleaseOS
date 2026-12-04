using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using ReleaseMgmt.Domain.Common;
using static ReleaseMgmt.Api.Tests.LifecycleContractTests;

namespace ReleaseMgmt.Api.Tests;

/// <summary>REOS-201: the job queue's operations calls: depth by state, the list, requeue and discard of a dead letter (If-Match, audited, Planners only), and the tenant boundary (a job of another tenant does not exist here).</summary>
public class JobEndpointsTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-04T10:00:00Z");
    private const string Z = "2026-12-04T09:00:00Z";
    private static async Task<JsonElement> Json(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;

    private static void Seed(ApiFactory f) => Sql(f, $@"
        INSERT INTO Tenants(Id,Name,Slug,CreatedAt) VALUES('globex','Globex','globex','{Z}');
        INSERT INTO Jobs(Id,Type,Payload,Status,RunAt,CreatedAt,TenantId) VALUES ('q1','email.pass','{{}}','Queued','{Z}','{Z}','default');
        INSERT INTO Jobs(Id,Type,Payload,Status,RunAt,AttemptCount,MaxAttempts,LeaseOwner,LeaseExpiresAt,StartedAt,CreatedAt,TenantId) VALUES ('r1','export.render','{{}}','Running','{Z}',1,2,'host-a:1','2026-12-04T10:05:00Z','{Z}','{Z}','default');
        INSERT INTO Jobs(Id,Type,Payload,Status,RunAt,AttemptCount,MaxAttempts,StartedAt,LastError,CreatedAt,TenantId) VALUES ('t1','export.render','{{}}','Retrying','2026-12-04T10:00:30Z',1,2,'{Z}','timeout','{Z}','default');
        INSERT INTO Jobs(Id,Type,Payload,Status,RunAt,AttemptCount,MaxAttempts,StartedAt,FinishedAt,LastError,CreatedAt,TenantId) VALUES ('d1','email.pass','{{}}','DeadLetter','{Z}',5,5,'{Z}','{Z}','The provider refused five times','{Z}','default');
        INSERT INTO Jobs(Id,Type,Payload,Status,RunAt,StartedAt,FinishedAt,CreatedAt,TenantId) VALUES ('ok','email.pass','{{}}','Done','{Z}','{Z}','{Z}','{Z}','default');
        INSERT INTO Jobs(Id,Type,Payload,Status,RunAt,AttemptCount,MaxAttempts,StartedAt,FinishedAt,LastError,CreatedAt,TenantId) VALUES ('g1','email.pass','{{}}','DeadLetter','{Z}',5,5,'{Z}','{Z}','another tenant','{Z}','globex');");

    [Fact]
    public async Task The_summary_and_list_show_this_tenants_queue_and_never_the_payload_or_another_tenants_jobs()
    {
        using var f = new ApiFactory(settings: new Dictionary<string, string> { ["Jobs:Worker:Enabled"] = "false" }) { Clock = new FakeTimeProvider(T0) };
        var rte = await As(f, Roles.RTE, "rte@x.com");
        Seed(f);
        var s = await Json(await rte.GetAsync("/api/v1/jobs/summary"));
        Assert.Equal(1, s.GetProperty("queued").GetInt32()); Assert.Equal(1, s.GetProperty("running").GetInt32());
        Assert.Equal(1, s.GetProperty("retrying").GetInt32()); Assert.Equal(1, s.GetProperty("deadLetter").GetInt32());
        Assert.Equal(1, s.GetProperty("doneLast24Hours").GetInt32());
        Assert.Equal(3600, s.GetProperty("oldestWaitingSeconds").GetInt64());
        var all = await Json(await rte.GetAsync("/api/v1/jobs"));
        Assert.Equal(5, all.GetArrayLength());                                                                   // the Globex dead letter is not here
        Assert.DoesNotContain("payload", all.GetRawText(), StringComparison.OrdinalIgnoreCase);
        var dead = await Json(await rte.GetAsync("/api/v1/jobs?status=DeadLetter"));
        Assert.Equal("d1", Assert.Single(dead.EnumerateArray()).GetProperty("id").GetString());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await rte.GetAsync("/api/v1/jobs?status=Stuck")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await rte.PostAsync("/api/v1/jobs/g1:requeue", null)).StatusCode);   // another tenant's job does not exist
        Assert.Equal(HttpStatusCode.NotFound, (await rte.PostAsync("/api/v1/jobs/g1:discard", null)).StatusCode);
        Assert.Equal("DeadLetter", Scalar(f, "SELECT Status FROM Jobs WHERE Id='g1'"));
    }

    [Fact]
    public async Task A_dead_letter_is_requeued_or_discarded_with_if_match_and_an_audit_row_and_only_by_planners()
    {
        using var f = new ApiFactory(settings: new Dictionary<string, string> { ["Jobs:Worker:Enabled"] = "false" }) { Clock = new FakeTimeProvider(T0) };
        var rte = await As(f, Roles.RTE, "rte@x.com");
        var viewer = await As(f, Roles.Viewer, "viewer@x.com");
        Seed(f);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/api/v1/jobs/summary")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsync("/api/v1/jobs/d1:requeue", null)).StatusCode);

        var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/jobs/d1:requeue"); req.Headers.TryAddWithoutValidation("If-Match", "\"99\"");
        var stale = await rte.SendAsync(req);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var current = await Json(stale);

        var ok = new HttpRequestMessage(HttpMethod.Post, "/api/v1/jobs/d1:requeue"); ok.Headers.TryAddWithoutValidation("If-Match", "\"1\"");
        var r = await rte.SendAsync(ok);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var j = await Json(r);
        Assert.Equal("Queued", j.GetProperty("status").GetString()); Assert.Equal(0, j.GetProperty("attemptCount").GetInt32()); Assert.Equal(2, j.GetProperty("version").GetInt32());
        Assert.Equal(1, long.Parse(Scalar(f, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='Job' AND EntityId='d1' AND Action='Requeue'")));
        Assert.NotEqual(HttpStatusCode.OK, (await rte.PostAsync("/api/v1/jobs/d1:requeue", null)).StatusCode);      // it is no longer a dead letter

        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await rte.PostAsync("/api/v1/jobs/r1:discard", null)).StatusCode);   // a running job is not discarded
        var d = await rte.PostAsync("/api/v1/jobs/t1:discard", null);
        Assert.Equal(HttpStatusCode.OK, d.StatusCode);
        Assert.Equal("Discarded", (await Json(d)).GetProperty("status").GetString());
        Assert.Equal(1, long.Parse(Scalar(f, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='Job' AND EntityId='t1' AND Action='Discard' AND ActorUserId IS NOT NULL")));
        Assert.Contains("\"d1\"", current.GetRawText());   // the 409 carries the current row
    }
}
