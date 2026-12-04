using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ReleaseMgmt.Domain.Sync;

/// <summary>The guards the GitHub App's service answers with (422 <c>{guard, message}</c>).</summary>
public static class GitHubGuards
{
    public const string NotConfigured = "GitHubNotConfigured", NotWorkspaceInstallation = "GitHubInstallationUnknown", WriteDenied = "GitHubWritePermission",
        RepositoryInvalid = "GitHubRepositoryInvalid", RepositoryNotLinked = "GitHubRepositoryNotLinked", TagUnknown = "GitHubTagUnknown", ManifestInvalid = "GitHubManifestInvalid",
        CredentialsInvalid = "GitHubCredentialsInvalid", InstallationInactive = "GitHubInstallationInactive", ReleaseUnknown = "GitHubReleaseUnknown", TooLarge = "GitHubManifestTooLarge";
}

/// <summary>
/// REOS-170 (D61): what ReleaseOS asks of GitHub. The App is READ-ONLY: <see cref="Permissions"/> is the whole of what its manifest requests, every value is "read", and
/// <see cref="IsReadOnly"/> is the rule applied to what GitHub reports back for an installation (a test asserts the manifest requests no write permission, and a database trigger is the backstop).
/// </summary>
public static class GitHubAppDefinition
{
    /// <summary>metadata is mandatory for every App; pull_requests lists merged pull requests; contents lets the compare API list the commits between two tags.</summary>
    public static readonly IReadOnlyDictionary<string, string> Permissions = new Dictionary<string, string> { ["metadata"] = "read", ["pull_requests"] = "read", ["contents"] = "read" };
    /// <summary>The events the App's webhook is subscribed to: push (tags), pull_request (merges) and release.</summary>
    public static readonly string[] Events = ["pull_request", "push", "release"];

    /// <summary>True when every permission is "read" (or "none"): any other value, such as write or admin, makes it false. An unknown value is not read-only either.</summary>
    public static bool IsReadOnly(IEnumerable<KeyValuePair<string, string>> permissions) => permissions.All(p => p.Value is "read" or "none");

    public static bool IsReadOnlyJson(string json)
    {
        try
        {
            if (JsonNode.Parse(json) is not JsonObject o) return false;
            return o.All(p => p.Value is JsonValue v && v.TryGetValue<string>(out var s) && s is "read" or "none");
        }
        catch (JsonException) { return false; }
    }

    /// <summary>
    /// The GitHub App manifest (https://docs.github.com/apps/sharing-github-apps/registering-a-github-app-from-a-manifest): what an administrator pastes or posts to create the App.
    /// <c>public</c> is false (a private App); no <c>setup_url</c> or <c>request_oauth_on_install</c>, since the App does nothing on behalf of a user; no write permission anywhere.
    /// </summary>
    public static string ManifestJson(string name, string homepageUrl, string webhookUrl)
    {
        var o = new JsonObject
        {
            ["name"] = name,
            ["url"] = homepageUrl,
            ["description"] = "Reads pull requests, tags and releases to build a release manifest. Read-only: it never writes to a repository.",
            ["public"] = false,
            ["hook_attributes"] = new JsonObject { ["url"] = webhookUrl, ["active"] = true },
            ["default_events"] = new JsonArray(Events.Select(e => (JsonNode)e).ToArray()),
            ["default_permissions"] = new JsonObject(Permissions.Select(p => KeyValuePair.Create<string, JsonNode?>(p.Key, p.Value))),
        };
        return o.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }
}

/// <summary>Names as GitHub spells them, normalised the way the schema requires.</summary>
public static class GitHubNames
{
    /// <summary>"Owner/Name" to lower case, or null when it is not exactly two plain parts (letters, digits, '.', '_' and '-').</summary>
    public static string? Repository(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        s = s.Trim().ToLowerInvariant();
        var parts = s.Split('/');
        if (parts.Length != 2 || s.Length is < 3 or > 140) return null;
        return parts.All(p => p.Length > 0 && p.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-')) && parts.All(p => p is not ("." or "..")) ? s : null;
    }

    /// <summary>A tag name the schema accepts: letters, digits and . _ / + -, 1 to 255 characters.</summary>
    public static string? Tag(string? s)
    {
        s = s?.Trim();
        return !string.IsNullOrEmpty(s) && s.Length <= 255 && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '/' or '+' or '-') ? s : null;
    }

