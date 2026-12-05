using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using ReleaseMgmt.Domain.Sync;
using ReleaseMgmt.Infrastructure.Slack;
using ReleaseMgmt.Infrastructure.Sync;

namespace ReleaseMgmt.Infrastructure.Tests;

/// <summary>
/// REOS-173: the Slack Web API client against recorded HTTP answers (never the live API: no test opens a socket) and Slack's request signature. Slack answers HTTP 200 with <c>ok:false</c> for most failures, so each error code is mapped to
/// the class the connectors use; a real 429 keeps Slack's Retry-After; no message, however it fails, ever carries the bot token; a response address that is not a Slack host is never called.
/// </summary>
public class SlackWebApiTests
{
    private const string Token = "xoxb-1111-2222-CANARYtoken";

    private sealed class Recorded : HttpMessageHandler
    {
        public List<(HttpMethod Method, Uri Uri, string? Auth, string Body)> Requests { get; } = [];
        public Queue<HttpResponseMessage> Answers { get; } = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add((request.Method, request.RequestUri!, request.Headers.Authorization?.ToString(), request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct)));
            return Answers.Count > 0 ? Answers.Dequeue() : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") };
        }
        public void Json(string json, HttpStatusCode status = HttpStatusCode.OK) => Answers.Enqueue(new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
    }

    private sealed class Fake(HttpMessageHandler h) : IHttpClientFactory { public HttpClient CreateClient(string name) => new(h, disposeHandler: false); }

    private static SlackWebApi Api(Recorded h) => new(new Fake(h), SyncOptions.From(new ConfigurationBuilder().Build()), SlackOptions.Default, TimeProvider.System);

    // ---- the signature ----------------------------------------------------------------------------------------------------------------

    [Fact]
    public void The_signature_is_v0_and_the_HMAC_of_version_timestamp_and_the_raw_body_and_matches_an_independent_computation()
    {
        // computed outside this code base: python3 hmac.new(b"s3cr3t", b"v0:1700000000:a=b&c=d%20e", sha256)
        const string expected = "v0=3d65a2a9e642aac022a2ff476bbf9024a5a03f75fe5b4a8b8202dd6d5524dfbf";
        var body = Encoding.UTF8.GetBytes("a=b&c=d%20e");
        Assert.Equal(expected, SlackSignature.Compute("s3cr3t", "1700000000", body));
        Assert.Equal(SlackSignatureResult.Ok, SlackSignature.Verify("s3cr3t", "1700000000", body, expected, 1700000100, 300));
    }

    [Fact]
    public void A_wrong_secret_a_changed_body_missing_headers_and_a_replay_are_each_refused_and_the_window_is_judged_only_after_the_MAC_matches()
    {
        var body = Encoding.UTF8.GetBytes("a=b");
        var sig = SlackSignature.Compute("s3cr3t", "1700000000", body);
        Assert.Equal(SlackSignatureResult.Invalid, SlackSignature.Verify("other", "1700000000", body, sig, 1700000000, 300));
        Assert.Equal(SlackSignatureResult.Invalid, SlackSignature.Verify("s3cr3t", "1700000000", Encoding.UTF8.GetBytes("a=c"), sig, 1700000000, 300));
        Assert.Equal(SlackSignatureResult.Invalid, SlackSignature.Verify("s3cr3t", null, body, sig, 1700000000, 300));
        Assert.Equal(SlackSignatureResult.Invalid, SlackSignature.Verify("s3cr3t", "1700000000", body, null, 1700000000, 300));
        Assert.Equal(SlackSignatureResult.Invalid, SlackSignature.Verify("s3cr3t", "soon", body, sig, 1700000000, 300));
        Assert.Equal(SlackSignatureResult.Invalid, SlackSignature.Verify("s3cr3t", "1700000000", body, "v0=00", 1700009999, 300));   // a forgery far outside the window is still just invalid: no hint about the window
        Assert.Equal(SlackSignatureResult.Stale, SlackSignature.Verify("s3cr3t", "1700000000", body, sig, 1700000301, 300));
        Assert.Equal(SlackSignatureResult.Stale, SlackSignature.Verify("s3cr3t", "1700000000", body, sig, 1699999699, 300));
        Assert.Equal(SlackSignatureResult.Ok, SlackSignature.Verify("s3cr3t", "1700000000", body, sig.ToUpperInvariant().Replace("V0=", "v0="), 1700000300, 300));
    }

    [Fact]
    public void Text_is_made_safe_for_Slack_s_control_sequences_and_ids_are_checked()
    {
        Assert.Equal("&lt;!channel&gt; &amp; &lt;https://x.example|click&gt;", SlackNames.Safe("<!channel> & <https://x.example|click>"));
        Assert.True(SlackNames.IsChannelId("C0123ABCD")); Assert.True(SlackNames.IsChannelId("G0123ABCD")); Assert.False(SlackNames.IsChannelId("general")); Assert.False(SlackNames.IsChannelId("U0123"));
        Assert.True(SlackNames.IsUserId("U0123ABCD")); Assert.True(SlackNames.IsUserId("W0123ABCD")); Assert.False(SlackNames.IsUserId("u0123")); Assert.False(SlackNames.IsUserId(null));
        Assert.True(SlackNames.IsTeamId("T01ACME")); Assert.False(SlackNames.IsTeamId("T01-ACME"));
    }

    // ---- the calls --------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task auth_test_post_message_and_user_lookup_send_the_bearer_token_only_to_Slack_and_read_what_they_need()
    {
        var h = new Recorded();
        var api = Api(h);
        h.Json("{\"ok\":true,\"team_id\":\"T01ACME\",\"team\":\"Acme\",\"user_id\":\"U0BOT1\"}");
        var info = await api.AuthTestAsync(Token, default);
        Assert.Equal(new SlackAuthInfo("T01ACME", "Acme", "U0BOT1"), info);
        h.Json("{\"ok\":true,\"ts\":\"1733310000.000100\"}");
        var blocks = new JsonArray(new JsonObject { ["type"] = "section" });
        Assert.Equal("1733310000.000100", await api.PostMessageAsync(Token, "C0ANN", "Hello", blocks, default));
        h.Json("{\"ok\":true,\"user\":{\"is_bot\":false,\"deleted\":false,\"real_name\":\"Rae T\",\"profile\":{\"email\":\"Rae.T@Acme.Example\",\"display_name\":\"\"}}}");
        var u = await api.GetUserAsync(Token, "U0RAE", default);
        Assert.Equal(new SlackUserProfile("U0RAE", "rae.t@acme.example", "Rae T", false, false), u);   // the email is lower case: it is what a person is matched by
        h.Json("{\"ok\":true}");
        await api.OpenModalAsync(Token, "1.2.t", new JsonObject { ["type"] = "modal" }, default);

        Assert.All(h.Requests, r => { Assert.Equal("Bearer " + Token, r.Auth); Assert.Equal("slack.com", r.Uri.Host); Assert.Equal("https", r.Uri.Scheme); Assert.Equal(HttpMethod.Post, r.Method); });
        Assert.Equal(["/api/auth.test", "/api/chat.postMessage", "/api/users.info", "/api/views.open"], h.Requests.Select(r => r.Uri.AbsolutePath));
        var post = JsonNode.Parse(h.Requests[1].Body)!;
        Assert.Equal("C0ANN", post["channel"]!.GetValue<string>());
        Assert.Equal("Hello", post["text"]!.GetValue<string>());
        Assert.False(post["unfurl_links"]!.GetValue<bool>());   // a link in an announcement is not fetched and expanded
        Assert.False(post["link_names"]!.GetValue<bool>());     // @name in text is not turned into a mention
        Assert.Equal("section", post["blocks"]![0]!["type"]!.GetValue<string>());
        Assert.Equal("user=U0RAE", h.Requests[2].Body);
    }

    [Theory]
    [InlineData("invalid_auth", ConnectorErrorKind.Auth)]
    [InlineData("token_revoked", ConnectorErrorKind.Auth)]
    [InlineData("missing_scope", ConnectorErrorKind.Auth)]
    [InlineData("channel_not_found", ConnectorErrorKind.NotFound)]
    [InlineData("not_in_channel", ConnectorErrorKind.NotFound)]
    [InlineData("is_archived", ConnectorErrorKind.NotFound)]
    [InlineData("expired_trigger_id", ConnectorErrorKind.NotFound)]
    [InlineData("ratelimited", ConnectorErrorKind.RateLimited)]
    [InlineData("internal_error", ConnectorErrorKind.Server)]
    public async Task Slack_s_ok_false_errors_become_the_class_the_connectors_use_and_never_carry_the_token(string error, ConnectorErrorKind kind)
    {
        var h = new Recorded(); h.Json($"{{\"ok\":false,\"error\":\"{error}\"}}");
        var ex = await Assert.ThrowsAsync<ConnectorException>(() => Api(h).PostMessageAsync(Token, "C0ANN", "Hello", null, default));
        Assert.Equal(kind, ex.Kind);
        Assert.DoesNotContain("CANARY", ex.Message);
        Assert.DoesNotContain("xoxb", ex.Message);
        Assert.DoesNotContain("slack.com", ex.Message);
    }

    [Fact]
    public async Task A_real_429_keeps_Slack_s_Retry_After_so_the_queue_waits_that_long_and_a_server_error_or_non_JSON_answer_is_classified_not_leaked()
    {
        var h = new Recorded();
        var limited = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("{\"ok\":false,\"error\":\"ratelimited\"}", Encoding.UTF8, "application/json") };
        limited.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(17));
        h.Answers.Enqueue(limited);
        var ex = await Assert.ThrowsAsync<ConnectorException>(() => Api(h).PostMessageAsync(Token, "C0ANN", "Hello", null, default));
        Assert.Equal(ConnectorErrorKind.RateLimited, ex.Kind);
        Assert.Equal(TimeSpan.FromSeconds(17), ex.RetryAfter);
        h.Answers.Enqueue(new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("<html>secret page</html>") });
        Assert.Equal(ConnectorErrorKind.Server, (await Assert.ThrowsAsync<ConnectorException>(() => Api(h).AuthTestAsync(Token, default))).Kind);
        h.Answers.Enqueue(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("not json") });
        var parse = await Assert.ThrowsAsync<ConnectorException>(() => Api(h).AuthTestAsync(Token, default));
        Assert.Equal(ConnectorErrorKind.Parse, parse.Kind);
        Assert.DoesNotContain("secret page", parse.Message);
    }

    [Fact]
    public async Task An_auth_test_answer_without_a_workspace_or_bot_user_and_a_post_without_a_timestamp_are_parse_errors()
    {
        var h = new Recorded();
        h.Json("{\"ok\":true,\"team\":\"Acme\"}");
        Assert.Equal(ConnectorErrorKind.Parse, (await Assert.ThrowsAsync<ConnectorException>(() => Api(h).AuthTestAsync(Token, default))).Kind);
        h.Json("{\"ok\":true}");
        Assert.Equal(ConnectorErrorKind.Parse, (await Assert.ThrowsAsync<ConnectorException>(() => Api(h).PostMessageAsync(Token, "C0ANN", "Hello", null, default))).Kind);
    }

    [Fact]
    public async Task A_response_address_is_called_only_when_it_is_a_Slack_host_and_only_the_answer_text_is_sent()
    {
        var h = new Recorded();
        var api = Api(h);
        foreach (var bad in new[] { "http://hooks.slack.com/actions/T/1/x", "https://evil.example/actions/T/1/x", "https://hooks.slack.com.evil.example/x", "https://user:pw@hooks.slack.com/x", "not a url", "" })
            Assert.Equal(ConnectorErrorKind.Network, (await Assert.ThrowsAsync<ConnectorException>(() => api.RespondAsync(bad, "hi", default))).Kind);
        Assert.Empty(h.Requests);   // nothing was sent to any of them
        await api.RespondAsync("https://hooks.slack.com/actions/T01ACME/1/abc", "Recorded: you approved the seat", default);
        var r = Assert.Single(h.Requests);
        Assert.Equal("hooks.slack.com", r.Uri.Host);
        Assert.Null(r.Auth);   // no token goes to the response address
        var body = JsonNode.Parse(r.Body)!;
        Assert.Equal("ephemeral", body["response_type"]!.GetValue<string>());
        Assert.False(body["replace_original"]!.GetValue<bool>());
        h.Answers.Enqueue(new HttpResponseMessage(HttpStatusCode.NotFound));
        Assert.Equal(ConnectorErrorKind.NotFound, (await Assert.ThrowsAsync<ConnectorException>(() => api.RespondAsync("https://hooks.slack.com/actions/T/1/x", "hi", default))).Kind);
    }

    [Fact]
    public void The_options_default_to_off_the_real_Slack_api_the_Slack_response_host_and_a_five_minute_window_and_refuse_nonsense()
    {
        var o = SlackOptions.Default;
        Assert.False(o.Enabled);
        Assert.Equal("https://slack.com/api/", o.ApiBase.ToString());
        Assert.Equal(["hooks.slack.com"], o.ResponseHosts);
        Assert.Equal(300, o.ToleranceSeconds);
        Assert.Throws<InvalidOperationException>(() => SlackOptions.From(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Slack:ToleranceSeconds"] = "5" }).Build()));
        Assert.Throws<InvalidOperationException>(() => SlackOptions.From(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Slack:ApiBaseUrl"] = "nope" }).Build()));
        Assert.Equal("SlackSecret { BotToken = ***, SigningSecret = *** }", new SlackSecret("xoxb-secret", "sign").ToString());
    }
}
