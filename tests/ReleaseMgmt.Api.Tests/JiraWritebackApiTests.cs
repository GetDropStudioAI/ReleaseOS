using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Services;
using static ReleaseMgmt.Api.Tests.LifecycleContractTests;

namespace ReleaseMgmt.Api.Tests;

/// <summary>
/// REOS-168 over HTTP. The write-back settings default to OFF and only a planner changes them; the OAuth 3LO consent refuses a state that is not the signed-in person's; and Jira's inbound webhook (the REOS-166 receiver with a
/// Jira source) applies a pushed issue status to the linked ExternalLinks with the poller's rules, refuses a forged or replayed request, drops a repeated delivery id and never touches the poller's cycle bookkeeping.
/// The write path itself is proved against the recorded fake Jira in the Infrastructure tests.
/// </summary>
public class JiraWritebackApiTests
{
    private static async Task<JsonElement> Json(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;
    private static long Count(ApiFactory f, string sql) => long.Parse(Scalar(f, sql));

    private static async Task<(string Id, string Secret, string Path)> MakeJiraEndpoint(HttpClient rte)
    {
        var r = await rte.PostAsJsonAsync("/api/v1/inbound-webhooks", new { name = "Jira Cloud", source = "Jira" });
        Assert.Equal(HttpStatusCode.Created, r.StatusCode);
        var j = await Json(r);
        var ep = j.GetProperty("endpoint");
        return (ep.GetProperty("id").GetString()!, j.GetProperty("secret").GetString()!, ep.GetProperty("path").GetString()!);
    }

    /// <summary>A request the way Jira Cloud's admin webhooks send it: the body signed with X-Hub-Signature, a delivery id in X-Atlassian-Webhook-Identifier.</summary>
    private static HttpRequestMessage JiraReq(string path, string secret, string body, string delivery, string? signature = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        req.Headers.Add(InboundSignature.JiraDeliveryHeader, delivery);
        req.Headers.Add(InboundSignature.JiraSignatureHeader, signature ?? InboundSignature.SignGitHub(secret, Encoding.UTF8.GetBytes(body)));
        return req;
    }

    private static string IssueEvent(string key, string status, string ev = "jira:issue_updated") => JsonSerializer.Serialize(new
    {
        timestamp = 1764676800000, webhookEvent = ev, issue = new { id = "10001", key, fields = new { status = new { name = status }, summary = "Customer John Smith card issue" } },
    });

    private static async Task<(ApiFactory F, HttpClient Rte)> Start()
    {
        // The sync poller is off in this host. These tests seed a Jira connector whose last cycle is long past, so a poller cycle is due at once; if it landed inside a test's window
        // (it did, under load, in the full regression) it would audit the link a second time and move the cycle bookkeeping this test says a push must leave alone.
        var f = new ApiFactory(settings: new Dictionary<string, string> { ["Sync:Enabled"] = "false" });
        var rte = await As(f, Roles.RTE, "rte@x.com");
        SeedTrain(f, UserId(f, "rte@x.com"), UserId(f, "rte@x.com"));
        Sql(f, "INSERT INTO ExternalLinks(Id,ReleaseTrainId,EntityType,EntityId,SourceSystem,ExternalKey) VALUES('l1','t1','Train','t1','Jira','PAY-12')");
        Sql(f, "INSERT INTO ConnectorState(SourceSystem,BaseUrl,LastCycleCompletedAt,ConsecutiveFailures) VALUES('Jira','https://acme.atlassian.net','2026-10-01T00:00:00Z',2)");
        return (f, rte);
    }

    // ---- the inbound webhook -------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_pushed_issue_status_updates_the_link_with_the_pollers_rules_and_leaves_the_cycle_bookkeeping_alone()
    {
        var (f, rte) = await Start();
        using var _ = f;
        var (_, secret, path) = await MakeJiraEndpoint(rte);
        var anon = f.CreateClient();
        var ok = await anon.SendAsync(JiraReq(path, secret, IssueEvent("PAY-12", "In Progress"), "jira-1"));
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal("processed", (await Json(ok)).GetProperty("status").GetString());
        Assert.Equal("In Progress", Scalar(f, "SELECT LastSyncedStatus FROM ExternalLinks WHERE Id='l1'"));
        Assert.NotEqual("Unsynced", Scalar(f, "SELECT SyncState FROM ExternalLinks WHERE Id='l1'"));
        Assert.Equal(1, Count(f, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='ExternalLink' AND Action='Synced'"));
        Assert.Equal(1, Count(f, "SELECT COUNT(*) FROM InboundWebhookDeliveries WHERE Status='Processed' AND EventType='jira:issue_updated'"));
        // a push is not a poll: a stalled poller must stay visible
        Assert.Equal("2026-10-01T00:00:00Z", Scalar(f, "SELECT LastCycleCompletedAt FROM ConnectorState WHERE SourceSystem='Jira'"));
        Assert.Equal(2, Count(f, "SELECT ConsecutiveFailures FROM ConnectorState WHERE SourceSystem='Jira'"));
        Assert.Equal(0, Count(f, "SELECT COUNT(*) FROM AuditEvents WHERE BeforeJson LIKE '%John Smith%' OR AfterJson LIKE '%John Smith%'"));   // only the key and status are kept (OI-12)
    }

    [Fact]
    public async Task A_repeated_delivery_id_is_dropped_and_the_same_body_under_a_new_id_is_refused_as_a_replay()
    {
        var (f, rte) = await Start();
        using var _ = f;
        var (_, secret, path) = await MakeJiraEndpoint(rte);
        var anon = f.CreateClient();
        var body = IssueEvent("PAY-12", "Done");
        Assert.Equal(HttpStatusCode.OK, (await anon.SendAsync(JiraReq(path, secret, body, "jira-7"))).StatusCode);
        var again = await anon.SendAsync(JiraReq(path, secret, body, "jira-7"));   // Jira retries with the same identifier
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal("duplicate", (await Json(again)).GetProperty("status").GetString());
        var replay = await anon.SendAsync(JiraReq(path, secret, body, "jira-8"));   // the signed body sent again under another identifier
        Assert.Equal(HttpStatusCode.Conflict, replay.StatusCode);
        Assert.Equal(1, Count(f, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='ExternalLink' AND Action='Synced'"));
        Assert.Equal(1, Count(f, "SELECT COUNT(*) FROM InboundWebhookDeliveries"));
        Assert.Equal(1, Count(f, "SELECT COUNT(*) FROM SyncAlerts WHERE SourceSystem='Webhook' AND Kind='AuthFailed' AND IsResolved=0"));
    }

    [Fact]
    public async Task A_forged_jira_request_is_refused_with_one_alert_and_nothing_is_recorded()
    {
        var (f, rte) = await Start();
        using var _ = f;
        var (_, secret, path) = await MakeJiraEndpoint(rte);
        var anon = f.CreateClient();
        var bad = await anon.SendAsync(JiraReq(path, secret, IssueEvent("PAY-12", "Done"), "jira-1", signature: "sha256=" + new string('0', 64)));
        Assert.Equal(HttpStatusCode.Unauthorized, bad.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.SendAsync(JiraReq(path, "another-secret", IssueEvent("PAY-12", "Done"), "jira-2"))).StatusCode);
        Assert.Equal("Unsynced", Scalar(f, "SELECT SyncState FROM ExternalLinks WHERE Id='l1'"));
        Assert.Equal(0, Count(f, "SELECT COUNT(*) FROM InboundWebhookDeliveries"));
        Assert.Equal(1, Count(f, "SELECT COUNT(*) FROM SyncAlerts WHERE SourceSystem='Webhook' AND Kind='AuthFailed' AND IsResolved=0"));
        // the GitHub header does not authenticate a Jira endpoint (the sources do not share a scheme)
        var wrongHeader = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(IssueEvent("PAY-12", "Done"), Encoding.UTF8, "application/json") };
        wrongHeader.Headers.Add(InboundSignature.JiraDeliveryHeader, "jira-3");
        wrongHeader.Headers.Add(InboundSignature.GitHubSignatureHeader, InboundSignature.SignGitHub(secret, Encoding.UTF8.GetBytes(IssueEvent("PAY-12", "Done"))));
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.SendAsync(wrongHeader)).StatusCode);
    }

    [Fact]
    public async Task Events_the_mapper_has_no_use_for_and_issues_nobody_linked_are_ignored_and_a_bad_body_is_a_dead_letter()
    {
        var (f, rte) = await Start();
        using var _ = f;
        var (_, secret, path) = await MakeJiraEndpoint(rte);
        var anon = f.CreateClient();
        var comment = await anon.SendAsync(JiraReq(path, secret, IssueEvent("PAY-12", "Done", "comment_created"), "j-1"));
        Assert.Equal("ignored", (await Json(comment)).GetProperty("status").GetString());
        var unlinked = await anon.SendAsync(JiraReq(path, secret, IssueEvent("OTHER-5", "Done"), "j-2"));
        Assert.Equal("ignored", (await Json(unlinked)).GetProperty("status").GetString());
        Assert.Equal("Unsynced", Scalar(f, "SELECT SyncState FROM ExternalLinks WHERE Id='l1'"));
        var noKey = await anon.SendAsync(JiraReq(path, secret, JsonSerializer.Serialize(new { webhookEvent = "jira:issue_updated", issue = new { key = "nonsense" } }), "j-3"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, noKey.StatusCode);
        Assert.Equal(1, Count(f, "SELECT COUNT(*) FROM InboundWebhookDeliveries WHERE Status='DeadLetter'"));
        Assert.True(Count(f, "SELECT COUNT(*) FROM SyncAlerts WHERE SourceSystem='Webhook' AND Kind='ParseError'") >= 1);   // never silent
    }

    // ---- the settings and the consent ------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Write_back_is_off_by_default_only_a_planner_changes_it_and_a_stale_version_is_a_conflict()
    {
        using var f = new ApiFactory();
        var rte = await As(f, Roles.RTE, "rte@x.com");
        var viewer = await As(f, Roles.Viewer, "v@x.com");
        var gov = await As(f, Roles.GovernanceOfficer, "gov@x.com");
        var get = await Json(await viewer.GetAsync("/api/v1/connectors/Jira/writeback"));   // everyone signed in may read it
        Assert.False(get.GetProperty("settings").GetProperty("writeEnabled").GetBoolean());
        Assert.True(get.GetProperty("settings").GetProperty("requireApproval").GetBoolean());
        Assert.Equal("OAuth3LO", get.GetProperty("authMode").GetString());
        Assert.False(get.GetProperty("hasWriteCredentials").GetBoolean());
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PutAsJsonAsync("/api/v1/connectors/Jira/writeback", new { writeEnabled = true })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await gov.PutAsJsonAsync("/api/v1/connectors/Jira/writeback", new { writeEnabled = true })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await f.CreateClient().GetAsync("/api/v1/connectors/Jira/writeback")).StatusCode);

        var on = await rte.PutAsJsonAsync("/api/v1/connectors/Jira/writeback", new { writeEnabled = true });
        Assert.Equal(HttpStatusCode.OK, on.StatusCode);
        var settings = await Json(on);
        Assert.True(settings.GetProperty("writeEnabled").GetBoolean());
        Assert.True(settings.GetProperty("requireApproval").GetBoolean());   // approval stays required unless asked otherwise
        Assert.Equal(1, Count(f, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='JiraWritebackSettings' AND Action='Create'"));
        var stale = new HttpRequestMessage(HttpMethod.Put, "/api/v1/connectors/Jira/writeback") { Content = JsonContent.Create(new { requireApproval = false }) };
        stale.Headers.TryAddWithoutValidation("If-Match", "99");
        Assert.Equal(HttpStatusCode.Conflict, (await rte.SendAsync(stale)).StatusCode);
        Assert.Equal(0, Count(f, "SELECT COUNT(*) FROM JiraWritebacks"));
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync("/api/v1/jira-writebacks")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync("/api/v1/jira-writebacks:approve", new { })).StatusCode);
    }

