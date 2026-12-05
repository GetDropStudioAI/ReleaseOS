using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ReleaseMgmt.Domain.Sync;

/// <summary>What ReleaseOS writes to Microsoft 365 (REOS-172, D61): one Outlook calendar event or one Teams channel post.</summary>
public static class Microsoft365Targets
{
    public const string OutlookEvent = "OutlookEvent", TeamsPost = "TeamsPost";
}

/// <summary>What an item is about. The first four are calendar events (the same events the ICS feeds carry, with the same UID), the last two are Teams posts.</summary>
public static class Microsoft365Subjects
{
    public const string DeploymentWindow = "DeploymentWindow", FreezeWindow = "FreezeWindow", CabMeeting = "CabMeeting", ReleaseTargetDate = "ReleaseTargetDate", ReleaseAnnouncement = "ReleaseAnnouncement", ApprovalRequest = "ApprovalRequest";
    public static readonly string[] Calendar = [DeploymentWindow, FreezeWindow, CabMeeting, ReleaseTargetDate];
    public static string TargetOf(string subject) => Calendar.Contains(subject) ? Microsoft365Targets.OutlookEvent : Microsoft365Targets.TeamsPost;
}

public static class Microsoft365Operations
{
    public const string Create = "Create", Update = "Update", Delete = "Delete";
}

public static class Microsoft365Statuses
{
    public const string Pending = "Pending", Approved = "Approved", Sending = "Sending", Applied = "Applied", Failed = "Failed";
}

public static class Microsoft365Consent
{
    public const string NotConnected = "NotConnected", Granted = "Granted", Revoked = "Revoked";
}

public static class Microsoft365Guards
{
    public const string WritebackOff = "Microsoft365WritebackOff", SettingsInvalid = "Microsoft365SettingsInvalid", NotConnected = "Microsoft365NotConnected", ConsentRevoked = "Microsoft365ConsentRevoked",
        ItemNotFound = "Microsoft365ItemNotFound", ItemState = "Microsoft365ItemState", AnnouncementInvalid = "Microsoft365AnnouncementInvalid", CredentialsInvalid = "Microsoft365CredentialsInvalid",
        OAuthNotConfigured = "Microsoft365OAuthNotConfigured", OAuthFailed = "Microsoft365OAuthFailed", TargetOff = "Microsoft365TargetOff";
}

/// <summary>
/// The permissions the Entra app asks for (REOS-172), stated once and asserted by a test (<c>Microsoft365PermissionTests</c>): <b>delegated</b>, three scopes, no application permission, no mail permission and nothing that ends in
/// <c>.All</c>. Why delegated: posting to a Teams channel with an application permission is not supported by Microsoft Graph (outside migration), so a service account the customer controls signs in once and ReleaseOS holds its
/// refresh token; the same account owns the shared calendar, so the calendar needs no wider scope than <c>Calendars.ReadWrite</c>. ReleaseOS never reads mail, chat history, files, people or the directory.
/// </summary>
public static class Microsoft365Permissions
{
    public const string OfflineAccess = "offline_access", CalendarsReadWrite = "Calendars.ReadWrite", ChannelMessageSend = "ChannelMessage.Send";
    /// <summary>The delegated scopes requested, in this order. Nothing else is ever requested.</summary>
    public static readonly string[] Delegated = [OfflineAccess, CalendarsReadWrite, ChannelMessageSend];
    /// <summary>Application permissions requested: none. The app never uses the client-credentials grant.</summary>
    public static readonly string[] Application = [];
    /// <summary>The OpenID scopes Microsoft adds to every sign-in; they carry no Graph access.</summary>
    private static readonly string[] Implicit = ["openid", "profile", "email"];

    /// <summary>The scope parameter of the authorization and refresh requests.</summary>
    public static string ScopeParameter => string.Join(' ', Delegated);

    /// <summary>The scopes the Calendars/Teams features need beyond offline_access, for a result of the consent. Null when granted covers what is switched on; otherwise the missing scope names.</summary>
    public static IReadOnlyList<string> Missing(IEnumerable<string> granted, bool outlook, bool teams)
    {
        var have = granted.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var need = new List<string> { OfflineAccess };
        if (outlook) need.Add(CalendarsReadWrite);
        if (teams) need.Add(ChannelMessageSend);
        return need.Where(n => !have.Contains(n)).ToList();
    }

