using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ReleaseMgmt.Domain.Sync;

/// <summary>The guards the deployment protection rule answers with (422 <c>{guard, message}</c>).</summary>
public static class GitHubProtectionGuards
{
    public const string NotConfigured = "GitHubProtectionNotConfigured", CredentialsInvalid = "GitHubProtectionCredentialsInvalid", Disabled = "GitHubProtectionDisabled",
        RuleInvalid = "GitHubProtectionRuleInvalid", RepositoryNotLinked = "GitHubProtectionRepositoryNotLinked", RuleExists = "GitHubProtectionRuleExists", NotFound = "GitHubProtectionNotFound";
}

public static class GitHubProtectionStates
{
    public const string Held = "Held", Approved = "Approved", Rejected = "Rejected", Expired = "Expired";
    public const string AppDisabled = "Disabled", AppActive = "Active", AppRevoked = "Revoked";
}

/// <summary>
/// REOS-171: what ReleaseOS asks of GitHub as a custom deployment protection rule, and the limits GitHub puts on the feature (GitHub docs, "Creating custom deployment protection rules"; checked 2026-12-05):
/// the feature is in <b>public preview</b> (it can change or be withdrawn), it works for <b>public repositories on every plan</b> but for <b>private and internal repositories only on GitHub Enterprise</b>, and an environment
/// takes <b>at most 6 custom deployment protection rules</b> (across all Apps). These are recorded here so the screen and the documentation say the same thing; nothing here enforces them, GitHub does.
/// </summary>
public static class GitHubProtectionLimits
{
    public const int MaxRulesPerEnvironment = 6;
    public static readonly string[] Known =
    [
        "Custom deployment protection rules are in public preview on GitHub: the feature, its events and its address can change.",
        "Public repositories can use them on every GitHub plan; private and internal repositories need GitHub Enterprise.",
        $"A GitHub environment accepts at most {MaxRulesPerEnvironment} custom deployment protection rules, counting every App; ReleaseOS's rule is one of them.",
        "GitHub waits for an answer for at most 30 days, then fails the deployment; a held deployment that GitHub gave up on is recorded as Expired.",
    ];
    /// <summary>GitHub stops waiting for a custom rule after 30 days.</summary>
    public static readonly TimeSpan HoldLimit = TimeSpan.FromDays(30);
}

/// <summary>
/// The protection App. It is a second GitHub App beside the read-only one of REOS-170 (which keeps its own rule that no write permission is ever accepted): this one holds <c>deployments: write</c> (the only way to answer a
/// protection request) and <c>metadata: read</c>, and nothing else. It never asks for <c>actions</c>, <c>contents</c>, <c>pull_requests</c> or any administration permission.
/// </summary>
public static class GitHubProtectionDefinition
{
    public static readonly IReadOnlyDictionary<string, string> Permissions = new Dictionary<string, string> { ["metadata"] = "read", ["deployments"] = "write" };
    public const string Event = "deployment_protection_rule";

    public static string ManifestJson(string name, string homepageUrl, string webhookUrl)
    {
        var o = new System.Text.Json.Nodes.JsonObject
        {
            ["name"] = name,
            ["url"] = homepageUrl,
            ["description"] = "A deployment protection rule: a deployment to a protected environment waits until the linked ReleaseOS gate is Certified. It never changes a gate.",
            ["public"] = false,
            ["hook_attributes"] = new System.Text.Json.Nodes.JsonObject { ["url"] = webhookUrl, ["active"] = true },
            ["default_events"] = new System.Text.Json.Nodes.JsonArray((System.Text.Json.Nodes.JsonNode)Event),
            ["default_permissions"] = new System.Text.Json.Nodes.JsonObject(Permissions.Select(p => KeyValuePair.Create<string, System.Text.Json.Nodes.JsonNode?>(p.Key, p.Value))),
        };
        return o.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }
}

public enum GitHubSignatureResult { Ok, Missing, Invalid }

/// <summary>GitHub signs every delivery with HMAC-SHA256 of the raw body under the App's webhook secret: <c>X-Hub-Signature-256: sha256=hex</c> (GitHub docs, "Validating webhook deliveries"). Compared in constant time.</summary>
public static class GitHubWebhookSignature
{
    public const string Header = "X-Hub-Signature-256";

    public static string Compute(string secret, byte[] body) => "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body));