    public static bool IsSha(string? s) => s is { Length: 40 or 64 } && s.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));
    public static string Cut(string? s, int max) => s is null ? "" : s.Length <= max ? s : s[..max];
    public static string Clean(string? s) => new((s ?? "").Where(c => !char.IsControl(c)).ToArray());
}

/// <summary>A merged pull request as GitHub reports it.</summary>
public sealed record GitHubPull(int Number, string Title, string? Author, string? BaseRef, DateTime MergedAt, string MergeCommitSha);

/// <summary>The pure rule of the manifest: which merged pull requests belong between two tags.</summary>
public static class GitHubManifestRules
{
    /// <summary>
    /// The merged pull requests whose merge commit is among the commits from <c>FromTag</c> (exclusive) to <c>ToTag</c> (inclusive). Ordered by merge time, then number; a number appears once.
    /// A pull request closed without merging has no merge commit and never reaches this rule (the caller filters on <c>merged_at</c>).
    /// </summary>
    public static IReadOnlyList<GitHubPull> Select(IEnumerable<GitHubPull> merged, ISet<string> commitShasInRange) =>
        [.. merged.Where(p => commitShasInRange.Contains(p.MergeCommitSha)).GroupBy(p => p.Number).Select(g => g.First()).OrderBy(p => p.MergedAt).ThenBy(p => p.Number)];

    /// <summary>manifest.csv-style text for one manifest (RFC 4180, CSV-injection safe): number, title, author, merged_at, merge_commit.</summary>
    public static string Csv(string repository, string fromTag, string toTag, IEnumerable<GitHubManifestLine> lines)
    {
        static string Cell(string? v)
        {
            v ??= "";
            if (v.Length > 0 && v[0] is '=' or '+' or '-' or '@' or '\t' or '\r') v = "'" + v;
            return v.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? "\"" + v.Replace("\"", "\"\"") + "\"" : v;
        }
        var rows = new List<string> { "repository,from_tag,to_tag,number,title,author,merged_at,merge_commit" };
        foreach (var l in lines)
            rows.Add(string.Join(',', new[] { repository, fromTag, toTag, l.Number.ToString(CultureInfo.InvariantCulture), l.Title, l.Author ?? "", l.MergedAt.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture), l.MergeCommitSha }.Select(Cell)));
        return string.Join("\r\n", rows) + "\r\n";
    }
}

public sealed record GitHubManifestLine(int Number, string Title, string? Author, DateTime MergedAt, string MergeCommitSha);

/// <summary>
/// How long to wait after GitHub limits a request (GitHub docs, "Rate limits for the REST API"): a primary limit (403 or 429 with <c>x-ratelimit-remaining: 0</c>) resets at <c>x-ratelimit-reset</c>;
/// a secondary limit (403 or 429 with a message about "secondary rate limit", or any <c>retry-after</c>) says to wait <c>retry-after</c> seconds, and without one at least a minute, doubling on each further attempt.
/// </summary>
public static class GitHubRateLimit
{
    public static readonly TimeSpan SecondaryDefault = TimeSpan.FromSeconds(60), Cap = TimeSpan.FromMinutes(15);

    /// <summary>Whether a response is a rate limit and not a refusal: 429 always; 403 only with a Retry-After, an exhausted primary budget or the secondary-limit message.</summary>
    public static bool IsRateLimit(int status, int? remaining, bool hasRetryAfter, string? bodyMessage) =>
        status == 429 || (status == 403 && (hasRetryAfter || remaining == 0 || (bodyMessage?.Contains("rate limit", StringComparison.OrdinalIgnoreCase) ?? false)));

    /// <param name="attempt">1 for the first wait.</param>
    public static TimeSpan Wait(int attempt, TimeSpan? retryAfter, DateTimeOffset? resetAt, DateTimeOffset now)
    {
        TimeSpan w;
        if (retryAfter is { } ra) w = ra;
        else if (resetAt is { } r) w = r - now + TimeSpan.FromSeconds(1);   // a second past the reset, so the window has really turned over
        else w = TimeSpan.FromSeconds(SecondaryDefault.TotalSeconds * Math.Pow(2, Math.Max(0, attempt - 1)));
        if (w < TimeSpan.Zero) w = TimeSpan.Zero;
        return w > Cap ? Cap : w;
    }
}
