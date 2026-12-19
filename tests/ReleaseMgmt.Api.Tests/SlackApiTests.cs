using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Sync;
using ReleaseMgmt.Infrastructure.JobQueue;
using ReleaseMgmt.Infrastructure.Slack;
using static ReleaseMgmt.Api.Tests.LifecycleContractTests;

namespace ReleaseMgmt.Api.Tests;

/// <summary>A recorded Slack Web API (never the live one): remembers every call, answers from tables, and fails on demand with the class of failure the real client maps Slack's errors to.</summary>
public sealed class FakeSlackWebApi : ISlackWebApi
{
    public ConcurrentQueue<(string Token, string Channel, string Text, JsonArray? Blocks)> Posts { get; } = new();
    public ConcurrentQueue<(string TriggerId, JsonObject View)> Modals { get; } = new();
    public ConcurrentQueue<(string Url, string Text)> Responses { get; } = new();
    public ConcurrentDictionary<string, SlackUserProfile> Users { get; } = new();
    public int AuthCalls;
    public SlackAuthInfo Auth { get; set; } = new("T01ACME", "Acme", "U0BOT1");
    /// <summary>When set, the next post throws it (once).</summary>
    public ConnectorException? FailNextPost { get; set; }
    public ConnectorException? FailAuth { get; set; }
    public Task<SlackAuthInfo> AuthTestAsync(string botToken, CancellationToken ct) { Interlocked.Increment(ref AuthCalls); return FailAuth is { } e ? throw e : Task.FromResult(Auth); }
    public Task<string> PostMessageAsync(string botToken, string channelId, string text, JsonArray? blocks, CancellationToken ct)
    {
        if (FailNextPost is { } e) { FailNextPost = null; throw e; }
        Posts.Enqueue((botToken, channelId, text, blocks?.DeepClone().AsArray()));
        return Task.FromResult($"1733310000.{Posts.Count:D6}");
    }
    public Task<SlackUserProfile> GetUserAsync(string botToken, string userId, CancellationToken ct) => Users.TryGetValue(userId, out var p) ? Task.FromResult(p) : throw new ConnectorException(ConnectorErrorKind.NotFound, "Slack cannot find that user");
    public Task OpenModalAsync(string botToken, string triggerId, JsonObject view, CancellationToken ct) { Modals.Enqueue((triggerId, (JsonObject)view.DeepClone())); return Task.CompletedTask; }
    public Task RespondAsync(string responseUrl, string text, CancellationToken ct) { Responses.Enqueue((responseUrl, text)); return Task.CompletedTask; }
    public string LastResponse => Responses.LastOrDefault().Text ?? "";
}

/// <summary>
/// REOS-173 end to end through the real host against a recorded fake Slack: the credentials are only ever in the secret store; a disabled connector sends nothing; announcements ask for the channel first and go out once through the job queue;
/// requests are verified (signature, replay window) and de-duplicated; and a button is the web app's own service called as the mapped person: it audits the Slack identity, needs a second person, shows the web app's reasons, and cannot
/// certify a gate or approve over a conflict without a reason.
/// </summary>
public class SlackApiTests
{
    private const string Token = "xoxb-1111-2222-CANARYbottoken", Secret = "CANARYsigningsecret0123456789ab";
    private static string Id(JsonElement e) => e.GetProperty("id").GetString()!;
    private static int Ver(JsonElement e) => e.GetProperty("version").GetInt32();
    private static long Count(ApiFactory f, string sql) => long.Parse(Scalar(f, sql));

    private static async Task<HttpResponseMessage> Send(HttpClient c, HttpMethod m, string url, object? body = null, int? ifMatch = null)
    {
        using var req = new HttpRequestMessage(m, url);
        if (body is not null) req.Content = JsonContent.Create(body);
        if (ifMatch is int v) req.Headers.IfMatch.Add(new EntityTagHeaderValue($"\"{v}\""));
        return await c.SendAsync(req);
    }

    private static async Task<JsonElement> Ok(HttpResponseMessage r)
    {
        var text = await r.Content.ReadAsStringAsync();
        Assert.True(r.IsSuccessStatusCode, $"{(int)r.StatusCode}: {text}");
        return text.Length == 0 ? default : JsonDocument.Parse(text).RootElement;
    }

