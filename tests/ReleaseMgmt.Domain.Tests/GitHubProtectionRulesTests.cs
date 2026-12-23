using System.Text;
using System.Text.Json;
using ReleaseMgmt.Domain.Sync;

namespace ReleaseMgmt.Domain.Tests;

/// <summary>REOS-171: the pure parts of the deployment protection rule: the App's narrow permissions, the signature, the request parser and the decision. Nothing here can write a gate: the decider takes a gate's status in and gives a verdict out.</summary>
public class GitHubProtectionRulesTests
{
    private static ProtectedGate Gate(string status, string train = "Planning") => new("t1", "R26.10", train, "g1", "Code Freeze", status);

    [Theory]
    [InlineData("Certified", "Approved")]
    [InlineData("Waived", "Approved")]
    [InlineData("Failed", "Rejected")]
    [InlineData("Pending", "Held")]
    [InlineData("InProgress", "Held")]
    public void A_gate_decides_the_deployment_and_only_Certified_or_Waived_approves(string gate, string state) =>
        Assert.Equal(state, GitHubProtectionDecider.Decide(Gate(gate)).State);

    [Fact]
    public void An_aborted_release_is_never_approved_even_with_a_Certified_gate_and_every_reason_is_readable()
    {
        var aborted = GitHubProtectionDecider.Decide(Gate("Certified", "Aborted"));
        Assert.Equal("Rejected", aborted.State); Assert.Contains("aborted", aborted.Reason);
        Assert.Contains("Failed", GitHubProtectionDecider.Decide(Gate("Failed")).Reason);
        Assert.Contains("in progress", GitHubProtectionDecider.Decide(Gate("InProgress")).Reason);
        Assert.Contains("pending", GitHubProtectionDecider.Decide(Gate("Pending")).Reason);
        Assert.Contains("waived", GitHubProtectionDecider.Decide(Gate("Waived")).Reason);
        foreach (var v in new[] { GitHubProtectionDecider.NoRelease("v1.2.3", null), GitHubProtectionDecider.NoRelease("main", new string('a', 40)), GitHubProtectionDecider.NoRelease(null, new string('a', 40)), GitHubProtectionDecider.Ambiguous("v1", null, 2),
                                  GitHubProtectionDecider.NoGate("R26.10", "CERT"), GitHubProtectionDecider.NoRule("acme/shop", "production"),
                                  GitHubProtectionDecider.NoSha("v1.2.3"), GitHubProtectionDecider.NoSha(null), GitHubProtectionDecider.CommitMismatch("v1.2.3", new string('c', 40), [new string('a', 40)]) })
        {
            Assert.Equal("Rejected", v.State);   // fail closed
            Assert.True(v.Reason.Length > 40 && v.Reason.Length <= 500, v.Reason);
        }
        Assert.Contains("commit aaaaaaa", GitHubProtectionDecider.NoRelease(null, new string('a', 40)).Reason);
        Assert.Contains("\"v1.2.3\"", GitHubProtectionDecider.NoRelease("v1.2.3", null).Reason);
        var mm = GitHubProtectionDecider.CommitMismatch("v1.2.3", new string('c', 40), [new string('a', 40)]).Reason;
        Assert.Contains("commit ccccccc", mm); Assert.Contains("certified commit aaaaaaa", mm);
        // a verdict that approves or holds says which commit was checked; a rejection is left as it is
        Assert.Contains("Commit aaaaaaa is the commit in the release manifest", GitHubProtectionDecider.WithCommit(GitHubProtectionDecider.Decide(Gate("Certified")), new string('a', 40)).Reason);
        var rej = GitHubProtectionDecider.Decide(Gate("Failed"));
        Assert.Equal(rej, GitHubProtectionDecider.WithCommit(rej, new string('a', 40)));
    }

    [Fact]
    public void The_comment_links_back_only_when_a_public_address_is_configured_and_is_cut_to_what_GitHub_takes()
    {
        var v = GitHubProtectionDecider.Decide(Gate("Certified"));
        var withLink = GitHubProtectionDecider.Comment(v, "R26.10", "https://reos.example/trains/t1");
        Assert.StartsWith("ReleaseOS approved this deployment.", withLink); Assert.Contains("https://reos.example/trains/t1", withLink);
        var without = GitHubProtectionDecider.Comment(v, "R26.10", null);
        Assert.DoesNotContain("http", without); Assert.Contains("R26.10", without);
        Assert.StartsWith("ReleaseOS rejected this deployment.", GitHubProtectionDecider.Comment(GitHubProtectionDecider.Decide(Gate("Failed")), "R26.10", null));
        Assert.True(GitHubProtectionDecider.Comment(new("Rejected", new string('x', 3000), null), "R", null).Length <= 1000);
    }

    [Fact]
    public void The_protection_App_asks_for_Deployments_write_and_Metadata_read_and_nothing_else_and_one_event()
    {
        Assert.Equal(["deployments", "metadata"], GitHubProtectionDefinition.Permissions.Keys.Order());
        Assert.Equal("write", GitHubProtectionDefinition.Permissions["deployments"]);
        Assert.Equal("read", GitHubProtectionDefinition.Permissions["metadata"]);
        Assert.DoesNotContain(GitHubProtectionDefinition.Permissions, p => p.Value == "admin");
        using var m = JsonDocument.Parse(GitHubProtectionDefinition.ManifestJson("n", "https://reos.example", "https://reos.example/api/github-protection/v1/x"));
        Assert.Equal(["deployment_protection_rule"], m.RootElement.GetProperty("default_events").EnumerateArray().Select(e => e.GetString()));
        Assert.False(m.RootElement.GetProperty("public").GetBoolean());
        Assert.Equal(2, m.RootElement.GetProperty("default_permissions").EnumerateObject().Count());
        // the read-only App of REOS-170 is untouched: it still asks for no write permission
        Assert.True(GitHubAppDefinition.IsReadOnly(GitHubAppDefinition.Permissions));
        Assert.False(GitHubAppDefinition.IsReadOnly(GitHubProtectionDefinition.Permissions));
    }

