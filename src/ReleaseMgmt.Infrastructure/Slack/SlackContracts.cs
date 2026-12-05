using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;

namespace ReleaseMgmt.Infrastructure.Slack;

/// <summary>The guards the Slack app returns as 422 <c>{guard, message}</c> (or says in Slack as a readable refusal).</summary>
public static class SlackGuards
{
    public const string NotConfigured = "SlackNotConfigured";
    public const string Disabled = "SlackDisabled";
    public const string CredentialsInvalid = "SlackCredentialsInvalid";
    public const string AlreadyConnected = "SlackAlreadyConnected";
    public const string ConfirmationRequired = "SlackConfirmationRequired";
    public const string ChannelNotSet = "SlackChannelNotSet";
    public const string ChannelInvalid = "SlackChannelInvalid";
    public const string MessageInvalid = "SlackMessageInvalid";
    public const string UnknownSubject = "SlackUnknownSubject";
    public const string UserNotMapped = "SlackUserNotMapped";
    public const string LinkRevoked = "SlackLinkRevoked";
    public const string NotAuthorised = "SlackNotAuthorised";
    public const string ActionUnknown = "SlackActionUnknown";
    public const string TeamMismatch = "SlackTeamMismatch";
    public const string Refused = "SlackRefused";
}

public static class SlackKinds
{
    public const string Announcement = "Announcement", Status = "Status", ApprovalPrompt = "ApprovalPrompt";
    public static readonly string[] All = [Announcement, Status, ApprovalPrompt];
}

public static class SlackStatuses
{
    public const string Disabled = "Disabled", Active = "Active", Revoked = "Revoked";
}

/// <summary>The action ids on the buttons ReleaseOS posts and the callback ids of its forms. Anything else that arrives is refused: Slack can never do more than these.</summary>
public static class SlackActions
{
    public const string ApprovalApprove = "reos.approval.approve", ApprovalChanges = "reos.approval.changes", ChangeApprove = "reos.change.approve", ChangeReject = "reos.change.reject";
    public const string ApprovalChangesSubmit = "reos.approval.changes.submit", ApprovalApproveSubmit = "reos.approval.approve.submit", ChangeApproveSubmit = "reos.change.approve.submit", ChangeRejectSubmit = "reos.change.reject.submit";
    public const string NoteBlock = "note", NoteInput = "note_input";
    public const string StatusCommand = "status";
}

/// <summary>
/// The <c>Slack:*</c> configuration. <c>Slack:Enabled</c> (default false) is the host's opt-in: while it is off the receiver answers 404, nothing is sent and the queue's Slack handler is not registered to run; a workspace's connection
/// is a second opt-in (it starts Disabled). <c>ApiBaseUrl</c> is https://slack.com/api/; <c>ResponseHosts</c> (default hooks.slack.com) are the only hosts a <c>response_url</c> may point at; <c>ToleranceSeconds</c> is the replay window.
/// </summary>
public sealed record SlackOptions(bool Enabled, Uri ApiBase, string[] ResponseHosts, int ToleranceSeconds, int MaxBodyBytes, string PublicBaseUrl)
{
    public const string DefaultApi = "https://slack.com/api/";

    public static SlackOptions From(IConfiguration c)
    {
        var url = (c["Slack:ApiBaseUrl"] ?? DefaultApi).Trim();
        if (!url.EndsWith('/')) url += "/";
        if (!Uri.TryCreate(url, UriKind.Absolute, out var api)) throw new InvalidOperationException("Slack:ApiBaseUrl is not an absolute URL");
        var hosts = (c["Slack:ResponseHosts"] ?? "").Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (hosts.Length == 0) hosts = ["hooks.slack.com"];
        var tol = c.GetValue<int?>("Slack:ToleranceSeconds") ?? 300;
        if (tol is < 30 or > 3600) throw new InvalidOperationException("Slack:ToleranceSeconds must be between 30 and 3600");
        return new(c.GetValue("Slack:Enabled", false), api, hosts, tol, c.GetValue<int?>("Slack:MaxBodyBytes") ?? 262_144, c["Slack:PublicBaseUrl"] ?? "");
    }

    public static SlackOptions Default => From(new ConfigurationBuilder().Build());
}

public sealed record SlackAuthInfo(string TeamId, string TeamName, string BotUserId);

/// <summary>What Slack knows about a user: the email is what the ReleaseOS person is matched by.</summary>
public sealed record SlackUserProfile(string UserId, string? Email, string? DisplayName, bool IsBot, bool Deleted);

