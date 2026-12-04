using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ReleaseMgmt.Domain.Sync;
using ReleaseMgmt.Infrastructure.Sync;

namespace ReleaseMgmt.Infrastructure.Slack;

/// <summary>
/// The Slack Web API over the one bounded connector path (<see cref="ConnectorHttp"/>: timeout, size cap, no redirects, failures mapped to a class with no URL, header or body in the message). Slack answers HTTP 200 with
/// <c>{"ok":false,"error":"..."}</c> for most failures, so those are mapped here: a bad or revoked token is Auth, a channel the bot cannot see is NotFound, <c>ratelimited</c> is RateLimited. A real HTTP 429 carries Slack's
/// <c>Retry-After</c> (ConnectorHttp keeps it), which the job queue uses to wait as long as Slack asked; ReleaseOS never retries in a tight loop on its own. Methods used are all Tier 2 or 3 (auth.test, users.info, views.open) or
/// chat.postMessage (about one message a second per channel): a workspace that posts a few announcements a day is far below any limit, including the lower limits Slack applies to apps that are not in the Marketplace.
/// </summary>
public sealed class SlackWebApi(IHttpClientFactory http, SyncOptions sync, SlackOptions options, TimeProvider time) : ISlackWebApi
{
    private ConnectorHttp Client() => new(http, sync, time, "Slack", options.ApiBase);

    private static StringContent Json(JsonNode body) => new(body.ToJsonString(), new UTF8Encoding(false), "application/json");

    private async Task<JsonElement> CallAsync(string method, string botToken, JsonNode body, CancellationToken ct)
    {
        using var doc = await Client().SendJsonAsync(HttpMethod.Post, method, Json(body), "Bearer " + botToken, ct);
        var r = doc.RootElement;
        if (r.ValueKind != JsonValueKind.Object || !r.TryGetProperty("ok", out var ok)) throw new ConnectorException(ConnectorErrorKind.Parse, "Slack's answer has no ok flag");
        if (ok.ValueKind == JsonValueKind.True) return r.Clone();
        var error = r.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() ?? "" : "";
        throw Map(error);
    }

    /// <summary>Slack's error codes as a class and a readable message. The code itself is safe (a fixed word); it is named so an administrator can look it up.</summary>
    public static ConnectorException Map(string error) => error switch
    {
        "invalid_auth" or "not_authed" or "account_inactive" or "token_revoked" or "token_expired" or "missing_scope" or "no_permission" or "not_allowed_token_type" =>
            new(ConnectorErrorKind.Auth, $"Slack refused the bot token or it lacks a permission ({error}); enter the credentials again or reinstall the app"),
        "channel_not_found" or "not_in_channel" or "is_archived" or "user_not_found" or "users_not_found" =>
            new(ConnectorErrorKind.NotFound, $"Slack cannot find or reach that channel or user ({error}); invite the bot to the channel or choose another"),
        "ratelimited" or "rate_limited" => new(ConnectorErrorKind.RateLimited, "Slack is rate limiting requests", retryAfter: TimeSpan.FromSeconds(30)),
        "expired_trigger_id" or "trigger_expired" or "invalid_trigger_id" => new(ConnectorErrorKind.NotFound, $"The Slack form could not be opened ({error}); press the button again"),
        _ => new(ConnectorErrorKind.Server, $"Slack answered with an error ({(error.Length is > 0 and <= 60 && error.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') ? error : "unknown")})"),
    };

    public async Task<SlackAuthInfo> AuthTestAsync(string botToken, CancellationToken ct)
    {
        var r = await CallAsync("auth.test", botToken, new JsonObject(), ct);
        string? S(string n) => r.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        var team = S("team_id"); var user = S("user_id"); var name = S("team");
        if (!SlackNames.IsTeamId(team) || !SlackNames.IsUserId(user) || string.IsNullOrWhiteSpace(name)) throw new ConnectorException(ConnectorErrorKind.Parse, "Slack's auth.test answer has no workspace or bot user");
        return new(team!, SlackNames.Cut(name, 100), user!);
    }

