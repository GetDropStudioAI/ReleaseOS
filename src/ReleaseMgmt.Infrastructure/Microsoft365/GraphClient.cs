using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Sync;
using ReleaseMgmt.Infrastructure.Sync;

namespace ReleaseMgmt.Infrastructure.Microsoft365;

/// <summary>Configuration keys of the Microsoft 365 write-back (REOS-172, docs/MICROSOFT365.md).</summary>
public static class Microsoft365Config
{
    public const string EnabledKey = "Connectors:Microsoft365:Writeback:Enabled", IntervalKey = "Connectors:Microsoft365:Writeback:IntervalSeconds", MaxAttemptsKey = "Connectors:Microsoft365:Writeback:MaxAttempts",
        GraphBaseKey = "Connectors:Microsoft365:GraphBaseUrl", LoginBaseKey = "Connectors:Microsoft365:LoginBaseUrl", RequestsPerSecondKey = "Connectors:Microsoft365:RequestsPerSecond", BurstKey = "Connectors:Microsoft365:Burst",
        SendingGraceKey = "Connectors:Microsoft365:SendingGraceMinutes", QueueKey = "Jobs:Queue:Microsoft365";
    public const string DefaultGraphBase = "https://graph.microsoft.com/v1.0", DefaultLoginBase = "https://login.microsoftonline.com";
    /// <summary>The job type and schedule name on the durable queue (docs/JOB_QUEUE.md, "Adding a service").</summary>
    public const string PassJobType = "m365.pass";

    /// <summary>The host kill switch: false stops every write in every workspace whatever a workspace's setting says.</summary>
    public static bool HostEnabled(IConfiguration c) => !string.Equals(c[EnabledKey], "false", StringComparison.OrdinalIgnoreCase);
    public static bool OnQueue(IConfiguration c) => string.Equals(c[QueueKey], "true", StringComparison.OrdinalIgnoreCase);
    public static int MaxAttempts(IConfiguration c) => int.TryParse(c[MaxAttemptsKey], out var n) ? Math.Clamp(n, 1, 20) : 5;
    public static TimeSpan Interval(IConfiguration c) => TimeSpan.FromSeconds(Num(c[IntervalKey], 30, 0.05, 3600));
    public static string GraphBase(IConfiguration c) => (c[GraphBaseKey] ?? DefaultGraphBase).TrimEnd('/');
    public static string LoginBase(IConfiguration c) => (c[LoginBaseKey] ?? DefaultLoginBase).TrimEnd('/');
    /// <summary>The token bucket in front of Graph: requests per second and burst. Graph's own limits are per app and mailbox (4 concurrent requests per mailbox); a pass sends one at a time, so this only smooths bursts.</summary>
    public static (int Burst, double PerSecond) Bucket(IConfiguration c) => ((int)Num(c[BurstKey], 8, 1, 1000), Num(c[RequestsPerSecondKey], 4, 0.1, 1000));
    /// <summary>How long a post may stay Sending before it is taken to be lost (the process died between the request and the answer).</summary>
    public static TimeSpan SendingGrace(IConfiguration c) => TimeSpan.FromMinutes(Num(c[SendingGraceKey], 10, 0, 1440));
    private static double Num(string? s, double dflt, double min, double max) =>
        double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? Math.Clamp(v, min, max) : dflt;
}

/// <summary>Microsoft refused to renew the saved sign-in: the consent was withdrawn, the account was disabled or its password reset, or the app's client secret expired. Nothing can be written until an administrator connects again.</summary>
public sealed class ConsentRevokedException(string message, int? httpStatus = null) : Exception(message)
{
    public int? HttpStatus { get; } = httpStatus;
}

/// <summary>The saved sign-in. The refresh token rotates, so the set is rewritten on every refresh. Lives in the per-tenant secrets store only.</summary>
public sealed record Microsoft365Tokens(string Access, string Refresh, DateTime ExpiresAt, string Scope);

/// <summary>An Outlook event's id as Graph answered it.</summary>
public interface IGraphClient
{
    /// <summary>The id of the event that carries this ICS UID (an extended property ReleaseOS wrote), or null. Lets a Create whose answer was lost find its event instead of making a second.</summary>
    Task<string?> FindEventAsync(string? calendarId, string uid, CancellationToken ct);
    Task<string> CreateEventAsync(string? calendarId, Microsoft365EventValue e, CancellationToken ct);
    Task UpdateEventAsync(string eventId, Microsoft365EventValue e, CancellationToken ct);
    Task DeleteEventAsync(string eventId, CancellationToken ct);
    Task<string> PostChannelMessageAsync(string teamId, string channelId, Microsoft365PostValue p, CancellationToken ct);
}