    [Fact]
    public void The_known_limits_of_GitHub_are_recorded()
    {
        Assert.Equal(6, GitHubProtectionLimits.MaxRulesPerEnvironment);
        var all = string.Join(' ', GitHubProtectionLimits.Known);
        Assert.Contains("public preview", all); Assert.Contains("Enterprise", all); Assert.Contains("at most 6", all); Assert.Contains("30 days", all);
    }

    [Fact]
    public void The_signature_is_sha256_equals_the_HMAC_of_the_raw_body_and_matches_an_independent_computation()
    {
        // GitHub's documented test vector (docs.github.com, "Validating webhook deliveries"): secret "It's a Secret to Everybody", payload "Hello, World!"
        const string expected = "sha256=757107ea0eb2509fc211221cce984b8a37570b6d7586c22c46f4379c8b043e17";
        var body = Encoding.UTF8.GetBytes("Hello, World!");
        Assert.Equal(expected, GitHubWebhookSignature.Compute("It's a Secret to Everybody", body));
        Assert.Equal(GitHubSignatureResult.Ok, GitHubWebhookSignature.Verify("It's a Secret to Everybody", body, expected));
        Assert.Equal(GitHubSignatureResult.Ok, GitHubWebhookSignature.Verify("It's a Secret to Everybody", body, expected.ToUpperInvariant().Replace("SHA256=", "sha256=")));
        Assert.Equal(GitHubSignatureResult.Invalid, GitHubWebhookSignature.Verify("another", body, expected));
        Assert.Equal(GitHubSignatureResult.Invalid, GitHubWebhookSignature.Verify("It's a Secret to Everybody", Encoding.UTF8.GetBytes("Hello, World?"), expected));
        Assert.Equal(GitHubSignatureResult.Invalid, GitHubWebhookSignature.Verify("It's a Secret to Everybody", body, "sha256=00"));
        Assert.Equal(GitHubSignatureResult.Missing, GitHubWebhookSignature.Verify("It's a Secret to Everybody", body, null));
        Assert.Equal(GitHubSignatureResult.Missing, GitHubWebhookSignature.Verify("It's a Secret to Everybody", body, "  "));
    }

    private static DeploymentRequest? Parse(string json, out string? problem) { using var d = JsonDocument.Parse(json); return DeploymentRequestParser.Parse(d.RootElement, out problem); }

    private const string Good = """{"action":"requested","environment":"production","deployment_callback_url":"https://api.github.com/repos/Acme/Shop/actions/runs/12345678901/deployment_protection_rule","deployment":{"id":99,"ref":"v1.0.0","sha":"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"},"repository":{"full_name":"Acme/Shop"},"installation":{"id":7}}""";

    [Fact]
    public void A_request_is_read_for_what_the_decision_needs_and_the_callback_address_only_gives_the_run_id()
    {
        var r = Parse(Good, out var problem)!;
        Assert.Null(problem);
        Assert.Equal(("acme/shop", "production", 99L, 12345678901L, 7L, "v1.0.0"), (r.Repository, r.EnvironmentName, r.DeploymentId, r.RunId, r.InstallationId, r.Ref));
        Assert.Equal(new string('a', 40), r.Sha);   // lower-cased like the schema wants
        // a GitHub Enterprise Server address is fine
        Assert.NotNull(Parse(Good.Replace("https://api.github.com/repos", "https://ghe.example/api/v3/repos"), out _));
    }

    [Theory]
    [InlineData("\"environment\":\"production\",", "", "environment")]
    [InlineData("\"installation\":{\"id\":7}", "\"installation\":{}", "installation")]
    [InlineData("\"id\":99,", "", "deployment id")]
    [InlineData("actions/runs/12345678901/deployment_protection_rule", "actions/runs/abc/deployment_protection_rule", "callback")]
    [InlineData("actions/runs/12345678901/deployment_protection_rule", "pulls/1", "callback")]
    [InlineData("\"full_name\":\"Acme/Shop\"", "\"full_name\":\"Acme/Other\"", "another repository")]
    [InlineData("\"full_name\":\"Acme/Shop\"", "\"full_name\":\"nonsense\"", "repository")]
    [InlineData("\"deployment_callback_url\":\"https://api.github.com/", "\"deployment_callback_url\":\"", "callback")]
    public void A_request_that_cannot_be_decided_is_refused_with_the_reason(string from, string to, string reason)
    {
        Assert.Null(Parse(Good.Replace(from, to), out var problem));
        Assert.Contains(reason, problem);
    }

    [Fact]
    public void A_sha_that_is_not_a_sha_and_an_oversized_ref_are_dropped_not_trusted()
    {
        var r = Parse(Good.Replace("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", "not-a-sha").Replace("\"v1.0.0\"", "\"" + new string('r', 300) + "\""), out _)!;
        Assert.Null(r.Sha); Assert.Null(r.Ref);
    }
}