    public static GitHubSignatureResult Verify(string secret, byte[] body, string? header)
    {
        if (string.IsNullOrWhiteSpace(header)) return GitHubSignatureResult.Missing;
        var expected = Encoding.ASCII.GetBytes(Compute(secret, body));
        var given = Encoding.ASCII.GetBytes(header.Trim().ToLowerInvariant());
        return CryptographicOperations.FixedTimeEquals(expected, given) ? GitHubSignatureResult.Ok : GitHubSignatureResult.Invalid;
    }
}

/// <summary>A deployment request as GitHub's <c>deployment_protection_rule</c> event describes it. Only what ReleaseOS needs; nothing about the people or the code.</summary>
public sealed record DeploymentRequest(long DeploymentId, long RunId, long InstallationId, string Repository, string EnvironmentName, string? Ref, string? Sha);

public static class DeploymentRequestParser
{
    private static readonly Regex CallbackPath = new(@"^/(?:api/v3/)?repos/(?<repo>[^/]+/[^/]+)/actions/runs/(?<run>\d{1,18})/deployment_protection_rule$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>Null (with the reason) when the body is not a request for a decision. The callback address in the body is read for the run id only and never called: the answer goes to the address ReleaseOS builds itself from the repository and the run.</summary>
    public static DeploymentRequest? Parse(JsonElement root, out string? problem)
    {
        problem = null;
        string? S(params string[] path)
        {
            var e = root;
            foreach (var p in path) { if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(p, out e)) return null; }
            return e.ValueKind == JsonValueKind.String ? e.GetString() : null;
        }
        long? L(params string[] path)
        {
            var e = root;
            foreach (var p in path) { if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(p, out e)) return null; }
            return e.ValueKind == JsonValueKind.Number && e.TryGetInt64(out var v) && v > 0 ? v : null;
        }
        var repo = GitHubNames.Repository(S("repository", "full_name"));
        var env = S("environment")?.Trim();
        var deployment = L("deployment", "id");
        var installation = L("installation", "id");
        var callback = S("deployment_callback_url");
        if (repo is null) { problem = "the repository is missing or has an unexpected name"; return null; }
        if (string.IsNullOrEmpty(env) || env.Length > 255 || env.Any(char.IsControl)) { problem = "the environment name is missing or unusual"; return null; }
        if (deployment is null) { problem = "the deployment id is missing"; return null; }
        if (installation is null) { problem = "the installation id is missing"; return null; }
        if (!Uri.TryCreate(callback, UriKind.Absolute, out var uri) || CallbackPath.Match(uri.AbsolutePath) is not { Success: true } m) { problem = "the callback address is missing or not a deployment protection rule address"; return null; }
        if (!string.Equals(m.Groups["repo"].Value, repo, StringComparison.OrdinalIgnoreCase)) { problem = "the callback address names another repository"; return null; }
        var rf = S("deployment", "ref");
        var sha = S("deployment", "sha")?.ToLowerInvariant();
        return new(deployment.Value, long.Parse(m.Groups["run"].Value, CultureInfo.InvariantCulture), installation.Value, repo, env, rf is { Length: > 0 and <= 255 } ? rf : null, GitHubNames.IsSha(sha) ? sha : null);
    }
}

/// <summary>What the protection rule reads of one gate: never more than this, and nothing here can write.</summary>
public sealed record ProtectedGate(string TrainId, string TrainTitle, string TrainStatus, string GateId, string GateName, string GateStatus);

public sealed record ProtectionVerdict(string State, string Reason, string? GateStatus);

/// <summary>
/// The decision, as one pure function (no clock, no database): Certified approves (so does Waived, which the app treats as satisfied everywhere else), Failed rejects with a readable reason, anything else holds, and every case
/// where the release or gate cannot be found rejects (fail closed: a deployment that ReleaseOS cannot place is not one it can vouch for). The function only READS a gate's status; it has no way to change one.
/// </summary>
public static class GitHubProtectionDecider
{
    public static ProtectionVerdict NoRule(string repository, string environment) =>
        new(GitHubProtectionStates.Rejected, $"ReleaseOS has no active protection rule for environment \"{environment}\" of {repository}. Add the rule under Integrations, Deployment gate, or remove ReleaseOS from the environment's protection rules on GitHub.", null);

