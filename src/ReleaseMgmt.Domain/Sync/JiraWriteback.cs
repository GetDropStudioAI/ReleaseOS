using System.Security.Cryptography;
using System.Text;

namespace ReleaseMgmt.Domain.Sync;

/// <summary>The three things ReleaseOS writes to a linked Jira issue (REOS-168, D61).</summary>
public static class JiraWritebackKinds
{
    /// <summary>The release status, as the issue property <see cref="JiraWritebackRules.PropertyKey"/>. Not a workflow transition (Q-168b).</summary>
    public const string Status = "Status";
    /// <summary>The release's product version added to the issue's fix versions. The version must already exist in the issue's project; it is never created.</summary>
    public const string FixVersion = "FixVersion";
    /// <summary>One comment with the release's status and a link back (when <c>App:PublicBaseUrl</c> is set).</summary>
    public const string Comment = "Comment";
    public static readonly string[] All = [Status, FixVersion, Comment];
}

public static class JiraWritebackStatuses
{
    public const string Pending = "Pending", Approved = "Approved", Applied = "Applied", Failed = "Failed";
}

public static class JiraWritebackGuards
{
    public const string WritebackOff = "JiraWritebackOff", WritebackNotFound = "JiraWritebackNotFound", WritebackState = "JiraWritebackState", WritebackInvalid = "JiraWritebackInvalid",
        OAuthNotConfigured = "JiraOAuthNotConfigured", OAuthFailed = "JiraOAuthFailed";
}

/// <summary>A value the planner wants Jira to hold for one issue.</summary>
public sealed record JiraDesired(string Kind, string Value);

public sealed record JiraWritebackSettingsView(bool WriteEnabled, bool RequireApproval, bool WriteStatus, bool WriteFixVersion, bool WriteComment, DateTime? EnabledAt, string? EnabledByUserId, int? Version);

/// <summary>
/// Pure rules for Jira write-back: what to write for a release, the hash that makes a write idempotent, and the marker that lets a comment be found again after a
/// lost response. No clock, no database, no I/O (CLAUDE.md rule 4 does not arise).
/// </summary>
public static class JiraWritebackRules
{
    /// <summary>The Jira issue property that holds the release status (<c>PUT /rest/api/3/issue/{key}/properties/{key}</c>).</summary>
    public const string PropertyKey = "releaseos.release";
    public const int MaxValue = 2000;

    /// <summary>What Jira should hold for an issue linked to this release. Kinds the workspace switched off are left out; a release with no product version has no fix version to write.</summary>
    public static IReadOnlyList<JiraDesired> Plan(JiraWritebackSettingsView settings, string releaseTitle, string? releaseKey, string status, string? versionName, string? link)
    {
        var list = new List<JiraDesired>();
        if (settings.WriteStatus) list.Add(new(JiraWritebackKinds.Status, status));
        if (settings.WriteFixVersion && Plain(versionName) is { } v) list.Add(new(JiraWritebackKinds.FixVersion, v));
        if (settings.WriteComment)
        {
            var title = Plain(releaseTitle) ?? "release";
            var name = releaseKey is null ? $"\"{title}\"" : $"{releaseKey} \"{title}\"";
            var text = $"ReleaseOS: release {name} is now {status}." + (link is null ? "" : " " + link);
            list.Add(new(JiraWritebackKinds.Comment, text.Length <= MaxValue ? text : text[..MaxValue]));
        }
        return list;
    }

    /// <summary>The text with control characters removed and at most 200 characters, or null when nothing is left. Release titles are typed by people; they go into another system.</summary>
    public static string? Plain(string? s)
    {
        if (s is null) return null;
        var t = new string(s.Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (t.Length > 200) t = t[..200];
        return t.Length == 0 ? null : t;
    }

    /// <summary>SHA-256 (hex) of the kind and value: equal hashes mean Jira already holds exactly this.</summary>
    public static string Hash(string kind, string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(kind + "\n" + value)));

    /// <summary>The tag appended to a comment so a retry after a lost response finds it instead of writing it twice. Not secret.</summary>
    public static string Marker(string trainId, string desiredHash) => $"ReleaseOS ref {trainId[..Math.Min(8, trainId.Length)]}-{desiredHash[..12]}";

    /// <summary>The seconds to wait before the next attempt: the server's Retry-After when it sent one (at least the base), else the base doubled per attempt, capped.</summary>
    public static TimeSpan Backoff(int attempt, TimeSpan baseDelay, TimeSpan? retryAfter, TimeSpan cap)
    {
        var doubled = TimeSpan.FromTicks(baseDelay.Ticks * (1L << Math.Clamp(attempt - 1, 0, 10)));
        var wait = retryAfter is { } ra && ra > doubled ? ra : doubled;
        return wait > cap ? cap : wait;
    }
}