    public async Task<string> PostMessageAsync(string botToken, string channelId, string text, JsonArray? blocks, CancellationToken ct)
    {
        var body = new JsonObject { ["channel"] = channelId, ["text"] = text, ["unfurl_links"] = false, ["unfurl_media"] = false, ["link_names"] = false };
        if (blocks is not null) body["blocks"] = blocks.DeepClone();
        var r = await CallAsync("chat.postMessage", botToken, body, ct);
        return r.TryGetProperty("ts", out var ts) && ts.ValueKind == JsonValueKind.String && ts.GetString() is { Length: >= 3 and <= 40 } t ? t : throw new ConnectorException(ConnectorErrorKind.Parse, "Slack's answer has no message timestamp");
    }

    public async Task<SlackUserProfile> GetUserAsync(string botToken, string userId, CancellationToken ct)
    {
        using var doc = await Client().SendJsonAsync(HttpMethod.Post, "users.info", new FormUrlEncodedContent([KeyValuePair.Create("user", userId)]), "Bearer " + botToken, ct);
        var r = doc.RootElement;
        if (r.ValueKind != JsonValueKind.Object || !r.TryGetProperty("ok", out var ok)) throw new ConnectorException(ConnectorErrorKind.Parse, "Slack's answer has no ok flag");
        if (ok.ValueKind != JsonValueKind.True) throw Map(r.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() ?? "" : "");
        var u = r.TryGetProperty("user", out var uu) && uu.ValueKind == JsonValueKind.Object ? uu : throw new ConnectorException(ConnectorErrorKind.Parse, "Slack's answer has no user");
        var profile = u.TryGetProperty("profile", out var p) && p.ValueKind == JsonValueKind.Object ? p : default;
        string? Str(JsonElement o, string n) => o.ValueKind == JsonValueKind.Object && o.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        bool Flag(string n) => u.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.True;
        return new(userId, Str(profile, "email")?.Trim().ToLowerInvariant(), Str(profile, "display_name") is { Length: > 0 } d ? d : Str(u, "real_name"), Flag("is_bot") || Flag("is_app_user"), Flag("deleted"));
    }

    public async Task OpenModalAsync(string botToken, string triggerId, JsonObject view, CancellationToken ct) =>
        await CallAsync("views.open", botToken, new JsonObject { ["trigger_id"] = triggerId, ["view"] = view.DeepClone() }, ct);

    public async Task RespondAsync(string responseUrl, string text, CancellationToken ct)
    {
        if (!Uri.TryCreate(responseUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(uri.UserInfo) || !options.ResponseHosts.Any(h => string.Equals(h, uri.IdnHost, StringComparison.OrdinalIgnoreCase)))
            throw new ConnectorException(ConnectorErrorKind.Network, "The response address is not a Slack address ReleaseOS may call");
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timer.CancelAfter(sync.Timeout);
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, uri) { Content = Json(new JsonObject { ["response_type"] = "ephemeral", ["replace_original"] = false, ["text"] = text }) };
            req.Headers.UserAgent.Add(new ProductInfoHeaderValue("ReleaseOS", "1"));
            using var res = await http.CreateClient(ConnectorHttp.ClientName).SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timer.Token);   // the answer is the word "ok": never read
            var status = (int)res.StatusCode;
            if (status is >= 200 and < 300) return;
            var kind = ConnectorErrorClassifier.FromHttpStatus(status) ?? ConnectorErrorKind.Server;
            throw new ConnectorException(kind, $"Slack answered the response address with HTTP {status}", status, kind == ConnectorErrorKind.RateLimited ? res.Headers.RetryAfter?.Delta : null);
        }
        catch (ConnectorException) { throw; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new ConnectorException(ConnectorErrorKind.Timeout, "Slack did not answer in time"); }
        catch (HttpRequestException ex) { throw new ConnectorException(ConnectorErrorKind.Network, $"Could not reach Slack ({ex.GetType().Name})"); }
    }
}