    private static async Task<string> Guard(HttpResponseMessage r, HttpStatusCode status = HttpStatusCode.UnprocessableEntity)
    {
        var text = await r.Content.ReadAsStringAsync();
        Assert.True(r.StatusCode == status, $"{(int)r.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement.GetProperty("guard").GetString()!;
    }

    internal sealed record World(ApiFactory F, FakeSlackWebApi Slack, HttpClient Rte, HttpClient Rm, HttpClient Gov, HttpClient Viewer, string EnvId, string PolicyId, string ConnectionId) : IDisposable
    {
        public void Dispose() => F.Dispose();
        public string RteId => UserId(F, "rte@x.com");
        public string RmId => UserId(F, "rm@x.com");
        public string GovId => UserId(F, "gov@x.com");
        public string SecretsDir => Path.Combine(Path.GetDirectoryName(F.DbPath)!, "secrets");
        public Task<int> Run() => F.Services.GetRequiredService<JobRunner>().RunOnceAsync();
    }

    /// <summary>Train t1 (High risk) owned by the release manager, Production, the policy "Production" (Release owner seat, Governance seat), a second RTE, and Slack users mapped by email. Connected and enabled unless told otherwise.</summary>
    internal static async Task<World> Make(bool connect = true, bool enable = true)
    {
        var fake = new FakeSlackWebApi();
        var f = new ApiFactory(settings: new Dictionary<string, string> { ["Slack:Enabled"] = "true", ["Jobs:Worker:Enabled"] = "false" })
        { ConfigureServices = s => { s.RemoveAll<ISlackWebApi>(); s.AddSingleton<ISlackWebApi>(fake); } };
        var rte = await As(f, Roles.RTE, "rte@x.com");
        var rm = await As(f, Roles.ReleaseManager, "rm@x.com");
        var gov = await As(f, Roles.GovernanceOfficer, "gov@x.com");
        var viewer = await As(f, Roles.Viewer, "v@x.com");
        await As(f, Roles.RTE, "rte2@x.com");
        SeedTrain(f, UserId(f, "rte@x.com"), UserId(f, "gov@x.com"));
        Sql(f, $"UPDATE ReleaseTrains SET OwnerUserId='{UserId(f, "rm@x.com")}' WHERE Id='t1'");
        var env = await Ok(await rte.PostAsJsonAsync("/api/v1/environments", new { name = "Production", kind = "Production" }));
        var policy = await Ok(await rm.PostAsJsonAsync("/api/v1/approval-policies", new
        {
            name = "Production", environmentKind = "Production", minRiskTier = "High",
            seats = new object[] { new { label = "Release owner", kind = "ReleaseOwner", dueHours = 24 }, new { label = "Governance", kind = "WorkspaceRole", value = Roles.GovernanceOfficer, dueHours = 8 } },
        }));
        foreach (var (slack, email) in new[] { ("U0RTE", "rte@x.com"), ("U0RM", "rm@x.com"), ("U0GOV", "gov@x.com"), ("U0VIEW", "v@x.com"), ("U0RTE2", "rte2@x.com"), ("U0NOBODY", "nobody@elsewhere.example") })
            fake.Users[slack] = new(slack, email, slack, false, false);
        string conn = "";
        if (connect)
        {
            var c = await Ok(await rte.PutAsJsonAsync("/api/v1/slack/credentials", new { botToken = Token, signingSecret = Secret }));
            conn = Id(c);
            await Ok(await Send(rte, HttpMethod.Put, $"/api/v1/slack/connections/{conn}/channels", new { announcementChannelId = "C0ANN", announcementChannelName = "announcements", statusChannelId = "C0STAT", statusChannelName = "release-status" }, Ver(c)));
            if (enable) await Ok(await Send(rte, HttpMethod.Post, $"/api/v1/slack/connections/{conn}:enable", null, Ver(await State(rte, "connection"))));
        }
        return new World(f, fake, rte, rm, gov, viewer, Id(env), Id(policy), conn);
    }

    private static async Task<JsonElement> State(HttpClient c, string? part = null)
    {
        var s = await Ok(await c.GetAsync("/api/v1/slack"));
        return part is null ? s : s.GetProperty(part);
    }

    // ---- signed requests from "Slack" ---------------------------------------------------------------------------------------------------

    private static HttpRequestMessage Signed(string connectionId, string route, string body, string contentType = "application/x-www-form-urlencoded", long? timestamp = null, string? secret = null)
    {
        var ts = (timestamp ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds()).ToString();
        var bytes = Encoding.UTF8.GetBytes(body);
        var req = new HttpRequestMessage(HttpMethod.Post, $"/api/slack/v1/{connectionId}/{route}") { Content = new ByteArrayContent(bytes) };
        req.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        req.Headers.TryAddWithoutValidation("X-Slack-Request-Timestamp", ts);
        req.Headers.TryAddWithoutValidation("X-Slack-Signature", SlackSignature.Compute(secret ?? Secret, ts, bytes));
        return req;
    }

    private static string ButtonBody(string action, string value, string user, string trigger, string team = "T01ACME") =>
        "payload=" + Uri.EscapeDataString(JsonSerializer.Serialize(new { type = "block_actions", user = new { id = user, team_id = team }, team = new { id = team }, trigger_id = trigger, response_url = "https://hooks.slack.com/actions/T01ACME/1/abc", actions = new[] { new { action_id = action, value } } }));

    private static string FormBody(string callback, string metadata, string user, string trigger, string? note) =>
        "payload=" + Uri.EscapeDataString(JsonSerializer.Serialize(new
        {
            type = "view_submission", user = new { id = user, team_id = "T01ACME" }, team = new { id = "T01ACME" }, trigger_id = trigger,
            view = new { callback_id = callback, private_metadata = metadata, state = new { values = new Dictionary<string, object> { ["note"] = new Dictionary<string, object> { ["note_input"] = new { type = "plain_text_input", value = note } } } } },
        }));

    private static async Task<JsonElement> Press(World w, string action, string value, string user, string trigger)
    {
        var r = await w.F.CreateClient().SendAsync(Signed(w.ConnectionId, "interactions", ButtonBody(action, value, user, trigger)));
        return await Ok(r);
    }

    private static async Task<(string Id, int Version)> RequestApproval(World w, HttpClient who)
    {
        var a = await Ok(await who.PostAsJsonAsync("/api/v1/approval-requests", new { trainId = "t1", environmentId = w.EnvId }));
        return (Id(a), Ver(a));
    }

    private static string SeatDecision(World w, string approval, string label) => Scalar(w.F, $"SELECT COALESCE(Decision,'-') FROM ApprovalDecisions WHERE ApprovalId='{approval}' AND Label='{label}'");
    private static string EventStatus(World w, string key) => Scalar(w.F, $"SELECT Status || '/' || COALESCE(RefusalGuard,'') FROM SlackEvents WHERE EventKey='{key}'");

    // ---- credentials, roles, opt-in -----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_bot_token_and_signing_secret_are_only_in_the_secret_store_never_in_the_database_an_answer_an_audit_row_or_the_log()
    {
        using var w = await Make();
        var all = JsonSerializer.Serialize(await State(w.Rte));
        Assert.DoesNotContain("CANARY", all);
        Assert.True((await State(w.Rte, "connection")).GetProperty("credentialsStored").GetBoolean());
        var files = Directory.GetFiles(w.SecretsDir, "*.cred", SearchOption.AllDirectories);   // the one envelope file of this connection
        Assert.Single(files);
        Assert.StartsWith("REOSENV1.", File.ReadAllText(files[0]));
        Assert.DoesNotContain("CANARY", File.ReadAllText(files[0]));
        Sql(w.F, "PRAGMA wal_checkpoint(TRUNCATE)");
        Assert.False(w.F.DatabaseHolds("CANARYbottoken", "CANARYsigningsecret"), "a canary is in the database");
        foreach (var path in Directory.GetFiles(Path.GetDirectoryName(w.F.DbPath)!, "log-*.txt"))
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var ms = new MemoryStream(); fs.CopyTo(ms);
            var bytes = ms.ToArray();
            Assert.False(Contains(bytes, "CANARYbottoken") || Contains(bytes, "CANARYsigningsecret"), $"a canary was found in {Path.GetFileName(path)}");
        }
        Assert.Equal(3, Count(w.F, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='SlackConnection' AND Action IN ('Connect','SetChannels','Enable')"));
        Assert.DoesNotContain("CANARY", Scalar(w.F, "SELECT group_concat(COALESCE(AfterJson,''), ' ') FROM AuditEvents WHERE EntityType='SlackConnection'"));
        Assert.Equal(Token, w.Slack.AuthCalls > 0 ? Token : "");
    }

    [Fact]
    public async Task After_a_data_key_rotation_the_sweep_re_seals_the_Slack_credentials_and_the_connection_keeps_working()
    {
        using var w = await Make();
        var keys = await Ok(await w.Rte.GetAsync("/api/v1/tenant-secrets/keys"));
        var active = keys.GetProperty("keys").EnumerateArray().Single(k => k.GetProperty("status").GetString() == "Active");
        await Ok(await Send(w.Rte, HttpMethod.Post, "/api/v1/tenant-secrets/keys:rotate", null, Ver(active)));
        var swept = await Ok(await w.Rte.PostAsync("/api/v1/tenant-secrets/keys:sweep", null));
        Assert.True(swept.GetProperty("reencrypted").GetInt32() >= 1);   // the Slack credentials were among them
        Assert.StartsWith("REOSENV1.", File.ReadAllText(Directory.GetFiles(w.SecretsDir, "*.cred", SearchOption.AllDirectories).Single()));
        await Ok(await w.Rte.PostAsJsonAsync("/api/v1/slack/messages", new { kind = "Announcement", text = "After the rotation", confirmChannelId = "C0ANN" }));
        await w.Run();
        Assert.Equal(Token, Assert.Single(w.Slack.Posts).Token);
    }

    private static bool Contains(byte[] hay, string needle) => hay.AsSpan().IndexOf(Encoding.UTF8.GetBytes(needle)) >= 0;

    [Fact]
    public async Task Only_an_administrator_manages_the_connection_and_only_a_planner_posts_and_a_bad_token_is_refused_with_nothing_stored()
    {
        using var w = await Make(connect: false);
        foreach (var who in new[] { w.Viewer, w.Gov })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await who.GetAsync("/api/v1/slack")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await who.PutAsJsonAsync("/api/v1/slack/credentials", new { botToken = Token, signingSecret = Secret })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await who.PostAsJsonAsync("/api/v1/slack/messages", new { kind = "Announcement", text = "x" })).StatusCode);
        }
        Assert.Equal("SlackCredentialsInvalid", await Guard(await w.Rte.PutAsJsonAsync("/api/v1/slack/credentials", new { botToken = "not-a-token", signingSecret = Secret })));
        Assert.Equal("SlackCredentialsInvalid", await Guard(await w.Rte.PutAsJsonAsync("/api/v1/slack/credentials", new { botToken = Token, signingSecret = "short" })));
        w.Slack.FailAuth = new ConnectorException(ConnectorErrorKind.Auth, "Slack refused the bot token (invalid_auth)");
        Assert.Equal("SlackCredentialsInvalid", await Guard(await w.Rte.PutAsJsonAsync("/api/v1/slack/credentials", new { botToken = Token, signingSecret = Secret })));
        Assert.Equal(0, Count(w.F, "SELECT COUNT(*) FROM SlackConnections"));
        Assert.False(Directory.Exists(w.SecretsDir) && Directory.GetFiles(w.SecretsDir, "*.cred", SearchOption.AllDirectories).Length > 0);
    }

    [Fact]
    public async Task A_connection_starts_disabled_and_a_disabled_connector_sends_nothing_and_answers_nothing()
    {
        using var w = await Make(enable: false);
        var conn = await State(w.Rte, "connection");
        Assert.Equal("Disabled", conn.GetProperty("status").GetString());
        var r = await w.Rte.PostAsJsonAsync("/api/v1/slack/messages", new { kind = "Announcement", text = "Hello", confirmChannelId = "C0ANN" });
        Assert.Equal("SlackDisabled", await Guard(r));
        Assert.Equal(0, Count(w.F, "SELECT COUNT(*) FROM SlackMessages"));
        Assert.Equal(0, await w.Run());
        Assert.Empty(w.Slack.Posts);
        // Slack's own URL check is answered (so the address can be proven before enabling); a button or command is answered "turned off", records nothing and changes nothing
        var challenge = await w.F.CreateClient().SendAsync(Signed(w.ConnectionId, "events", "{\"type\":\"url_verification\",\"challenge\":\"abc123\"}", "application/json"));
        Assert.Equal("abc123", (await Ok(challenge)).GetProperty("challenge").GetString());
        var (approval, _) = await RequestApproval(w, w.Rte);
        await Press(w, "reos.approval.approve", approval, "U0RM", "1.1.a");
        Assert.Equal("-", SeatDecision(w, approval, "Release owner"));
        Assert.Equal(0, Count(w.F, "SELECT COUNT(*) FROM SlackEvents"));
        var cmd = await Ok(await w.F.CreateClient().SendAsync(Signed(w.ConnectionId, "commands", "command=%2Freleaseos&text=status&user_id=U0RM&team_id=T01ACME&trigger_id=2.2.b")));
        Assert.Contains("turned off", cmd.GetProperty("text").GetString());
    }

    // ---- announcements and status posts ------------------------------------------------------------------------------------------------

    [Fact]
    public async Task An_announcement_asks_for_the_channel_first_and_is_posted_once_through_the_queue_with_its_text_made_safe_and_two_audit_rows()
    {
        using var w = await Make();
        var asked = await w.Rte.PostAsJsonAsync("/api/v1/slack/messages", new { kind = "Announcement", text = "<!channel> R26.10 goes live & the freeze ends" });
        Assert.Equal("SlackConfirmationRequired", await Guard(asked));
        Assert.Contains("#announcements", JsonDocument.Parse(await asked.Content.ReadAsStringAsync()).RootElement.GetProperty("message").GetString());
        var wrong = await w.Rte.PostAsJsonAsync("/api/v1/slack/messages", new { kind = "Announcement", text = "x", confirmChannelId = "C0OTHER" });
        Assert.Equal("SlackConfirmationRequired", await Guard(wrong));
        Assert.Equal(0, Count(w.F, "SELECT COUNT(*) FROM SlackMessages"));

        var made = await Ok(await w.Rte.PostAsJsonAsync("/api/v1/slack/messages", new { kind = "Announcement", text = "<!channel> R26.10 goes live & the freeze ends", confirmChannelId = "C0ANN" }));
        Assert.Equal("Queued", made.GetProperty("status").GetString());
        Assert.Empty(w.Slack.Posts);   // queued, not sent in the request
        Assert.Equal(1, await w.Run());
        var post = Assert.Single(w.Slack.Posts);
        Assert.Equal("C0ANN", post.Channel);
        Assert.Equal("&lt;!channel&gt; R26.10 goes live &amp; the freeze ends", post.Text);   // it cannot ping the channel
        Assert.Equal(Token, post.Token);
        Assert.Equal("Sent", Scalar(w.F, $"SELECT Status FROM SlackMessages WHERE Id='{Id(made)}'"));
        Assert.StartsWith("1733310000.", Scalar(w.F, $"SELECT SlackTs FROM SlackMessages WHERE Id='{Id(made)}'"));
        Assert.Equal("Done", Scalar(w.F, "SELECT Status FROM Jobs WHERE Type='slack.send'"));
        Assert.Equal(0, await w.Run());
        Assert.Single(w.Slack.Posts);   // never twice
        Assert.Equal(1, Count(w.F, $"SELECT COUNT(*) FROM AuditEvents WHERE EntityType='SlackMessage' AND EntityId='{Id(made)}' AND Action='Queue' AND ActorUserId='{w.RteId}'"));
        Assert.Equal(1, Count(w.F, $"SELECT COUNT(*) FROM AuditEvents WHERE EntityType='SlackMessage' AND EntityId='{Id(made)}' AND Action='Sent'"));
    }

    [Fact]
    public async Task A_status_post_is_built_from_the_release_and_goes_to_the_status_channel()
    {
        using var w = await Make();
        Assert.Equal("SlackConfirmationRequired", await Guard(await w.Rte.PostAsJsonAsync("/api/v1/slack/messages", new { kind = "Status", subjectType = "Release", subjectId = "t1", confirmChannelId = "C0ANN" })));   // the announcement channel is not the one it goes to
        Assert.Equal("SlackUnknownSubject", await Guard(await w.Rte.PostAsJsonAsync("/api/v1/slack/messages", new { kind = "Status", subjectType = "Release", confirmChannelId = "C0STAT" })));
        Assert.Equal(HttpStatusCode.NotFound, (await w.Rte.PostAsJsonAsync("/api/v1/slack/messages", new { kind = "Status", subjectType = "Release", subjectId = "nope", confirmChannelId = "C0STAT" })).StatusCode);
        await Ok(await w.Rte.PostAsJsonAsync("/api/v1/slack/messages", new { kind = "Status", subjectType = "Release", subjectId = "t1", text = "ignored: the text is built here", confirmChannelId = "C0STAT" }));
        await w.Run();
        var post = Assert.Single(w.Slack.Posts);
        Assert.Equal("C0STAT", post.Channel);
        Assert.Contains("R26.10", post.Text);
        Assert.Contains("0 of 2 certified or waived", post.Text);
        Assert.DoesNotContain("ignored", post.Text);
    }

    [Fact]
    public async Task A_rate_limit_waits_as_long_as_Slack_asked_and_posts_nothing_extra_a_bad_token_is_a_dead_letter_with_an_alert_and_the_message_says_failed()
    {
        using var w = await Make();
        var made = await Ok(await w.Rte.PostAsJsonAsync("/api/v1/slack/messages", new { kind = "Announcement", text = "Hello", confirmChannelId = "C0ANN" }));
        w.Slack.FailNextPost = new ConnectorException(ConnectorErrorKind.RateLimited, "Slack is rate limiting requests", 429, TimeSpan.FromSeconds(120));
        await w.Run();
        Assert.Empty(w.Slack.Posts);
        Assert.Equal("Retrying", Scalar(w.F, "SELECT Status FROM Jobs WHERE Type='slack.send'"));
        Assert.True(Count(w.F, "SELECT NextRetryAfterSeconds FROM Jobs WHERE Type='slack.send'") >= 120);   // the queue waits at least as long as Slack's Retry-After
        Assert.Equal("Queued", Scalar(w.F, $"SELECT Status FROM SlackMessages WHERE Id='{Id(made)}'"));
        Assert.Contains("rate limiting", Scalar(w.F, $"SELECT LastError FROM SlackMessages WHERE Id='{Id(made)}'"));
        Assert.Equal(0, await w.Run());   // not before its time

        var second = await Ok(await w.Rte.PostAsJsonAsync("/api/v1/slack/messages", new { kind = "Announcement", text = "Second", confirmChannelId = "C0ANN" }));
        w.Slack.FailNextPost = new ConnectorException(ConnectorErrorKind.Auth, "Slack refused the bot token or it lacks a permission (invalid_auth)");
        await w.Run();
        Assert.Equal("DeadLetter", Scalar(w.F, $"SELECT j.Status FROM Jobs j WHERE j.Payload LIKE '%{Id(second)}%'"));
        Assert.Equal("Failed", Scalar(w.F, $"SELECT Status FROM SlackMessages WHERE Id='{Id(second)}'"));
        Assert.Equal(1, Count(w.F, "SELECT COUNT(*) FROM SyncAlerts WHERE SourceSystem='Notifications' AND Kind='AuthFailed' AND IsResolved=0"));   // rule 8: it is raised, with the live push
    }

    [Fact]
    public async Task A_channel_the_bot_cannot_reach_raises_an_alert_and_a_later_success_resolves_it()
    {
        using var w = await Make();
        await Ok(await w.Rte.PostAsJsonAsync("/api/v1/slack/messages", new { kind = "Announcement", text = "One", confirmChannelId = "C0ANN" }));
        w.Slack.FailNextPost = new ConnectorException(ConnectorErrorKind.NotFound, "Slack cannot find or reach that channel (channel_not_found)");
        await w.Run();
        Assert.Equal(1, Count(w.F, "SELECT COUNT(*) FROM SyncAlerts WHERE SourceSystem='Notifications' AND Kind='NotFound' AND IsResolved=0"));
        await Ok(await w.Rte.PostAsJsonAsync("/api/v1/slack/messages", new { kind = "Announcement", text = "Two", confirmChannelId = "C0ANN" }));
        await w.Run();
        Assert.Equal(0, Count(w.F, "SELECT COUNT(*) FROM SyncAlerts WHERE SourceSystem='Notifications' AND Kind='NotFound' AND IsResolved=0"));
    }

    // ---- verifying and de-duplicating what Slack sends -----------------------------------------------------------------------------------

    [Fact]
    public async Task A_request_with_a_wrong_signature_or_a_replayed_timestamp_is_refused_with_one_answer_and_one_alert_and_changes_nothing()
    {
        using var w = await Make();
        var (approval, _) = await RequestApproval(w, w.Rte);
        var anon = w.F.CreateClient();
        var body = ButtonBody("reos.approval.approve", approval, "U0RM", "9.9.a");
        var forged = await anon.SendAsync(Signed(w.ConnectionId, "interactions", body, secret: "someotherSecret0123456789abcdef"));
        Assert.Equal("SlackSignatureInvalid", await Guard(forged, HttpStatusCode.Unauthorized));
        var old = await anon.SendAsync(Signed(w.ConnectionId, "interactions", body, timestamp: DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 3600));
        Assert.Equal("SlackReplayed", await Guard(old, HttpStatusCode.Unauthorized));
        var missing = new HttpRequestMessage(HttpMethod.Post, $"/api/slack/v1/{w.ConnectionId}/interactions") { Content = new StringContent(body, Encoding.UTF8, "application/x-www-form-urlencoded") };
        Assert.Equal("SlackSignatureInvalid", await Guard(await anon.SendAsync(missing), HttpStatusCode.Unauthorized));
        Assert.Equal("-", SeatDecision(w, approval, "Release owner"));
        Assert.Equal(0, Count(w.F, "SELECT COUNT(*) FROM SlackEvents"));
        Assert.Equal(2, Count(w.F, "SELECT COUNT(*) FROM SyncAlerts WHERE SourceSystem='Webhook' AND Kind='AuthFailed' AND Fingerprint <> ''"));   // signature and replay: one deduplicated row each, a count that rises
        Assert.DoesNotContain("someotherSecret", Scalar(w.F, "SELECT group_concat(ErrorMessage, ' ') FROM SyncAlerts"));
        Assert.Equal(HttpStatusCode.NotFound, (await anon.SendAsync(Signed("no-such-connection", "events", "{}", "application/json"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await anon.SendAsync(Signed(w.ConnectionId, "elsewhere", "{}", "application/json"))).StatusCode);
    }

    [Fact]
    public async Task A_retried_event_is_answered_200_and_dropped_the_same_id_with_another_body_is_409_and_an_uninstall_revokes_the_connection()
    {
        using var w = await Make();
        string Ev(string id, string type) => JsonSerializer.Serialize(new { type = "event_callback", team_id = "T01ACME", event_id = id, @event = new { type } });
        var first = await Ok(await w.F.CreateClient().SendAsync(Signed(w.ConnectionId, "events", Ev("Ev0001", "message"), "application/json")));
        Assert.Equal("ignored", first.GetProperty("status").GetString());
        var again = await Ok(await w.F.CreateClient().SendAsync(Signed(w.ConnectionId, "events", Ev("Ev0001", "message"), "application/json")));
        Assert.Equal("duplicate", again.GetProperty("status").GetString());
        Assert.Equal(1, Count(w.F, "SELECT DuplicateCount FROM SlackEvents WHERE EventKey='Ev0001'"));
        Assert.Equal("SlackConflict", await Guard(await w.F.CreateClient().SendAsync(Signed(w.ConnectionId, "events", Ev("Ev0001", "reaction_added"), "application/json")), HttpStatusCode.Conflict));
        Assert.Equal(1, Count(w.F, "SELECT COUNT(*) FROM SlackEvents"));

        Assert.Equal(HttpStatusCode.OK, (await w.F.CreateClient().SendAsync(Signed(w.ConnectionId, "events", Ev("Ev0002", "app_uninstalled"), "application/json"))).StatusCode);
        Assert.Equal("Revoked", Scalar(w.F, "SELECT Status FROM SlackConnections"));
        Assert.False(Directory.GetFiles(w.SecretsDir, "*.cred", SearchOption.AllDirectories).Length > 0);   // the credentials went with it
        Assert.Equal(1, Count(w.F, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='SlackConnection' AND Action='Revoke' AND ActorUserId IS NULL"));
        Assert.Equal(HttpStatusCode.NotFound, (await w.F.CreateClient().SendAsync(Signed(w.ConnectionId, "events", Ev("Ev0003", "message"), "application/json"))).StatusCode);
    }

    // ---- the interactive approvals -------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task An_approval_from_Slack_is_the_web_apps_own_decision_as_the_mapped_person_with_the_same_audit_row_plus_the_Slack_identity()
    {
        using var w = await Make();
        var (approval, v) = await RequestApproval(w, w.Rte);
        // the web path, for comparison: the governance officer approves the Governance seat in the web app
        var web = await Send(w.Gov, HttpMethod.Post, $"/api/v1/approval-requests/{approval}:decide", new { seat = "Governance", decision = "Approved" }, v);
        await Ok(web);
        // the Slack path: the release manager (owner) approves the Release owner seat with a button
        await Press(w, "reos.approval.approve", approval, "U0RM", "1.1.a");
        Assert.Equal("Approved", SeatDecision(w, approval, "Release owner"));
        Assert.Equal("Approved", Scalar(w.F, $"SELECT Status FROM Approvals WHERE Id='{approval}'"));   // both seats: the approval itself is approved by the same service
        string Row(string actor) => Scalar(w.F, $"SELECT EntityType || '/' || Action || '/' || ActorUserId FROM AuditEvents WHERE EntityType='ApprovalDecision' AND Action='Approve' AND ActorUserId='{actor}'");
        Assert.Equal($"ApprovalDecision/Approve/{w.GovId}", Row(w.GovId));   // web
        Assert.Equal($"ApprovalDecision/Approve/{w.RmId}", Row(w.RmId));     // Slack: the same entity, action and actor shape
        var slackAfter = Scalar(w.F, $"SELECT AfterJson FROM AuditEvents WHERE EntityType='ApprovalDecision' AND Action='Approve' AND ActorUserId='{w.RmId}'");
        Assert.Contains("\"slackUserId\":\"U0RM\"", slackAfter);
        Assert.Contains("\"teamId\":\"T01ACME\"", slackAfter);
        Assert.DoesNotContain("_via", Scalar(w.F, $"SELECT AfterJson FROM AuditEvents WHERE EntityType='ApprovalDecision' AND Action='Approve' AND ActorUserId='{w.GovId}'"));   // the web row names no Slack
        Assert.Equal(1, Count(w.F, $"SELECT COUNT(*) FROM AuditEvents WHERE EntityType='Approval' AND EntityId='{approval}' AND Action='Approved'"));
        Assert.Equal("Processed/", EventStatus(w, "1.1.a"));
        Assert.Equal(w.RmId, Scalar(w.F, "SELECT RunAsUserId FROM SlackEvents WHERE EventKey='1.1.a'"));
        Assert.Contains("Recorded: you approved", w.Slack.LastResponse);
        Assert.Equal(1, Count(w.F, $"SELECT COUNT(*) FROM SlackUserLinks WHERE SlackUserId='U0RM' AND UserId='{w.RmId}' AND Status='Active' AND VerifiedEmail='rm@x.com'"));   // linked by verified email on first use
        // the same button again: the service refuses a second decision
        await Press(w, "reos.approval.approve", approval, "U0RM", "1.1.b");
        Assert.StartsWith("Refused/", EventStatus(w, "1.1.b"));
    }

    [Fact]
    public async Task A_requester_cannot_approve_their_own_item_from_Slack_and_nothing_changes()
    {
        using var w = await Make();
        await Ok(await w.Rm.PostAsJsonAsync("/api/v1/approval-policies", new { name = "Engineering", environmentKind = "Production", minRiskTier = "High", seats = new object[] { new { label = "Engineering", kind = "WorkspaceRole", value = Roles.RTE, dueHours = 8 } } }));
        var (approval, _) = await RequestApproval(w, w.Rte);   // the requester is an RTE, and the Engineering seat is for RTEs
        await Press(w, "reos.approval.approve", approval, "U0RTE", "3.3.a");
        Assert.Equal("-", SeatDecision(w, approval, "Engineering"));
        Assert.Equal("Pending", Scalar(w.F, $"SELECT Status FROM Approvals WHERE Id='{approval}'"));
        Assert.Equal("Refused/SeparationOfDuties", EventStatus(w, "3.3.a"));
        Assert.Contains("Separation of duties", w.Slack.LastResponse);
        Assert.Equal(0, Count(w.F, "SELECT COUNT(*) FROM AuditEvents WHERE EntityType='ApprovalDecision' AND Action='Approve'"));
        await Press(w, "reos.approval.approve", approval, "U0RTE2", "3.3.b");   // another RTE may
        Assert.Equal("Approved", SeatDecision(w, approval, "Engineering"));
    }

    [Fact]
    public async Task An_unmapped_a_revoked_or_unauthorised_person_is_refused_in_words_and_nothing_changes()
    {
        using var w = await Make();
        var (approval, _) = await RequestApproval(w, w.Rte);
        await Press(w, "reos.approval.approve", approval, "U0NOBODY", "4.4.a");
        Assert.Equal("Refused/SlackUserNotMapped", EventStatus(w, "4.4.a"));
        Assert.Contains("No ReleaseOS member has the email", w.Slack.LastResponse);
        Assert.Equal(0, Count(w.F, "SELECT COUNT(*) FROM SlackUserLinks"));
        // a Slack user Slack knows nothing about
        await Press(w, "reos.approval.approve", approval, "U0GHOST", "4.4.b");
        Assert.StartsWith("Refused/", EventStatus(w, "4.4.b"));
        // a viewer: mapped, but no seat is theirs: the web app's own reason
        await Press(w, "reos.approval.approve", approval, "U0VIEW", "4.4.c");
        Assert.Equal("Refused/NotEligibleApprover", EventStatus(w, "4.4.c"));
        Assert.Contains("seat", w.Slack.LastResponse);
        // a link an administrator revoked stays refused
        await Press(w, "reos.approval.approve", approval, "U0GOV", "4.4.d");   // mapped (and, being the Governance seat, it is approved)
        var link = (await State(w.Rte, "links")).EnumerateArray().Single(l => l.GetProperty("slackUserId").GetString() == "U0GOV");
        await Ok(await Send(w.Rte, HttpMethod.Post, $"/api/v1/slack/links/{Id(link)}:revoke", null, Ver(link)));
        await Press(w, "reos.approval.approve", approval, "U0GOV", "4.4.e");
        Assert.Equal("Refused/SlackLinkRevoked", EventStatus(w, "4.4.e"));
        // the administrator can vouch for the Slack user again
        await Ok(await w.Rte.PostAsJsonAsync($"/api/v1/slack/connections/{w.ConnectionId}/links", new { slackUserId = "U0GOV", userId = w.GovId }));
        Assert.Equal(2, Count(w.F, "SELECT COUNT(*) FROM SlackUserLinks WHERE SlackUserId='U0GOV'"));
        Assert.Equal("-", SeatDecision(w, approval, "Release owner"));
    }

    [Fact]
    public async Task A_Slack_approval_cannot_certify_a_gate_and_is_refused_while_the_policy_wants_the_gates_certified_and_a_forged_certify_button_does_nothing()
    {
        using var w = await Make();
        var pol = await Ok(await w.Rm.GetAsync($"/api/v1/approval-policies/{w.PolicyId}"));
        await Ok(await Send(w.Rm, HttpMethod.Patch, $"/api/v1/approval-policies/{w.PolicyId}", new { requireGatesCertified = true }, Ver(pol)));
        var (approval, _) = await RequestApproval(w, w.Rte);
        var gates = Scalar(w.F, "SELECT group_concat(Id || ':' || Status, ',') FROM (SELECT Id, Status FROM StageGates ORDER BY Id)");
        var transitions = Count(w.F, "SELECT COUNT(*) FROM GateTransitions");
        await Press(w, "reos.approval.approve", approval, "U0RM", "5.5.a");
        Assert.Equal("Refused/PolicyCheckFailed", EventStatus(w, "5.5.a"));
        Assert.Contains("gates", w.Slack.LastResponse);
        Assert.Equal("-", SeatDecision(w, approval, "Release owner"));
        // buttons Slack has no business with: certify, waive, advance, anything but the four ReleaseOS puts on its messages
        foreach (var (action, n) in new[] { ("reos.gate.certify", "5.5.b"), ("reos.gate.waive", "5.5.c"), ("reos.train.advance", "5.5.d"), ("", "5.5.e") })
        {
            await Press(w, action, "g1", "U0RTE", n);
            Assert.Equal("Refused/SlackActionUnknown", EventStatus(w, n));
        }
        Assert.Equal(gates, Scalar(w.F, "SELECT group_concat(Id || ':' || Status, ',') FROM (SELECT Id, Status FROM StageGates ORDER BY Id)"));
        Assert.Equal(transitions, Count(w.F, "SELECT COUNT(*) FROM GateTransitions"));
        Assert.Equal("Pending", Scalar(w.F, "SELECT Status FROM StageGates WHERE Id='g1'"));
    }

    [Fact]
    public async Task Request_changes_needs_its_note_through_a_form_and_the_note_is_what_the_service_records()
    {
        using var w = await Make();
        var (approval, _) = await RequestApproval(w, w.Rte);
        await Press(w, "reos.approval.changes", approval, "U0RM", "6.6.a");   // the button only opens the form
        var form = Assert.Single(w.Slack.Modals);
        Assert.Equal("reos.approval.changes.submit", form.View["callback_id"]!.GetValue<string>());
        Assert.Equal(approval, form.View["private_metadata"]!.GetValue<string>());
        Assert.Equal("-", SeatDecision(w, approval, "Release owner"));
        var empty = await Ok(await w.F.CreateClient().SendAsync(Signed(w.ConnectionId, "interactions", FormBody("reos.approval.changes.submit", approval, "U0RM", "6.6.b", "   "))));
        Assert.Equal("errors", empty.GetProperty("response_action").GetString());   // the web app's own rule, shown inside the form
        Assert.Contains("note", empty.GetProperty("errors").GetProperty("note").GetString()!.ToLowerInvariant());
        Assert.Equal("-", SeatDecision(w, approval, "Release owner"));
        var done = await w.F.CreateClient().SendAsync(Signed(w.ConnectionId, "interactions", FormBody("reos.approval.changes.submit", approval, "U0RM", "6.6.c", "Rollback plan is missing the data fix")));
        Assert.Equal(HttpStatusCode.OK, done.StatusCode);
        Assert.Equal("ChangesRequested", SeatDecision(w, approval, "Release owner"));
        Assert.Equal("Rollback plan is missing the data fix", Scalar(w.F, $"SELECT Note FROM ApprovalDecisions WHERE ApprovalId='{approval}' AND Label='Release owner'"));
        Assert.Equal("ChangesRequested", Scalar(w.F, $"SELECT Status FROM Approvals WHERE Id='{approval}'"));
    }

    [Fact]
    public async Task A_CAB_approval_from_Slack_over_a_conflict_needs_a_reason_the_form_shows_the_web_apps_words_and_the_reason_is_recorded()
    {
        using var w = await Make();
        await Ok(await Send(w.Rte, HttpMethod.Post, "/api/v1/modules/cab:enable", new { }, 0));
        Sql(w.F, $"INSERT INTO FreezeWindows(Id,Name,Kind,StartsAt,EndsAt,CreatedByUserId) VALUES('fz','Freeze','Freeze','2033-03-05T00:00:00Z','2033-03-06T00:00:00Z','{w.RteId}')");
        var ch = await Ok(await w.Rte.PostAsJsonAsync("/api/v1/cab/changes", new { title = "Patch the gateway", changeType = "Normal", rollbackNote = "Redeploy the previous build", plannedStartAt = "2033-03-05T02:00:00Z", plannedEndAt = "2033-03-05T04:00:00Z" }));
        ch = await Ok(await Send(w.Rte, HttpMethod.Post, $"/api/v1/cab/changes/{Id(ch)}:submit", new { }, Ver(ch)));
        var change = Id(ch);
        await Press(w, "reos.change.approve", change, "U0GOV", "7.7.a");
        var form = Assert.Single(w.Slack.Modals);   // not approved: asked for the reason
        Assert.Equal("reos.change.approve.submit", form.View["callback_id"]!.GetValue<string>());
        Assert.Contains("Inside a freeze window", form.View["blocks"]![0]!["text"]!["text"]!.GetValue<string>());
        Assert.Equal("Submitted", Scalar(w.F, $"SELECT Status FROM ChangeRequests WHERE Id='{change}'"));
        Assert.Equal(0, Count(w.F, $"SELECT COUNT(*) FROM CabDecisions WHERE ChangeRequestId='{change}'"));
        var short_ = await Ok(await w.F.CreateClient().SendAsync(Signed(w.ConnectionId, "interactions", FormBody("reos.change.approve.submit", change, "U0GOV", "7.7.b", "Looks fine"))));
        Assert.Equal("errors", short_.GetProperty("response_action").GetString());
        Assert.Equal("Submitted", Scalar(w.F, $"SELECT Status FROM ChangeRequests WHERE Id='{change}'"));
        await w.F.CreateClient().SendAsync(Signed(w.ConnectionId, "interactions", FormBody("reos.change.approve.submit", change, "U0GOV", "7.7.c", "Customer-requested fix, freeze lead agrees")));
        Assert.Equal("Approved", Scalar(w.F, $"SELECT Status FROM ChangeRequests WHERE Id='{change}'"));
        Assert.Equal("Customer-requested fix, freeze lead agrees", Scalar(w.F, $"SELECT Rationale FROM CabDecisions WHERE ChangeRequestId='{change}'"));
        var audit = Scalar(w.F, $"SELECT AfterJson FROM AuditEvents WHERE EntityId='{change}' AND Action='Decide'");
        Assert.Contains("FreezeOverlap", audit);
        Assert.Contains("\"slackUserId\":\"U0GOV\"", audit);
        // the requester cannot approve it from Slack, and a Viewer is not the role the web app's policy asks for
        var ch2 = await Ok(await w.Rte.PostAsJsonAsync("/api/v1/cab/changes", new { title = "Clear window", changeType = "Normal", rollbackNote = "Redeploy", plannedStartAt = "2033-06-05T02:00:00Z", plannedEndAt = "2033-06-05T04:00:00Z" }));
        ch2 = await Ok(await Send(w.Rte, HttpMethod.Post, $"/api/v1/cab/changes/{Id(ch2)}:submit", new { }, Ver(ch2)));
        await Press(w, "reos.change.approve", Id(ch2), "U0RTE", "7.7.d");
        Assert.Equal("Refused/ChangeSelfApproval", EventStatus(w, "7.7.d"));
        await Press(w, "reos.change.approve", Id(ch2), "U0VIEW", "7.7.e");
        Assert.Equal("Refused/SlackNotAuthorised", EventStatus(w, "7.7.e"));
        Assert.Equal("Submitted", Scalar(w.F, $"SELECT Status FROM ChangeRequests WHERE Id='{Id(ch2)}'"));
        await Press(w, "reos.change.approve", Id(ch2), "U0GOV", "7.7.f");   // no conflict: no reason needed, exactly as in the web app
        Assert.Equal("Approved", Scalar(w.F, $"SELECT Status FROM ChangeRequests WHERE Id='{Id(ch2)}'"));
    }

    [Fact]
    public async Task An_approval_prompt_carries_exactly_the_ReleaseOS_buttons_and_the_status_command_lists_open_releases_for_a_mapped_person_only()
    {
        using var w = await Make();
        var (approval, _) = await RequestApproval(w, w.Rte);
        Assert.Equal("SlackUnknownSubject", await Guard(await w.Rte.PostAsJsonAsync("/api/v1/slack/messages", new { kind = "ApprovalPrompt", subjectType = "Approval", subjectId = "nope", confirmChannelId = "C0ANN" })));
        await Ok(await w.Rte.PostAsJsonAsync("/api/v1/slack/messages", new { kind = "ApprovalPrompt", subjectType = "Approval", subjectId = approval, confirmChannelId = "C0ANN" }));
        await w.Run();
        var post = Assert.Single(w.Slack.Posts);
        var buttons = post.Blocks![1]!["elements"]!.AsArray().Select(b => (b!["action_id"]!.GetValue<string>(), b["value"]!.GetValue<string>())).ToArray();
        Assert.Equal([("reos.approval.approve", approval), ("reos.approval.changes", approval)], buttons);
        Assert.Contains("Approval needed: R26.10 to Production", post.Text);

        string Cmd(string user, string trigger, string text = "status") => $"command=%2Freleaseos&text={text}&user_id={user}&team_id=T01ACME&trigger_id={trigger}&response_url=https%3A%2F%2Fhooks.slack.com%2Fcommands%2F1";
        var ok = await Ok(await w.F.CreateClient().SendAsync(Signed(w.ConnectionId, "commands", Cmd("U0VIEW", "8.8.a"))));
        Assert.Equal("ephemeral", ok.GetProperty("response_type").GetString());
        Assert.Contains("R26.10", ok.GetProperty("text").GetString());
        Assert.Contains("Gates: 0 of 2", ok.GetProperty("text").GetString());
        var none = await Ok(await w.F.CreateClient().SendAsync(Signed(w.ConnectionId, "commands", Cmd("U0NOBODY", "8.8.b"))));
        Assert.DoesNotContain("R26.10", none.GetProperty("text").GetString());
        Assert.Equal("Refused/SlackUserNotMapped", EventStatus(w, "8.8.b"));
        var other = await Ok(await w.F.CreateClient().SendAsync(Signed(w.ConnectionId, "commands", Cmd("U0RM", "8.8.c", "status+ZZZ"))));
        Assert.Contains("No open release matches", other.GetProperty("text").GetString());
        // a request from another Slack workspace than the one connected is refused
        var wrongTeam = await w.F.CreateClient().SendAsync(Signed(w.ConnectionId, "interactions", ButtonBody("reos.approval.approve", approval, "U0RM", "8.8.d", team: "T09OTHER")));
        Assert.Equal(HttpStatusCode.OK, wrongTeam.StatusCode);
        Assert.Equal("Refused/SlackTeamMismatch", EventStatus(w, "8.8.d"));
        Assert.Equal("-", SeatDecision(w, approval, "Release owner"));
    }

    [Fact]
    public async Task Revoking_the_connection_removes_the_credentials_revokes_the_links_fails_what_was_queued_and_makes_the_Slack_workspace_connectable_again()
    {
        using var w = await Make();
        await Press(w, "reos.approval.approve", "x", "U0RM", "9.1.a");   // makes a link
        var made = await Ok(await w.Rte.PostAsJsonAsync("/api/v1/slack/messages", new { kind = "Announcement", text = "Hello", confirmChannelId = "C0ANN" }));
        var conn = await State(w.Rte, "connection");
        await Ok(await Send(w.Rte, HttpMethod.Delete, $"/api/v1/slack/connections/{w.ConnectionId}", null, Ver(conn)));
        Assert.Equal("Revoked", Scalar(w.F, "SELECT Status FROM SlackConnections"));
        Assert.Equal("Failed", Scalar(w.F, $"SELECT Status FROM SlackMessages WHERE Id='{Id(made)}'"));
        Assert.Equal(0, Count(w.F, "SELECT COUNT(*) FROM SlackUserLinks WHERE Status='Active'"));
        Assert.False(Directory.GetFiles(w.SecretsDir, "*.cred", SearchOption.AllDirectories).Length > 0);
        await w.Run();
        Assert.Empty(w.Slack.Posts);   // the queued job finds nothing to send
        var again = await Ok(await w.Rte.PutAsJsonAsync("/api/v1/slack/credentials", new { botToken = Token, signingSecret = Secret }));
        Assert.NotEqual(w.ConnectionId, Id(again));
        Assert.Equal("Disabled", again.GetProperty("status").GetString());
    }

    [Fact]
    public async Task A_stale_If_Match_is_409_with_the_current_connection_and_enabling_checks_the_stored_token_still_works()
    {
        using var w = await Make(enable: false);
        var conn = await State(w.Rte, "connection");
        var stale = await Send(w.Rte, HttpMethod.Post, $"/api/v1/slack/connections/{w.ConnectionId}:enable", null, Ver(conn) + 5);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        w.Slack.FailAuth = new ConnectorException(ConnectorErrorKind.Auth, "Slack refused the bot token (token_revoked)");
        Assert.Equal("SlackCredentialsInvalid", await Guard(await Send(w.Rte, HttpMethod.Post, $"/api/v1/slack/connections/{w.ConnectionId}:enable", null, Ver(conn))));
        Assert.Equal("Disabled", Scalar(w.F, "SELECT Status FROM SlackConnections"));
        w.Slack.FailAuth = null;
        Assert.Equal("Active", (await Ok(await Send(w.Rte, HttpMethod.Post, $"/api/v1/slack/connections/{w.ConnectionId}:enable", null, Ver(conn)))).GetProperty("status").GetString());
        Assert.Equal("SlackChannelInvalid", await Guard(await Send(w.Rte, HttpMethod.Put, $"/api/v1/slack/connections/{w.ConnectionId}/channels", new { announcementChannelId = "announcements", announcementChannelName = "announcements" }, Ver(await State(w.Rte, "connection")))));
    }
}
