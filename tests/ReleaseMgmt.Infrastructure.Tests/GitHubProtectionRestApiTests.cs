using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using ReleaseMgmt.Domain.Sync;
using ReleaseMgmt.Infrastructure.GitHub;
using ReleaseMgmt.Infrastructure.GitHub.Protection;

namespace ReleaseMgmt.Infrastructure.Tests;

/// <summary>
/// REOS-171: the GitHub client of the protection rule against recorded HTTP answers (never the live API: no test opens a socket). The one write is the answer to a deployment: the shape GitHub documents (environment_name, state, comment) goes to the
/// repository's run, authorised by an installation token that is cached; a request GitHub no longer waits for (422) and a rate limit keep their class; no message, however it fails, carries a key, a JWT or a token.
/// </summary>
public class GitHubProtectionRestApiTests
{
    private static readonly string Pem = RSA.Create(2048).ExportRSAPrivateKeyPem();
    private const string InstallToken = "ghs_CANARYinstallationtoken";

    private sealed class Recorded : HttpMessageHandler
    {
        public List<(HttpMethod Method, Uri Uri, string? Auth, string Body)> Requests { get; } = [];
        public Queue<HttpResponseMessage> Answers { get; } = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add((request.Method, request.RequestUri!, request.Headers.Authorization?.ToString(), request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct)));
            return Answers.Count > 0 ? Answers.Dequeue() : new HttpResponseMessage(HttpStatusCode.NoContent);
        }
        public void Json(string json, HttpStatusCode status = HttpStatusCode.OK) => Answers.Enqueue(new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        public void Token(string expires = "2099-01-01T00:00:00Z") => Json($"{{\"token\":\"{InstallToken}\",\"expires_at\":\"{expires}\"}}", HttpStatusCode.Created);
    }

    private sealed class Fake(HttpMessageHandler h) : IHttpClientFactory { public HttpClient CreateClient(string name) => new(h, disposeHandler: false); }
    private static GitHubProtectionRestApi Api(Recorded h) => new(new Fake(h), GitHubOptions.From(new ConfigurationBuilder().Build()), TimeProvider.System);

    [Fact]
    public async Task An_answer_is_the_documented_POST_with_an_installation_token_and_the_token_is_asked_for_once()
    {
        var h = new Recorded(); h.Token();
        var api = Api(h);
        await api.ReviewAsync(55, Pem, 1001, "acme/shop", 9_000_000_001, "production", true, "ReleaseOS approved this deployment.", default);
        await api.ReviewAsync(55, Pem, 1001, "acme/shop", 9_000_000_002, "Production", false, "ReleaseOS rejected: \"quoted\"", default);
        Assert.Equal(3, h.Requests.Count);   // one token, two answers
        var (tm, tu, ta, _) = h.Requests[0];
        Assert.Equal((HttpMethod.Post, "https://api.github.com/app/installations/1001/access_tokens"), (tm, tu.ToString()));
        Assert.StartsWith("Bearer ey", ta);   // the App's JWT
        var (m, u, auth, body) = h.Requests[1];
        Assert.Equal((HttpMethod.Post, "https://api.github.com/repos/acme/shop/actions/runs/9000000001/deployment_protection_rule", "Bearer " + InstallToken), (m, u.ToString(), auth));
        using (var doc = JsonDocument.Parse(body))
        {
            Assert.Equal(["environment_name", "state", "comment"], doc.RootElement.EnumerateObject().Select(p => p.Name));
            Assert.Equal(("production", "approved"), (doc.RootElement.GetProperty("environment_name").GetString(), doc.RootElement.GetProperty("state").GetString()));
        }
        using var second = JsonDocument.Parse(h.Requests[2].Body);
        Assert.Equal(("Production", "rejected", "ReleaseOS rejected: \"quoted\""), (second.RootElement.GetProperty("environment_name").GetString(), second.RootElement.GetProperty("state").GetString(), second.RootElement.GetProperty("comment").GetString()));
        Assert.DoesNotContain(h.Requests, r => r.Method != HttpMethod.Post && r.Uri.AbsolutePath.Contains("deployment_protection_rule"));
    }

    [Fact]
    public async Task A_deployment_GitHub_no_longer_waits_for_is_422_and_says_so_and_a_revoked_token_is_asked_for_once_more()
    {
        var h = new Recorded(); h.Token(); h.Json("{\"message\":\"Unprocessable\"}", HttpStatusCode.UnprocessableEntity);
        var ex = await Assert.ThrowsAsync<ConnectorException>(() => Api(h).ReviewAsync(55, Pem, 1001, "acme/shop", 9, "production", true, "ok", default));
        Assert.Equal(422, ex.HttpStatus); Assert.Contains("no longer waiting", ex.Message);
        // 401 on the answer: the cached token is dropped, a new one is requested and the answer is sent again
        h = new Recorded(); h.Token(); h.Json("{}", HttpStatusCode.Unauthorized); h.Token(); h.Json("{}", HttpStatusCode.OK);
        await Api(h).ReviewAsync(55, Pem, 1001, "acme/shop", 9, "production", true, "ok", default);
        Assert.Equal(4, h.Requests.Count);
        var gone = new Recorded(); gone.Token(); gone.Json("{}", HttpStatusCode.NotFound);
        Assert.Equal(ConnectorErrorKind.NotFound, (await Assert.ThrowsAsync<ConnectorException>(() => Api(gone).ReviewAsync(55, Pem, 1001, "acme/shop", 9, "production", true, "ok", default))).Kind);
    }

    [Fact]
    public async Task A_rate_limit_keeps_GitHubs_wait_and_other_failures_keep_their_class_and_no_message_carries_a_secret()
    {
        var h = new Recorded(); h.Token();
        h.Answers.Enqueue(new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Headers = { RetryAfter = new(TimeSpan.FromSeconds(42)) } });
        var ex = await Assert.ThrowsAsync<ConnectorException>(() => Api(h).ReviewAsync(55, Pem, 1001, "acme/shop", 9, "production", true, "ok", default));
        Assert.Equal((ConnectorErrorKind.RateLimited, TimeSpan.FromSeconds(42)), (ex.Kind, ex.RetryAfter!.Value));
        foreach (var (status, kind) in new[] { (HttpStatusCode.Forbidden, ConnectorErrorKind.Auth), (HttpStatusCode.InternalServerError, ConnectorErrorKind.Server), (HttpStatusCode.BadGateway, ConnectorErrorKind.Server) })
        {
            var r = new Recorded(); r.Token(); r.Json("{\"message\":\"x " + InstallToken + "\"}", status);
            var e = await Assert.ThrowsAsync<ConnectorException>(() => Api(r).ReviewAsync(55, Pem, 1001, "acme/shop", 9, "production", true, "ok", default));
            Assert.Equal(kind, e.Kind);
            Assert.DoesNotContain("CANARY", e.Message); Assert.DoesNotContain("BEGIN", e.Message); Assert.DoesNotContain("Bearer", e.Message); Assert.DoesNotContain("api.github.com", e.Message);
        }
        var bad = await Assert.ThrowsAsync<ConnectorException>(() => Api(new Recorded()).ReviewAsync(55, Pem, 1001, "not a repo", 9, "production", true, "ok", default));
        Assert.Equal(ConnectorErrorKind.Parse, bad.Kind);
        var token = new Recorded(); token.Json("{\"expires_at\":\"2099-01-01T00:00:00Z\"}", HttpStatusCode.Created);
        Assert.Equal(ConnectorErrorKind.Parse, (await Assert.ThrowsAsync<ConnectorException>(() => Api(token).ReviewAsync(55, Pem, 1001, "acme/shop", 9, "production", true, "ok", default))).Kind);
    }

    [Fact]
    public async Task The_App_is_read_with_its_JWT_and_what_GitHub_says_it_holds_is_returned()
    {
        var h = new Recorded(); h.Json("{\"id\":55,\"slug\":\"releaseos-gate\",\"permissions\":{\"metadata\":\"read\",\"deployments\":\"write\"},\"events\":[\"deployment_protection_rule\"]}");
        var info = await Api(h).GetAppAsync(55, Pem, default);
        Assert.Equal((55L, "releaseos-gate"), (info.AppId, info.Slug));
        Assert.Equal("write", info.Permissions["deployments"]); Assert.Equal(["deployment_protection_rule"], info.Events);
        var (m, u, auth, _) = Assert.Single(h.Requests);
        Assert.Equal((HttpMethod.Get, "https://api.github.com/app"), (m, u.ToString())); Assert.StartsWith("Bearer ey", auth);
        var junk = new Recorded(); junk.Json("{\"id\":0}");
        Assert.Equal(ConnectorErrorKind.Parse, (await Assert.ThrowsAsync<ConnectorException>(() => Api(junk).GetAppAsync(55, Pem, default))).Kind);
        var denied = new Recorded(); denied.Json("{}", HttpStatusCode.Unauthorized);
        Assert.Equal(ConnectorErrorKind.Auth, (await Assert.ThrowsAsync<ConnectorException>(() => Api(denied).GetAppAsync(55, Pem, default))).Kind);
    }

    [Fact]
    public void The_credentials_never_print_their_values()
    {
        var s = new GitHubProtectionSecret("-----BEGIN KEY CANARY", "CANARYsecret");
        Assert.DoesNotContain("CANARY", s.ToString());
    }
}