/// <summary>
/// What ReleaseOS asks of the Slack Web API. A seam, so tests run against a recorded fake and never the live API. Every failure is a <see cref="ReleaseMgmt.Domain.Sync.ConnectorException"/> whose message names the class of the
/// failure, never a token, a URL or a response body. A rate limit (HTTP 429) carries Slack's <c>Retry-After</c> as <c>RetryAfter</c>, which the job queue uses to wait as long as Slack asked.
/// </summary>
public interface ISlackWebApi
{
    Task<SlackAuthInfo> AuthTestAsync(string botToken, CancellationToken ct);
    /// <summary>Posts to a channel; returns Slack's message timestamp. <paramref name="blocks"/> may be null (a plain text message).</summary>
    Task<string> PostMessageAsync(string botToken, string channelId, string text, JsonArray? blocks, CancellationToken ct);
    Task<SlackUserProfile> GetUserAsync(string botToken, string userId, CancellationToken ct);
    Task OpenModalAsync(string botToken, string triggerId, JsonObject view, CancellationToken ct);
    /// <summary>Answers a command or button through its <c>response_url</c> (only a host on <c>Slack:ResponseHosts</c>), visible to the person only.</summary>
    Task RespondAsync(string responseUrl, string text, CancellationToken ct);
}

public enum SlackSignatureResult { Ok, Invalid, Stale }

/// <summary>
/// Slack's request signature: <c>v0=</c> and the hex HMAC-SHA256 of <c>v0:{timestamp}:{raw body}</c> with the app's signing secret (headers <c>X-Slack-Signature</c> and <c>X-Slack-Request-Timestamp</c>). The MAC is compared first and in
/// constant time; the timestamp window is judged only after it matches, so a stale answer is only given to someone who holds the secret (an old request replayed, not a probe).
/// </summary>
public static class SlackSignature
{
    public const string SignatureHeader = "X-Slack-Signature", TimestampHeader = "X-Slack-Request-Timestamp", RetryNumHeader = "X-Slack-Retry-Num";

    public static string Compute(string signingSecret, string timestamp, byte[] body)
    {
        var prefix = Encoding.UTF8.GetBytes($"v0:{timestamp}:");
        var data = new byte[prefix.Length + body.Length];
        prefix.CopyTo(data, 0); body.CopyTo(data, prefix.Length);
        return "v0=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(signingSecret), data));
    }

    public static SlackSignatureResult Verify(string signingSecret, string? timestamp, byte[] body, string? signature, long nowUnix, int toleranceSeconds)
    {
        if (string.IsNullOrEmpty(timestamp) || string.IsNullOrEmpty(signature) || !long.TryParse(timestamp, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var ts)) return SlackSignatureResult.Invalid;
        var expected = Encoding.ASCII.GetBytes(Compute(signingSecret, timestamp, body));
        var given = Encoding.ASCII.GetBytes(signature.Trim().ToLowerInvariant());
        if (!CryptographicOperations.FixedTimeEquals(expected, given)) return SlackSignatureResult.Invalid;
        return Math.Abs(nowUnix - ts) > toleranceSeconds ? SlackSignatureResult.Stale : SlackSignatureResult.Ok;
    }
}

/// <summary>Slack ids and names as the schema allows them, and the one place text is made safe for Slack (its control sequences, not Markdown, are what an attacker would use: <c>&lt;!channel&gt;</c>, links).</summary>
public static class SlackNames
{
    public static bool IsId(string? s, char first, char? alsoFirst = null) =>
        s is { Length: >= 2 and <= 32 } && (s[0] == first || s[0] == alsoFirst) && s.All(c => c is >= 'A' and <= 'Z' or >= '0' and <= '9');

    public static bool IsTeamId(string? s) => IsId(s, 'T');
    public static bool IsChannelId(string? s) => IsId(s, 'C', 'G');
    public static bool IsUserId(string? s) => IsId(s, 'U', 'W');

    /// <summary>Slack's only escapes: &amp; &lt; &gt;. A person's announcement cannot ping the channel (<c>&lt;!channel&gt;</c>), mention someone or build a link by typing these characters.</summary>
    public static string Safe(string s) => s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    public static string Cut(string? s, int max) => s is null ? "" : s.Length <= max ? s : s[..(max - 1)] + "…";
}

/// <summary>What the Slack app asks for, as one place the screen and the setup page read: bot scopes, the slash command and the request URLs' shape. Nothing here is a secret.</summary>
public static class SlackAppDefinition
{
    /// <summary>chat:write posts, commands receives /releaseos, users:read and users:read.email map a Slack user to a ReleaseOS person by email. No scope reads messages, channels' history or files.</summary>
    public static readonly string[] BotScopes = ["chat:write", "commands", "users:read", "users:read.email"];
    public static readonly string[] BotEvents = ["app_uninstalled", "tokens_revoked"];
}
