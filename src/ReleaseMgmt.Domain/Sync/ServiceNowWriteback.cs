using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ReleaseMgmt.Domain.Sync;

/// <summary>The writes ReleaseOS makes to a ServiceNow change request (REOS-169, D61, D64).</summary>
public static class ServiceNowOperations
{
    /// <summary>Makes the change request, on the configured change type and model.</summary>
    public const string Create = "Create";
    /// <summary>Refreshes its short description, description (with a link back) and planned dates. It never changes the change request's state: ServiceNow's own workflow, and its CAB, own that.</summary>
    public const string Update = "Update";
    /// <summary>Closes it with a close code and notes, once the release is Complete or Aborted.</summary>
    public const string Close = "Close";
}

public static class ServiceNowChangeStatuses
{
    public const string Pending = "Pending", Approved = "Approved", Applied = "Applied", Failed = "Failed";
}

public static class ServiceNowChangeTypes
{
    public const string Normal = "normal", Standard = "standard", Emergency = "emergency";
    public static readonly string[] All = [Normal, Standard, Emergency];
}

public static class ServiceNowGuards
{
    public const string WritebackOff = "ServiceNowWritebackOff", ChangeNotFound = "ServiceNowChangeNotFound", ChangeState = "ServiceNowChangeState", ChangeInvalid = "ServiceNowChangeInvalid",
        ModelRequired = "ServiceNowModelRequired", AlreadyRequested = "ServiceNowAlreadyRequested", SettingsInvalid = "ServiceNowSettingsInvalid", CredentialsInvalid = "ServiceNowCredentialsInvalid";
}

/// <summary>What ServiceNow's change <c>approval</c> field means to ReleaseOS. An input to a gate, never a certification.</summary>
public static class ServiceNowCabApprovals
{
    public const string NotRequested = "NotRequested", Requested = "Requested", Approved = "Approved", Rejected = "Rejected";

    /// <summary>The four values the change_request approval field holds ("not requested", "requested", "approved", "rejected"; also the display labels). Null for anything else: it is shown as a parse problem, never guessed.</summary>
    public static string? Normalize(string? raw)
    {
        var t = (raw ?? "").Trim().ToLowerInvariant().Replace('_', ' ');
        return t switch
        {
            "not requested" or "not yet requested" or "not required" => NotRequested,
            "requested" => Requested,
            "approved" => Approved,
            "rejected" => Rejected,
            _ => null,
        };
    }
}

public sealed record ServiceNowWritebackSettingsView(bool WriteEnabled, bool RequireApproval, string? ChangeType, string? ChangeModel, string? StandardTemplateId, string? CabGateName,
    DateTime? EnabledAt, string? EnabledByUserId, int? Version);

/// <summary>The fields to send for one write, as JSON, and the kind of write it is (the hash covers both).</summary>
public sealed record ServiceNowDesired(string Operation, string Value);

/// <summary>
/// Pure rules for ServiceNow write-back: what to send for a release, the hash that makes a write idempotent, and the correlation id that lets a Create whose answer was lost find its change request again.
/// No clock, no database, no I/O.
/// </summary>
public static class ServiceNowWritebackRules
{
    public const int MaxValue = 4000, MaxShort = 160;

    /// <summary>A sys_id: 32 lower-case hex characters.</summary>
    public static bool IsSysId(string? s) => s is { Length: 32 } && s.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    /// <summary>The marker stored in the change request's correlation_id. Not secret; at most 60 characters.</summary>
    public static string CorrelationId(string trainId) => "releaseos:" + trainId;

    /// <summary>
    /// What ServiceNow should hold for a release: the fields of a Create or an Update while the release is open, the close fields once it is Complete or Aborted.
    /// <paramref name="windowStart"/> and <paramref name="windowEnd"/> are the release's deployment window (UTC), when it has one.
    /// </summary>
    public static ServiceNowDesired Plan(string title, string? releaseKey, string status, string? closeCode, string? link, DateTime? windowStart, DateTime? windowEnd)
    {
        var name = Plain(title, 120) ?? "release";
        var label = releaseKey is null ? name : $"{releaseKey} {name}";
        if (status is "Complete" or "Aborted")
        {
            var (code, notes) = status == "Aborted"
                ? ("unsuccessful", "The release was aborted in ReleaseOS.")
                : (CloseCodeOf(closeCode), $"The release completed in ReleaseOS ({closeCode ?? "closed"}).");
            return new(ServiceNowOperations.Close, Serialize(new SortedDictionary<string, string> { ["close_code"] = code, ["close_notes"] = Cut(notes + (link is null ? "" : " " + link), 1000), ["state"] = "3" }));
        }
        var f = new SortedDictionary<string, string>
        {
            ["short_description"] = Cut($"ReleaseOS: {label}", MaxShort),
            ["description"] = Cut($"Release {label} is {status} in ReleaseOS." + (link is null ? "" : " " + link), 1000),
        };
        if (windowStart is { } s && windowEnd is { } e && e > s) { f["start_date"] = Stamp(s); f["end_date"] = Stamp(e); }
        return new(ServiceNowOperations.Update, Serialize(f));
    }

    /// <summary>ServiceNow's close_code choices for the release's own close code.</summary>
    public static string CloseCodeOf(string? releaseCloseCode) => releaseCloseCode switch
    {
        "Successful" => "successful",
        "SuccessfulWithIssues" => "successful_issues",
        _ => "unsuccessful",
    };

    /// <summary>The change request's own fields in ServiceNow's "yyyy-MM-dd HH:mm:ss" (UTC).</summary>
    public static string Stamp(DateTime utc) => utc.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    private static string Serialize(SortedDictionary<string, string> f) => JsonSerializer.Serialize(f);

    private static string Cut(string s, int max) => s.Length <= max ? s : s[..max];

    /// <summary>The text with control characters removed and at most <paramref name="max"/> characters, or null when nothing is left. Release titles are typed by people; they go into another system.</summary>
    public static string? Plain(string? s, int max = 200)
    {
        if (s is null) return null;
        var t = new string(s.Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (t.Length > max) t = t[..max];
        return t.Length == 0 ? null : t;
    }

    /// <summary>SHA-256 (hex) of the kind of write (Close, or Fields for a Create and an Update, which send the same fields) and the value: equal hashes mean ServiceNow already holds exactly this.</summary>
    public static string Hash(string operation, string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes((operation == ServiceNowOperations.Close ? "Close" : "Fields") + "\n" + value)));

    /// <summary>SHA-256 of the facts a CAB observation was made from: it ties the stored row to the answer ServiceNow gave.</summary>
    public static string EvidenceHash(string number, string sysId, string rawApproval, string? state) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{number}\n{sysId}\n{rawApproval}\n{state}")));
}
