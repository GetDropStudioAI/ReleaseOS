using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using ReleaseMgmt.Domain.Common;
using static ReleaseMgmt.Api.Tests.LifecycleContractTests;

namespace ReleaseMgmt.Api.Tests;

/// <summary>
/// REOS-216: milestone slip (plan versus actual, read from the audit trail), dependencies between milestones (same or another release, never another workspace, never a loop),
/// the five status words, the critical path and the portfolio list. The clock is fixed at Tue 2026-10-20 so statuses are the same every run.
/// </summary>
public class MilestoneSlipApiTests
{
    private sealed record Ctx(ApiFactory F, FakeTimeProvider Clock, HttpClient Rte, HttpClient Rm, HttpClient Gov, HttpClient Viewer, string RteId, string RmId, string ViewerId);

    private static async Task<Ctx> Setup()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 20, 14, 0, 0, TimeSpan.Zero));
        var f = new ApiFactory { Clock = clock };
        var rte = await As(f, Roles.RTE, "rte@x.com");
        var rm = await As(f, Roles.ReleaseManager, "rm@x.com");
        var gov = await As(f, Roles.GovernanceOfficer, "gov@x.com");
        var viewer = await As(f, Roles.Viewer, "v@x.com");
        var (rteId, govId) = (UserId(f, "rte@x.com"), UserId(f, "gov@x.com"));
        SeedTrain(f, rteId, govId);
        Sql(f, "INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,RiskTier,CreatedAt,UpdatedAt) VALUES('t2','R26.11','2026-11-30','Low','2026-10-01T00:00:00Z','2026-10-01T00:00:00Z');");
        return new(f, clock, rte, rm, gov, viewer, rteId, UserId(f, "rm@x.com"), UserId(f, "v@x.com"));
    }

    private static async Task<JsonElement> Json(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;

    private static async Task<HttpResponseMessage> Send(HttpClient c, HttpMethod m, string url, object? body = null, int? ifMatch = null)
    {
        var req = new HttpRequestMessage(m, url);
        if (body is not null || m == HttpMethod.Post) req.Content = JsonContent.Create(body ?? new { });
        if (ifMatch is int v) req.Headers.TryAddWithoutValidation("If-Match", v.ToString());
        return await c.SendAsync(req);
    }

    private static async Task<string> AddMilestone(Ctx c, string train, string name, string dueOn, string? ownerUserId = null)
    {
        var r = await Send(c.Rte, HttpMethod.Post, $"/api/v1/trains/{train}/milestones", new { name, dueOn, ownerUserId });
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        return (await Json(r)).GetProperty("id").GetString()!;
    }

    private static async Task<HttpResponseMessage> Depend(HttpClient c, string milestone, string dependsOn) =>
        await Send(c, HttpMethod.Post, $"/api/v1/milestones/{milestone}/dependencies", new { dependsOnMilestoneId = dependsOn });

    private static async Task<JsonElement> Slip(Ctx c, string id) => await Json(await c.Viewer.GetAsync($"/api/v1/milestones/{id}/slip"));

    private static async Task<List<JsonElement>> Rows(Ctx c, string query = "") =>
        [.. (await Json(await c.Viewer.GetAsync("/api/v1/milestones" + query))).GetProperty("rows").EnumerateArray()];

    [Fact]
    public async Task Slip_days_equal_the_original_date_in_the_audit_trail_minus_the_current_date_and_the_plan_is_never_overwritten()
    {
        var c = await Setup(); using var _ = c.F;
        var id = await AddMilestone(c, "t1", "Code complete", "2026-10-16", c.RteId);
        var v = 1;
        foreach (var (due, why) in new[] { ("2026-10-19", "Vendor delivery slipped"), ("2026-10-23", (string?)null), ("2026-10-22", "Pulled back after triage") })
        {
            c.Clock.Advance(TimeSpan.FromMinutes(5));
            var r = await Send(c.Rm, HttpMethod.Patch, $"/api/v1/milestones/{id}", new { dueOn = due, reason = why }, v);
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            v = (await Json(r)).GetProperty("version").GetInt32();
        }
        var d = await Slip(c, id);
        var row = d.GetProperty("milestone");
        // The cross-check: slip = current date - the date the audit "Add" row recorded.
        var auditOriginal = DateOnly.Parse(Scalar(c.F, $"SELECT json_extract(AfterJson,'$.dueOn') FROM AuditEvents WHERE EntityType='Milestone' AND EntityId='{id}' AND Action='Add'"));
        var current = DateOnly.Parse(Scalar(c.F, $"SELECT DueOn FROM TrainMilestones WHERE Id='{id}'"));
        Assert.Equal(new DateOnly(2026, 10, 16), auditOriginal);
        Assert.Equal(current.DayNumber - auditOriginal.DayNumber, row.GetProperty("slipDays").GetInt32());
        Assert.Equal(6, row.GetProperty("slipDays").GetInt32());
        Assert.Equal("2026-10-16", row.GetProperty("originalDueOn").GetString());
        Assert.Equal("2026-10-22", row.GetProperty("dueOn").GetString());
        Assert.True(d.GetProperty("originalRecorded").GetBoolean());
        // The timeline is every move, with who, when and why; the days of the moves add up to the slip.
        var moves = d.GetProperty("moves").EnumerateArray().ToList();
        Assert.Equal(3, moves.Count);
        Assert.Equal(["2026-10-16>2026-10-19", "2026-10-19>2026-10-23", "2026-10-23>2026-10-22"], moves.Select(m => m.GetProperty("from").GetString() + ">" + m.GetProperty("to").GetString()));
        Assert.Equal(6, moves.Sum(m => m.GetProperty("days").GetInt32()));
        Assert.Equal("Vendor delivery slipped", moves[0].GetProperty("reason").GetString());
        Assert.Equal(JsonValueKind.Null, moves[1].GetProperty("reason").ValueKind);
        Assert.Equal("rm", moves[0].GetProperty("by").GetString());
        Assert.All(moves, m => Assert.Equal("Edited", m.GetProperty("kind").GetString()));
        // The plan row was edited by a person (that is the app's existing behaviour); the original is still readable only because the audit row is immutable history.
        Assert.Equal(3, int.Parse(Scalar(c.F, $"SELECT COUNT(*) FROM AuditEvents WHERE EntityType='Milestone' AND EntityId='{id}' AND Action='Update'")));
        // A reason is kept with a date move only; a rename that leaves the date alone is not a move.
        var rename = await Send(c.Rm, HttpMethod.Patch, $"/api/v1/milestones/{id}", new { name = "Code complete (all)", reason = "ignored" }, v);
        Assert.Equal(HttpStatusCode.OK, rename.StatusCode);
        Assert.Equal(3, (await Slip(c, id)).GetProperty("moves").GetArrayLength());
        Assert.Equal("", Scalar(c.F, $"SELECT COALESCE(json_extract(AfterJson,'$.reason'),'') FROM AuditEvents WHERE EntityType='Milestone' AND EntityId='{id}' ORDER BY Id DESC LIMIT 1"));
        // A reason that is too long is refused in words.
        var tooLong = await Send(c.Rm, HttpMethod.Patch, $"/api/v1/milestones/{id}", new { dueOn = "2026-10-26", reason = new string('x', 501) }, v + 1);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, tooLong.StatusCode);
        Assert.Contains("at most 500", (await Json(tooLong)).GetProperty("message").GetString());
    }

    [Fact]
    public async Task A_release_target_move_carries_a_template_milestone_and_the_timeline_says_it_moved_with_the_release()
    {
        var c = await Setup(); using var _ = c.F;
        var id = await AddMilestone(c, "t1", "UAT sign-off", "2026-10-23");
        Sql(c.F, $"UPDATE TrainMilestones SET OffsetDays=-7 WHERE Id='{id}'");
        var r = await Send(c.Rte, HttpMethod.Patch, "/api/v1/trains/t1", new { targetReleaseDate = "2026-11-06" }, 1);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var d = await Slip(c, id);
        Assert.Equal("2026-10-30", d.GetProperty("milestone").GetProperty("dueOn").GetString());
        Assert.Equal(7, d.GetProperty("milestone").GetProperty("slipDays").GetInt32());
        Assert.Equal("Moved with the release", d.GetProperty("moves")[0].GetProperty("kind").GetString());
    }

    [Fact]
    public async Task The_five_status_words_follow_the_rule_and_the_list_filters_and_sorts()
    {
        var c = await Setup(); using var _ = c.F;
        // Today is Tue 2026-10-20. Business days to the due date: 10-19 is past, 10-23 is 3, 10-27 is 5, 10-28 is 6.
        var late = await AddMilestone(c, "t1", "Late one", "2026-10-19", c.RteId);
        var risk = await AddMilestone(c, "t1", "At risk one", "2026-10-27");
        var fine = await AddMilestone(c, "t1", "On track one", "2026-10-28");
        var doneOk = await AddMilestone(c, "t2", "Done one", "2026-10-21");
        var doneLate = await AddMilestone(c, "t2", "Done late one", "2026-10-19");
        Assert.Equal(HttpStatusCode.OK, (await Send(c.Rte, HttpMethod.Post, $"/api/v1/milestones/{doneOk}:done", null, 1)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(c.Rte, HttpMethod.Post, $"/api/v1/milestones/{doneLate}:done", null, 1)).StatusCode);
        var all = await Rows(c);
        string Status(string id) => all.Single(r => r.GetProperty("id").GetString() == id).GetProperty("status").GetString()!;
        Assert.Equal("Late", Status(late));
        Assert.Equal("At risk", Status(risk));
        Assert.Equal("On track", Status(fine));
        Assert.Equal("Done", Status(doneOk));
        Assert.Equal("Done late", Status(doneLate));
        Assert.Contains("5 business days", (await Json(await c.Viewer.GetAsync("/api/v1/milestones"))).GetProperty("rule").GetString());

        Assert.Equal(["Late one"], (await Rows(c, "?status=Late")).Select(r => r.GetProperty("name").GetString()));
        Assert.Equal(2, (await Rows(c, "?trainId=t2")).Count);
        Assert.Equal(["Late one"], (await Rows(c, $"?owner={c.RteId}")).Select(r => r.GetProperty("name").GetString()));
        Assert.Equal(HttpStatusCode.BadRequest, (await c.Viewer.GetAsync("/api/v1/milestones?status=Soon")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.Viewer.GetAsync("/api/v1/milestones?sort=colour")).StatusCode);

        // sort by slip: the one moved furthest comes first
        Assert.Equal(HttpStatusCode.OK, (await Send(c.Rte, HttpMethod.Patch, $"/api/v1/milestones/{fine}", new { dueOn = "2026-11-10", reason = "Scope added" }, 1)).StatusCode);
        var bySlip = await Rows(c, "?sort=slip");
        Assert.Equal("On track one", bySlip[0].GetProperty("name").GetString());
        Assert.Equal(13, bySlip[0].GetProperty("slipDays").GetInt32());
        Assert.Equal(0, bySlip[^1].GetProperty("slipDays").GetInt32());

        // an owner team: the team owns it, or the owner is a member
        Sql(c.F, $"INSERT INTO Teams(Id,Handle,Name) VALUES('tm1','ops','Ops'); INSERT INTO TeamMembers(TeamId,UserId) VALUES('tm1','{c.RteId}'); UPDATE TrainMilestones SET OwnerTeamId='tm1' WHERE Id='{risk}';");
        Assert.Equal(["Late one", "At risk one"], (await Rows(c, "?team=tm1")).Select(r => r.GetProperty("name").GetString()));
    }

    [Fact]
    public async Task Dependencies_chain_across_releases_a_late_one_is_flagged_and_the_critical_path_is_reproducible()
    {
        var c = await Setup(); using var _ = c.F;
        var code = await AddMilestone(c, "t1", "Code complete", "2026-10-10");
        var uat = await AddMilestone(c, "t1", "UAT sign-off", "2026-10-22");
        var cert = await AddMilestone(c, "t2", "Cert ready", "2026-11-10");
        var side = await AddMilestone(c, "t2", "Docs", "2026-11-12");
        foreach (var (a, b) in new[] { (uat, code), (cert, uat), (side, code) })
        {
            var r = await Depend(c.Rte, a, b);
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        }
        var path = await Json(await c.Viewer.GetAsync("/api/v1/trains/t2/milestone-path"));
        Assert.Equal(["Code complete", "UAT sign-off", "Cert ready"], path.GetProperty("chain").EnumerateArray().Select(x => x.GetProperty("name").GetString()));
        Assert.Equal(31, path.GetProperty("spanDays").GetInt32());                 // 2026-10-10 to 2026-11-10
        Assert.Equal(20, path.GetProperty("daysBeforeTarget").GetInt32());         // 2026-11-10 to the target 2026-11-30
        Assert.Equal("2026-11-30", path.GetProperty("targetDate").GetString());
        // reproducible: the same answer again, and it is the same as one worked out from the stored rows
        Assert.Equal(path.ToString(), (await Json(await c.Viewer.GetAsync("/api/v1/trains/t2/milestone-path"))).ToString());
        var stored = Scalar(c.F, "SELECT group_concat(m.Name, ' > ') FROM (SELECT Name FROM TrainMilestones WHERE Id IN ('" + code + "','" + uat + "','" + cert + "') ORDER BY DueOn) m");
        Assert.Equal("Code complete > UAT sign-off > Cert ready", stored);
        var rows = await Rows(c);
        Assert.Equal(3, rows.Count(r => r.GetProperty("onCriticalPath").GetBoolean()));
        Assert.Equal(2, (await Json(await c.Viewer.GetAsync("/api/v1/trains/t1/milestone-path"))).GetProperty("chain").GetArrayLength());   // t1 ends its own chain at UAT sign-off

        // the dependency of a milestone that moves past the milestone that needs it raises a flag, with the number of days
        var detail = await Slip(c, uat);
        Assert.Empty(detail.GetProperty("milestone").GetProperty("late").EnumerateArray());
        Assert.Equal(HttpStatusCode.OK, (await Send(c.Rte, HttpMethod.Patch, $"/api/v1/milestones/{code}", new { dueOn = "2026-10-26", reason = "Blocked on a vendor" }, 1)).StatusCode);
        detail = await Slip(c, uat);
        var flag = Assert.Single(detail.GetProperty("milestone").GetProperty("late").EnumerateArray());
        Assert.Equal("Code complete", flag.GetProperty("name").GetString());
        Assert.Equal(4, flag.GetProperty("days").GetInt32());
        Assert.Equal("At risk", detail.GetProperty("milestone").GetProperty("status").GetString());   // due Thu 22 Oct, but a dependency finishes after it
        Assert.True(detail.GetProperty("needs")[0].GetProperty("late").GetBoolean());
        Assert.Single(detail.GetProperty("neededBy").EnumerateArray());
        // finishing the late dependency on time clears nothing it did not earn: once the milestone itself is done it has no late dependency
        Assert.Equal(HttpStatusCode.OK, (await Send(c.Rte, HttpMethod.Post, $"/api/v1/milestones/{uat}:done", null, 1)).StatusCode);
        Assert.Empty((await Slip(c, uat)).GetProperty("milestone").GetProperty("late").EnumerateArray());
    }

    [Fact]
    public async Task Loops_duplicates_and_other_workspaces_are_refused_in_words_and_roles_are_enforced()
    {
        var c = await Setup(); using var _ = c.F;
        var a = await AddMilestone(c, "t1", "A", "2026-10-21");
        var b = await AddMilestone(c, "t1", "B", "2026-10-22");
        var x = await AddMilestone(c, "t2", "C", "2026-11-10");
        Assert.Equal(HttpStatusCode.OK, (await Depend(c.Rte, b, a)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Depend(c.Rm, x, b)).StatusCode);

        async Task<string> Refused(HttpClient who, string milestone, string dependsOn, string guard = "InvalidDependency")
        {
            var r = await Depend(who, milestone, dependsOn);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, r.StatusCode);
            var j = await Json(r);
            Assert.Equal(guard, j.GetProperty("guard").GetString());
            return j.GetProperty("message").GetString()!;
        }
        Assert.Contains("cannot depend on itself", await Refused(c.Rte, a, a));
        Assert.Contains("'A' needs 'C' needs 'B' needs 'A'", await Refused(c.Rte, a, x));   // the loop is named
        Assert.Contains("already depends on", await Refused(c.Rte, b, a));
        Assert.Equal(HttpStatusCode.NotFound, (await Depend(c.Rte, a, "no-such-milestone")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Depend(c.Rte, "no-such-milestone", a)).StatusCode);

        // another workspace: refused in words, and nothing is written
        Sql(c.F, @"INSERT INTO Workspaces(Id,Name,Slug,CreatedAt) VALUES('w2','EU','eu','2026-10-01T00:00:00Z');
            INSERT INTO ReleaseTrains(Id,Title,TargetReleaseDate,CreatedAt,UpdatedAt,WorkspaceId) VALUES('tw2','EU release','2026-12-30','2026-10-01T00:00:00Z','2026-10-01T00:00:00Z','w2');
            INSERT INTO TrainMilestones(Id,ReleaseTrainId,Name,DueOn) VALUES('mw2','tw2','EU milestone','2026-12-01');");
        Assert.Contains("another workspace", await Refused(c.Rte, a, "mw2"));
        Assert.Equal("0", Scalar(c.F, "SELECT COUNT(*) FROM MilestoneDependencies WHERE DependsOnMilestoneId='mw2' OR MilestoneId='mw2'"));
        Assert.DoesNotContain(await Rows(c), r => r.GetProperty("id").GetString() == "mw2");   // and the other workspace's milestone is not listed here
        Assert.Equal(HttpStatusCode.NotFound, (await c.Viewer.GetAsync("/api/v1/milestones/mw2/slip")).StatusCode);

        // roles: planners write, everyone reads
        Assert.Equal(HttpStatusCode.Forbidden, (await Depend(c.Viewer, a, x)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Depend(c.Gov, a, x)).StatusCode);
        var depId = Scalar(c.F, $"SELECT Id FROM MilestoneDependencies WHERE MilestoneId='{b}'");
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(c.Viewer, HttpMethod.Delete, $"/api/v1/milestone-dependencies/{depId}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await c.Gov.GetAsync("/api/v1/milestones")).StatusCode);

        // every write is one audit row, filed under the milestone that needs the other, with the actor
        Assert.Equal("Add:" + c.RteId + ":t1", Scalar(c.F, $"SELECT Action || ':' || ActorUserId || ':' || ReleaseTrainId FROM AuditEvents WHERE EntityType='MilestoneDependency' AND EntityId='{depId}'"));
        Assert.Equal(HttpStatusCode.OK, (await Send(c.Rte, HttpMethod.Delete, $"/api/v1/milestone-dependencies/{depId}")).StatusCode);
        Assert.Equal("Add,Remove", Scalar(c.F, $"SELECT group_concat(Action) FROM (SELECT Action FROM AuditEvents WHERE EntityType='MilestoneDependency' AND EntityId='{depId}' ORDER BY Id)"));
        Assert.Equal(HttpStatusCode.NotFound, (await Send(c.Rte, HttpMethod.Delete, $"/api/v1/milestone-dependencies/{depId}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Depend(c.Rte, a, x)).StatusCode);   // with B no longer needing A, the earlier loop is gone
    }

    [Fact]
    public async Task Deleting_a_milestone_removes_its_dependencies_and_audits_each_one()
    {
        var c = await Setup(); using var _ = c.F;
        var a = await AddMilestone(c, "t1", "A", "2026-10-21");
        var b = await AddMilestone(c, "t2", "B", "2026-11-10");
        Assert.Equal(HttpStatusCode.OK, (await Depend(c.Rte, b, a)).StatusCode);
        var depId = Scalar(c.F, $"SELECT Id FROM MilestoneDependencies WHERE MilestoneId='{b}'");
        Assert.Equal(HttpStatusCode.OK, (await Send(c.Rte, HttpMethod.Delete, $"/api/v1/milestones/{a}", null, 1)).StatusCode);
        Assert.Equal("0", Scalar(c.F, "SELECT COUNT(*) FROM MilestoneDependencies"));
        Assert.Equal("Add,Remove", Scalar(c.F, $"SELECT group_concat(Action) FROM (SELECT Action FROM AuditEvents WHERE EntityType='MilestoneDependency' AND EntityId='{depId}' ORDER BY Id)"));
        Assert.Equal(0, (await Slip(c, b)).GetProperty("needs").GetArrayLength());
    }
}