    [Fact]
    public async Task Approving_with_write_back_off_is_a_422_and_an_API_token_is_refused_in_OAuth_mode()
    {
        using var f = new ApiFactory();
        var rte = await As(f, Roles.RTE, "rte@x.com");
        var approve = await rte.PostAsJsonAsync("/api/v1/jira-writebacks:approve", new { });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, approve.StatusCode);
        Assert.Equal("JiraWritebackOff", (await Json(approve)).GetProperty("guard").GetString());
        var token = await rte.PutAsJsonAsync("/api/v1/connectors/Jira/writeback/credentials", new { email = "rae@example.com", token = "tok" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, token.StatusCode);
    }

    [Fact]
    public async Task The_oauth_consent_needs_the_client_to_be_configured_and_refuses_a_state_that_is_not_the_signed_in_persons()
    {
        using (var off = new ApiFactory())
        {
            var rte0 = await As(off, Roles.RTE, "rte@x.com");
            var r0 = await rte0.GetAsync("/api/v1/connectors/Jira/oauth/authorize?redirectUri=" + Uri.EscapeDataString("https://app.example/cb"));
            Assert.Equal(HttpStatusCode.UnprocessableEntity, r0.StatusCode);
        }
        var settings = new Dictionary<string, string> { ["Connectors:Jira:Writeback:ClientId"] = "client-1", ["Connectors:Jira:Writeback:ClientSecret"] = "client-secret-xyz" };
        using var f = new ApiFactory(settings: settings);
        var rte = await As(f, Roles.RTE, "rte@x.com");
        var rm = await As(f, Roles.ReleaseManager, "rm@x.com");
        var a = await Json(await rte.GetAsync("/api/v1/connectors/Jira/oauth/authorize?redirectUri=" + Uri.EscapeDataString("https://app.example/cb")));
        var url = a.GetProperty("url").GetString()!;
        Assert.StartsWith("https://auth.atlassian.com/authorize?audience=api.atlassian.com&client_id=client-1", url);
        Assert.Contains("write%3Ajira-work", url);
        Assert.DoesNotContain("client-secret-xyz", url);
        var state = a.GetProperty("state").GetString()!;
        var other = await rm.PostAsJsonAsync("/api/v1/connectors/Jira/oauth:exchange", new { code = "abc", redirectUri = "https://app.example/cb", state });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, other.StatusCode);   // somebody else started this consent
        Assert.Contains("someone else", (await Json(other)).GetProperty("message").GetString());
        var forged = await rte.PostAsJsonAsync("/api/v1/connectors/Jira/oauth:exchange", new { code = "abc", redirectUri = "https://app.example/cb", state = "not-a-state" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, forged.StatusCode);
        Assert.Equal(0, Count(f, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='ConnectorCredentials'"));
    }
}