    /// <summary>Scopes a consent granted that ReleaseOS never asked for (a mail scope someone added to the app registration, say). A token carrying one is refused: ReleaseOS holds exactly what it needs.</summary>
    public static IReadOnlyList<string> Unexpected(IEnumerable<string> granted) =>
        granted.Where(g => !Delegated.Contains(g, StringComparer.OrdinalIgnoreCase) && !Implicit.Contains(g, StringComparer.OrdinalIgnoreCase)).ToList();

    /// <summary>Splits a token answer's space-separated <c>scope</c>; a Graph scope may be returned with its resource prefix (<c>https://graph.microsoft.com/Calendars.ReadWrite</c>).</summary>
    public static string[] Parse(string? scope) =>
        (scope ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(s => s.StartsWith("https://graph.microsoft.com/", StringComparison.OrdinalIgnoreCase) ? s[(s.LastIndexOf('/') + 1)..] : s).ToArray();
}

/// <summary>The Microsoft 365 settings as a screen and a service see them. No credential is in it.</summary>
public sealed record Microsoft365SettingsView(bool WriteEnabled, bool RequireApproval, bool OutlookEnabled, bool TeamsEnabled, string? EntraTenantId, string? ClientId, string? CalendarId, string? CalendarLabel,
    string? TeamId, string? ChannelId, string? ChannelLabel, string ConsentStatus, DateTime? ConsentedAt, string? ConsentedByUserId, DateTime? EnabledAt, string? EnabledByUserId, int? Version);

/// <summary>What one item sends, as JSON, and the kind of write it is (the hash covers both).</summary>
public sealed record Microsoft365Desired(string Operation, string Value);

/// <summary>An Outlook event as ReleaseOS wants it (the same facts as its ICS event). <see cref="Start"/> and <see cref="End"/> are UTC "yyyy-MM-ddTHH:mm:ssZ", or "yyyy-MM-dd" for an all-day event (End exclusive).</summary>
public sealed record Microsoft365EventValue(string Uid, string Subject, string Start, string End, bool IsAllDay, string? Location, string[] Categories, string? Notes, string ShowAs, int Sequence);

/// <summary>A Teams post as ReleaseOS wants it: a title, a short text and a deep link back. Plain text; the HTML is built (and encoded) at send time.</summary>
public sealed record Microsoft365PostValue(string Kind, string Title, string Text, string? Link);

/// <summary>
/// Pure rules for the Microsoft 365 write-back: what an event or a post holds, the hash that makes a write idempotent, the throttle. No clock of its own, no database, no I/O.
/// </summary>
public static class Microsoft365Rules
{
    public const int MaxValue = 8000, MaxTitle = 150, MaxText = 2000;
    private static readonly JsonSerializerOptions Opt = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    /// <summary>A GUID in the lower-case 8-4-4-4-12 form Entra shows (the check the database repeats).</summary>
    public static bool IsGuid(string? s) => s is { Length: 36 } && s.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f' or '-') && s[8] == '-' && s[13] == '-' && s[18] == '-' && s[23] == '-';

    /// <summary>A Teams channel id: <c>19:...@thread.tacv2</c>.</summary>
    public static bool IsChannelId(string? s) => s is { Length: >= 5 and <= 200 } && s.StartsWith("19:", StringComparison.Ordinal) && s.All(c => char.IsAsciiLetterOrDigit(c) || c is ':' or '@' or '.' or '_' or '-');

    /// <summary>The ICS UID an event carries, split into what it is about: (subject type, subject id), or null for an event that is not written to Outlook (a gate, a milestone, a client date).</summary>
    public static (string Type, string Id)? SubjectOfUid(string uid)
    {
        foreach (var (suffix, type) in new[] { ("-window@releasemgmt", Microsoft365Subjects.DeploymentWindow), ("-target@releasemgmt", Microsoft365Subjects.ReleaseTargetDate), ("-freeze@releasemgmt", Microsoft365Subjects.FreezeWindow), ("-chill@releasemgmt", Microsoft365Subjects.FreezeWindow), ("-cab@releasemgmt", Microsoft365Subjects.CabMeeting) })
            if (uid.EndsWith(suffix, StringComparison.Ordinal) && uid.Length > suffix.Length) return (type, uid[..^suffix.Length]);
        return null;
    }

    /// <summary>The key a post is known by in the ledger (and in the log): never shown to Microsoft.</summary>
    public static string PostKey(string subjectId) => "releaseos:post:" + subjectId;

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Opt);
    public static T? Deserialize<T>(string json) => JsonSerializer.Deserialize<T>(json, Opt);