public interface IGraphClientFactory
{
    /// <summary>Throws <see cref="ConnectorException"/> (Auth) when nothing is stored, <see cref="ConsentRevokedException"/> when Microsoft refuses to renew it, (Network) when a configured address is not allowed.</summary>
    Task<IGraphClient> CreateAsync(string entraTenantId, string clientId, CancellationToken ct);
}

/// <summary>
/// What ReleaseOS sends to Microsoft Graph (REOS-172): the calendar event calls and the one channel-message call. Every request goes through the bounded connector HTTP path (timeout, size cap, no redirects, failures that carry a status class and never a
/// URL, token or body), through a token bucket first, and a 401 with an expired token renews it once. The event's ICS UID is written as a single-value extended property and as the create's <c>transactionId</c>: a retried create finds or is refused as a duplicate.
/// </summary>
public sealed class GraphClient(ConnectorHttp http, Func<CancellationToken, Task<string>> authorization, Func<CancellationToken, Task>? renewAfterRefusal, TokenBucket bucket, TimeProvider time) : IGraphClient
{
    /// <summary>The property set ReleaseOS owns on an event, and its name: <c>String {guid} Name ReleaseOSUid</c>.</summary>
    public const string UidProperty = "String {c3a4b2f0-5d1e-4e9a-9f10-7a6d3b2e1c00} Name ReleaseOSUid";
    private static readonly JsonSerializerOptions Opt = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    private async Task ThrottleAsync(CancellationToken ct)
    {
        while (!bucket.TryTake(time.GetUtcNow().UtcDateTime, out var wait)) await Task.Delay(wait, time, ct);
    }

    private async Task<JsonDocument> SendAsync(HttpMethod method, string relative, object? body, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            await ThrottleAsync(ct);
            var auth = await authorization(ct);
            try
            {
                HttpContent? content = body is null ? null : new StringContent(JsonSerializer.Serialize(body, Opt), Encoding.UTF8, "application/json");
                return await http.SendJsonAsync(method, relative, content, auth, ct, allowEmpty: true);
            }
            catch (ConnectorException ex) when (ex.Kind == ConnectorErrorKind.Auth && ex.HttpStatus == 401 && attempt == 0 && renewAfterRefusal is not null)
            {
                await renewAfterRefusal(ct);   // a token revoked or expired early: one fresh token, then the request again
            }
        }
    }

    private static string Id(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 400) throw new ConnectorException(ConnectorErrorKind.NotFound, "The stored Microsoft 365 id is not usable");
        return Uri.EscapeDataString(id);
    }

    private static string EventsPath(string? calendarId) => calendarId is null ? "me/calendar/events" : $"me/calendars/{Id(calendarId)}/events";

    public async Task<string?> FindEventAsync(string? calendarId, string uid, CancellationToken ct)
    {
        var filter = $"singleValueExtendedProperties/any(ep: ep/id eq '{UidProperty}' and ep/value eq '{uid.Replace("'", "''")}')";
        using var doc = await SendAsync(HttpMethod.Get, $"{EventsPath(calendarId)}?$filter={Uri.EscapeDataString(filter)}&$select=id&$top=1", null, ct);
        if (!doc.RootElement.TryGetProperty("value", out var v) || v.ValueKind != JsonValueKind.Array || v.GetArrayLength() == 0) return null;
        return IdOf(v[0]);
    }

    public async Task<string> CreateEventAsync(string? calendarId, Microsoft365EventValue e, CancellationToken ct)
    {
        var body = EventBody(e);
        body["transactionId"] = Microsoft365Rules.TransactionId(e.Uid);
        body["singleValueExtendedProperties"] = new[] { new Dictionary<string, string> { ["id"] = UidProperty, ["value"] = e.Uid } };
        using var doc = await SendAsync(HttpMethod.Post, EventsPath(calendarId), body, ct);
        return IdOf(doc.RootElement) ?? throw new ConnectorException(ConnectorErrorKind.Parse, "Microsoft 365's answer to the create has no event id");
    }

    public async Task UpdateEventAsync(string eventId, Microsoft365EventValue e, CancellationToken ct)
    {
        using var _ = await SendAsync(HttpMethod.Patch, $"me/events/{Id(eventId)}", EventBody(e), ct);
    }

    public async Task DeleteEventAsync(string eventId, CancellationToken ct)
    {
        using var _ = await SendAsync(HttpMethod.Delete, $"me/events/{Id(eventId)}", null, ct);
    }

    public async Task<string> PostChannelMessageAsync(string teamId, string channelId, Microsoft365PostValue p, CancellationToken ct)
    {
        var body = new Dictionary<string, object?>
        {
            ["subject"] = p.Title,
            ["body"] = new Dictionary<string, string> { ["contentType"] = "html", ["content"] = Microsoft365Rules.PostHtml(p) },
        };
        using var doc = await SendAsync(HttpMethod.Post, $"teams/{Id(teamId)}/channels/{Id(channelId)}/messages", body, ct);
        return IdOf(doc.RootElement) ?? throw new ConnectorException(ConnectorErrorKind.Parse, "Microsoft 365's answer to the post has no message id");
    }

    private static string? IdOf(JsonElement e) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String && id.GetString() is { Length: > 0 and <= 400 } s ? s : null;

    /// <summary>The event as Graph takes it: the same subject, times, place and notes as its ICS event; no attendees, so Outlook mails nobody.</summary>
    public static Dictionary<string, object?> EventBody(Microsoft365EventValue e) => new()
    {
        ["subject"] = e.Subject,
        ["body"] = new Dictionary<string, string> { ["contentType"] = "text", ["content"] = e.Notes ?? "" },
        ["start"] = new Dictionary<string, string> { ["dateTime"] = Microsoft365Rules.GraphDateTime(e.Start), ["timeZone"] = "UTC" },
        ["end"] = new Dictionary<string, string> { ["dateTime"] = Microsoft365Rules.GraphDateTime(e.End), ["timeZone"] = "UTC" },
        ["isAllDay"] = e.IsAllDay,
        ["location"] = new Dictionary<string, string> { ["displayName"] = e.Location ?? "" },
        ["categories"] = e.Categories,
        ["showAs"] = e.ShowAs,
        ["isReminderOn"] = false,
        ["responseRequested"] = false,
    };
}