    public static ProtectionVerdict NoRelease(string? reference, string? sha) =>
        new(GitHubProtectionStates.Rejected, $"No release in ReleaseOS is linked to {Describe(reference, sha)}. Build a release manifest that ends at this tag (Release, GitHub manifest), then run the deployment again.", null);

    /// <summary>Fail closed: a deployment without a commit cannot be compared with the certified commit (REOS-237).</summary>
    public static ProtectionVerdict NoSha(string? reference) =>
        new(GitHubProtectionStates.Rejected, $"The deployment request carries no commit SHA{(reference is null ? "" : $" for {Describe(reference, null)}")}, so ReleaseOS cannot check it against the commit its release certified. A tag or branch name alone is never approved.", null);

    /// <summary>The name is in a manifest but the commit is not the certified one (a moved tag, or a branch named like a tag).</summary>
    public static ProtectionVerdict CommitMismatch(string reference, string sha, IReadOnlyList<string> certified) =>
        new(GitHubProtectionStates.Rejected, $"\"{GitHubNames.Cut(reference, 80)}\" is in a release manifest, but this deployment is commit {Short(sha)} and the release certified {(certified.Count == 1 ? "commit " + Short(certified[0]) : "commits " + string.Join(", ", certified.Select(Short)))}. The tag or branch now points at a different commit; deploy the certified commit or build a new manifest and certify it.", null);

    /// <summary>States which commit was checked, so the decision record, the audit row and the GitHub comment all say it matched.</summary>
    public static ProtectionVerdict WithCommit(ProtectionVerdict v, string? sha) =>
        v.State == GitHubProtectionStates.Rejected || sha is null ? v : v with { Reason = $"{v.Reason} Commit {Short(sha)} is the commit in the release manifest." };

    private static string Short(string sha) => sha.Length > 7 ? sha[..7] : sha;

    public static ProtectionVerdict Ambiguous(string? reference, string? sha, int releases) =>
        new(GitHubProtectionStates.Rejected, $"{releases} releases in ReleaseOS list {Describe(reference, sha)}, so ReleaseOS cannot tell which gate applies. Keep one manifest for this tag and run the deployment again.", null);

    public static ProtectionVerdict NoGate(string trainTitle, string gateName) =>
        new(GitHubProtectionStates.Rejected, $"Release {trainTitle} has no gate named \"{gateName}\". Change the rule's gate name or add the gate to the release.", null);

    public static ProtectionVerdict Decide(ProtectedGate g) => g.TrainStatus == "Aborted"
        ? new(GitHubProtectionStates.Rejected, $"Release {g.TrainTitle} was aborted, so its deployments are not approved.", g.GateStatus)
        : g.GateStatus switch
        {
            "Certified" => new(GitHubProtectionStates.Approved, $"Gate \"{g.GateName}\" of release {g.TrainTitle} is Certified.", g.GateStatus),
            "Waived" => new(GitHubProtectionStates.Approved, $"Gate \"{g.GateName}\" of release {g.TrainTitle} was waived by its owner, which ReleaseOS treats as satisfied.", g.GateStatus),
            "Failed" => new(GitHubProtectionStates.Rejected, $"Gate \"{g.GateName}\" of release {g.TrainTitle} Failed. Deployments wait for it to be Certified.", g.GateStatus),
            _ => new(GitHubProtectionStates.Held, $"Waiting for gate \"{g.GateName}\" of release {g.TrainTitle}: it is {(g.GateStatus == "InProgress" ? "in progress" : "pending")}.", g.GateStatus),
        };

    /// <summary>The comment GitHub shows on the deployment: the readable reason and the way back to the release (the link only when the app's public address is configured, D52).</summary>
    public static string Comment(ProtectionVerdict v, string trainTitle, string? link)
    {
        var head = v.State == GitHubProtectionStates.Approved ? "ReleaseOS approved this deployment." : "ReleaseOS rejected this deployment.";
        var text = $"{head} {v.Reason}" + (link is null ? $" Release: {trainTitle}." : $" Release {trainTitle}: {link}");
        return text.Length <= 1000 ? text : text[..999] + "…";
    }

    private static string Describe(string? reference, string? sha) =>
        reference is not null && !(GitHubNames.IsSha(reference)) ? $"the ref \"{GitHubNames.Cut(reference, 80)}\"" : sha is not null ? $"commit {sha[..7]}" : "this deployment's ref";
}