    /// <summary>The write for an event: a Delete when its ICS event is cancelled, else the fields (a Create or an Update send the same ones).</summary>
    public static Microsoft365Desired PlanEvent(Microsoft365EventValue e, bool cancelled) =>
        cancelled ? new(Microsoft365Operations.Delete, Serialize(new { uid = e.Uid, cancelled = true })) : new(Microsoft365Operations.Update, Serialize(e with { Sequence = 0 }));   // the ICS SEQUENCE counts every edit of the release, which Outlook does not show: it must not requeue an event whose visible fields did not change

    /// <summary>The write for a post: made once, so always a Create.</summary>
    public static Microsoft365Desired PlanPost(Microsoft365PostValue p) => new(Microsoft365Operations.Create, Serialize(p));

    /// <summary>Control characters removed, at most <paramref name="max"/> characters, or null when nothing is left. Titles are typed by people; they go into another system.</summary>
    public static string? Plain(string? s, int max)
    {
        if (s is null) return null;
        var t = new string(s.Where(c => !char.IsControl(c) || c is '\n').ToArray()).Replace("\r", "").Trim();
        if (t.Length > max) t = t[..max];
        return t.Length == 0 ? null : t;
    }

    /// <summary>SHA-256 (hex) of the kind of write (Delete, or Fields) and the value: equal hashes mean Microsoft already holds exactly this.</summary>
    public static string Hash(string operation, string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes((operation == Microsoft365Operations.Delete ? "Delete" : "Fields") + "\n" + value)));

    /// <summary>A client-chosen id Graph uses to refuse a duplicate create when a request is retried (<c>transactionId</c>): derived from the UID, so the same event always has the same one.</summary>
    public static string TransactionId(string uid) => "releaseos-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(uid)))[..32];

    /// <summary>The HTML of a post: the title in bold, the text, and the link. Every value is HTML-encoded (a release's title is typed by a person), the link only when it is an http or https address.</summary>
    public static string PostHtml(Microsoft365PostValue p)
    {
        var sb = new StringBuilder();
        sb.Append("<p><b>").Append(WebUtility.HtmlEncode(p.Title)).Append("</b></p>");
        foreach (var line in p.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries)) sb.Append("<p>").Append(WebUtility.HtmlEncode(line)).Append("</p>");
        if (p.Link is { } l && Uri.TryCreate(l, UriKind.Absolute, out var u) && u.Scheme is "http" or "https")
            sb.Append("<p><a href=\"").Append(WebUtility.HtmlEncode(u.AbsoluteUri)).Append("\">Open in ReleaseOS</a></p>");
        return sb.ToString();
    }

    /// <summary>"yyyy-MM-ddTHH:mm:ss" as Graph's dateTimeTimeZone wants it, with the zone named separately (always UTC).</summary>
    public static string GraphDateTime(string iso)
    {
        if (iso.Length == 10) return iso + "T00:00:00";
        return DateTime.Parse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal).ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);
    }

    /// <summary>The seconds to wait before the next attempt: the server's Retry-After when it sent one (at least the base), else the base doubled per attempt, capped.</summary>
    public static TimeSpan Backoff(int attempt, TimeSpan baseDelay, TimeSpan? retryAfter, TimeSpan cap)
    {
        var doubled = TimeSpan.FromTicks(baseDelay.Ticks * (1L << Math.Clamp(attempt - 1, 0, 10)));
        var wait = retryAfter is { } ra && ra > doubled ? ra : doubled;
        return wait > cap ? cap : wait;
    }
}

/// <summary>
/// A token bucket (REOS-172): Microsoft Graph throttles per app and per mailbox, so ReleaseOS spends its own tokens before it asks: <c>capacity</c> requests at once, refilled at <c>perSecond</c>. Pure arithmetic over the time given
/// (the injected clock, rule 4); <see cref="TryTake"/> says how long to wait when it is empty. A 429 from Graph is still honoured on top of this (Retry-After).
/// </summary>
public sealed class TokenBucket(int capacity, double perSecond, DateTime start)
{
    private double _tokens = capacity;
    private DateTime _at = start;
    private readonly object _gate = new();

    /// <summary>Takes one token at <paramref name="now"/> (zero wait), or returns how long until one is there (nothing is taken).</summary>
    public bool TryTake(DateTime now, out TimeSpan wait)
    {
        lock (_gate)
        {
            if (now > _at) { _tokens = Math.Min(capacity, _tokens + (now - _at).TotalSeconds * perSecond); _at = now; }
            if (_tokens >= 1) { _tokens -= 1; wait = TimeSpan.Zero; return true; }
            wait = TimeSpan.FromSeconds((1 - _tokens) / perSecond);
            return false;
        }
    }
}