/// <summary>
/// The Entra app's sign-in (REOS-172): the authorization address an administrator is sent to (delegated, the three scopes of <see cref="Microsoft365Permissions"/>), the admin-consent address for a directory where users may not consent,
/// the code exchange, and the refresh. Refresh tokens rotate, so a refresh is serialised per workspace and the new set is stored before it is used. The client secret and the tokens are read from, and written to, the per-tenant secrets
/// store only (CLAUDE.md rule 11): never SQLite, configuration, a log, an audit row or an answer. A refusal to renew is a <see cref="ConsentRevokedException"/>.
/// </summary>
public sealed class Microsoft365OAuth(IHttpClientFactory httpFactory, ICredentialStore credentials, SyncOptions options, TimeProvider time, IConfiguration config, IHostEnvironment env)
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new();
    private static SemaphoreSlim Gate => Gates.GetOrAdd(WorkspaceScope.Current ?? WorkspaceIds.Default, _ => new SemaphoreSlim(1, 1));

    /// <summary>Login and Graph are fixed Microsoft hosts; a configured override (a test double, a sovereign cloud) is held to the connector URL rules.</summary>
    private ConnectorHttp Http(string baseUrl, string fixedDefault)
    {
        if (!string.Equals(baseUrl, fixedDefault, StringComparison.OrdinalIgnoreCase))
        {
            var problem = ConnectorUrlPolicy.Validate(baseUrl, env.IsDevelopment(), options);
            if (problem is not null) throw new ConnectorException(ConnectorErrorKind.Network, "The Microsoft 365 address is not allowed: " + problem);
        }
        return new ConnectorHttp(httpFactory, options, time, "Microsoft 365", ConnectorUrlPolicy.Normalize(baseUrl));
    }

    public ConnectorHttp GraphHttp() => Http(Microsoft365Config.GraphBase(config), Microsoft365Config.DefaultGraphBase);
    private ConnectorHttp LoginHttp() => Http(Microsoft365Config.LoginBase(config), Microsoft365Config.DefaultLoginBase);

    /// <summary>Where the signed-in administrator consents for the service account. <paramref name="state"/> comes back unchanged and is checked by the caller.</summary>
    public string AuthorizeUrl(string entraTenantId, string clientId, string redirectUri, string state) =>
        $"{Microsoft365Config.LoginBase(config)}/{entraTenantId}/oauth2/v2.0/authorize?client_id={Uri.EscapeDataString(clientId)}&response_type=code&response_mode=query&scope={Uri.EscapeDataString(Microsoft365Permissions.ScopeParameter)}" +
        $"&redirect_uri={Uri.EscapeDataString(redirectUri)}&state={Uri.EscapeDataString(state)}&prompt=consent";

    /// <summary>The per-tenant admin-consent address: a Global Administrator of the directory grants the three delegated permissions for everyone, once.</summary>
    public string AdminConsentUrl(string entraTenantId, string clientId, string redirectUri, string state) =>
        $"{Microsoft365Config.LoginBase(config)}/{entraTenantId}/v2.0/adminconsent?client_id={Uri.EscapeDataString(clientId)}&scope={Uri.EscapeDataString(Microsoft365Permissions.ScopeParameter)}" +
        $"&redirect_uri={Uri.EscapeDataString(redirectUri)}&state={Uri.EscapeDataString(state)}";

    private sealed record Answer(string Access, string? Refresh, int ExpiresIn, string Scope);

    private async Task<Answer> TokenAsync(string entraTenantId, Dictionary<string, string> form, CancellationToken ct)
    {
        using var content = new FormUrlEncodedContent(form);
        using var doc = await LoginHttp().SendJsonAsync(HttpMethod.Post, $"{Uri.EscapeDataString(entraTenantId)}/oauth2/v2.0/token", content, null, ct);
        var r = doc.RootElement;
        if (r.ValueKind != JsonValueKind.Object || !r.TryGetProperty("access_token", out var a) || a.ValueKind != JsonValueKind.String || a.GetString() is not { Length: > 0 } access)
            throw new ConnectorException(ConnectorErrorKind.Parse, "Microsoft's token answer has no access token");
        string? S(string n) => r.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        return new(access, S("refresh_token"), r.TryGetProperty("expires_in", out var e) && e.TryGetInt32(out var sec) ? sec : 3600, S("scope") ?? "");
    }

    /// <summary>Trades the authorization code for the token set, checks what was granted (exactly the requested scopes: a consent that carries a permission ReleaseOS did not ask for is refused and nothing is stored) and stores it.
    /// Returns the granted scope names.</summary>
    public async Task<string[]> ExchangeAsync(string entraTenantId, string clientId, string code, string redirectUri, bool outlook, bool teams, CancellationToken ct)
    {
        var secret = (await credentials.GetAsync(ExternalKeys.Microsoft365ClientSlot, ct))?.Secret
            ?? throw new ConnectorException(ConnectorErrorKind.Auth, "Enter the Entra app's client secret before connecting");
        Answer t;
        try
        {
            t = await TokenAsync(entraTenantId, new()
            {
                ["client_id"] = clientId, ["client_secret"] = secret, ["grant_type"] = "authorization_code", ["code"] = code, ["redirect_uri"] = redirectUri, ["scope"] = Microsoft365Permissions.ScopeParameter,
            }, ct);
        }
        catch (ConnectorException ex) when (ex.Kind is not (ConnectorErrorKind.RateLimited or ConnectorErrorKind.Timeout or ConnectorErrorKind.Network))
        { throw new ConnectorException(ConnectorErrorKind.Auth, $"Microsoft did not accept the authorization code (HTTP {ex.HttpStatus}); start the connection again", ex.HttpStatus); }
        if (t.Refresh is null) throw new ConnectorException(ConnectorErrorKind.Auth, "Microsoft sent no refresh token: the consent must include offline access");
        var granted = Microsoft365Permissions.Parse(t.Scope);
        var extra = Microsoft365Permissions.Unexpected(granted);
        if (extra.Count > 0) throw new ConnectorException(ConnectorErrorKind.Auth, $"The consent granted permissions ReleaseOS does not ask for ({string.Join(", ", extra)}); remove them from the app registration and connect again");
        var missing = Microsoft365Permissions.Missing(granted, outlook, teams);
        if (missing.Count > 0) throw new ConnectorException(ConnectorErrorKind.Auth, $"The consent did not include {string.Join(", ", missing)}; grant them and connect again");
        await StoreAsync(entraTenantId, new Microsoft365Tokens(t.Access, t.Refresh, time.GetUtcNow().UtcDateTime.AddSeconds(t.ExpiresIn), string.Join(' ', granted)), ct);
        return granted;
    }

    private Task StoreAsync(string entraTenantId, Microsoft365Tokens tokens, CancellationToken ct) =>
        credentials.SetAsync(ExternalKeys.Microsoft365TokenSlot, new ConnectorCredentials(ConnectorCredentials.OAuth, entraTenantId, JsonSerializer.Serialize(tokens)), ct);

    public static Microsoft365Tokens? Read(ConnectorCredentials c)
    {
        try { return JsonSerializer.Deserialize<Microsoft365Tokens>(c.Secret); }
        catch (JsonException) { return null; }
    }

    /// <summary>A token that is good for at least a minute, renewed first when it is not (or when <paramref name="force"/>). A refusal by Microsoft to renew is a <see cref="ConsentRevokedException"/>; throttling, a timeout or an unreachable
    /// Microsoft is a <see cref="ConnectorException"/> and changes nothing.</summary>
    public async Task<string> AccessTokenAsync(string entraTenantId, string clientId, CancellationToken ct, bool force = false)
    {
        var gate = Gate;
        await gate.WaitAsync(ct);
        try
        {
            var creds = await credentials.GetAsync(ExternalKeys.Microsoft365TokenSlot, ct) ?? throw new ConnectorException(ConnectorErrorKind.Auth, "No Microsoft 365 sign-in is stored; connect Microsoft 365 on the Integrations screen");
            var tokens = Read(creds) ?? throw new ConnectorException(ConnectorErrorKind.Auth, "The stored Microsoft 365 sign-in is not a token set; connect Microsoft 365 again");
            if (!force && tokens.ExpiresAt > time.GetUtcNow().UtcDateTime.AddMinutes(1)) return tokens.Access;
            var secret = (await credentials.GetAsync(ExternalKeys.Microsoft365ClientSlot, ct))?.Secret
                ?? throw new ConnectorException(ConnectorErrorKind.Auth, "The Microsoft 365 token expired and no client secret is stored; enter the Entra app's client secret and connect again");
            Answer t;
            try
            {
                t = await TokenAsync(entraTenantId, new()
                {
                    ["client_id"] = clientId, ["client_secret"] = secret, ["grant_type"] = "refresh_token", ["refresh_token"] = tokens.Refresh, ["scope"] = Microsoft365Permissions.ScopeParameter,
                }, ct);
            }
            catch (ConnectorException ex) when (ex.Kind is not (ConnectorErrorKind.RateLimited or ConnectorErrorKind.Timeout or ConnectorErrorKind.Network) && ex.HttpStatus is 400 or 401 or 403)
            {
                throw new ConsentRevokedException($"Microsoft refused to renew the Microsoft 365 sign-in (HTTP {ex.HttpStatus}): the consent may have been withdrawn, the account disabled or its password reset, or the app's client secret expired. Connect Microsoft 365 again", ex.HttpStatus);
            }
            var extra = Microsoft365Permissions.Unexpected(Microsoft365Permissions.Parse(t.Scope));
            if (extra.Count > 0) throw new ConsentRevokedException($"The renewed sign-in carries permissions ReleaseOS does not ask for ({string.Join(", ", extra)}); remove them from the app registration and connect again");
            var renewed = new Microsoft365Tokens(t.Access, t.Refresh ?? tokens.Refresh, time.GetUtcNow().UtcDateTime.AddSeconds(t.ExpiresIn), t.Scope.Length > 0 ? t.Scope : tokens.Scope);
            await StoreAsync(entraTenantId, renewed, ct);   // before it is used: the old refresh token may be dead once Microsoft has rotated it
            return renewed.Access;
        }
        finally { gate.Release(); }
    }
}

public sealed class GraphClientFactory(Microsoft365OAuth oauth, IConfiguration config, TimeProvider time) : IGraphClientFactory
{
    public Task<IGraphClient> CreateAsync(string entraTenantId, string clientId, CancellationToken ct)
    {
        var (burst, perSecond) = Microsoft365Config.Bucket(config);
        IGraphClient client = new GraphClient(oauth.GraphHttp(), async ct2 => "Bearer " + await oauth.AccessTokenAsync(entraTenantId, clientId, ct2),
            async ct2 => { await oauth.AccessTokenAsync(entraTenantId, clientId, ct2, force: true); }, new TokenBucket(burst, perSecond, time.GetUtcNow().UtcDateTime), time);
        return Task.FromResult(client);
    }
}
