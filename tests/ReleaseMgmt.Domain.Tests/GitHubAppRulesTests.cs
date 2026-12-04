using System.Text.Json;
using ReleaseMgmt.Domain.Sync;

namespace ReleaseMgmt.Domain.Tests;

/// <summary>REOS-170: the pure rules of the GitHub App: it asks for read permissions only, names are plain, the manifest picks exactly the merged pull requests in range, and the rate-limit wait follows GitHub's rules.</summary>
public class GitHubAppRulesTests
{
    [Fact]
    public void The_app_manifest_requests_no_write_permission()
    {
        Assert.NotEmpty(GitHubAppDefinition.Permissions);
        Assert.All(GitHubAppDefinition.Permissions, p => Assert.Equal("read", p.Value));
        using var doc = JsonDocument.Parse(GitHubAppDefinition.ManifestJson("ReleaseOS", "https://releases.example.com", "https://releases.example.com/api/inbound/v1/abc"));
        var perms = doc.RootElement.GetProperty("default_permissions").EnumerateObject().ToList();
        Assert.Equal(GitHubAppDefinition.Permissions.Count, perms.Count);
        Assert.All(perms, p => Assert.Equal("read", p.Value.GetString()));
        Assert.DoesNotContain(perms, p => p.Value.GetString() is "write" or "admin");
        Assert.Equal(GitHubAppDefinition.Events, doc.RootElement.GetProperty("default_events").EnumerateArray().Select(e => e.GetString()).ToArray());
        Assert.False(doc.RootElement.GetProperty("public").GetBoolean());
        Assert.True(doc.RootElement.GetProperty("hook_attributes").GetProperty("active").GetBoolean());
        Assert.False(doc.RootElement.TryGetProperty("request_oauth_on_install", out _));
    }

    [Theory]
    [InlineData("""{"metadata":"read","pull_requests":"read"}""", true)]
    [InlineData("""{"metadata":"read","contents":"none"}""", true)]
    [InlineData("{}", true)]
    [InlineData("""{"contents":"write"}""", false)]
    [InlineData("""{"organization_administration":"admin"}""", false)]
    [InlineData("""{"metadata":"read","issues":"write"}""", false)]
    [InlineData("""{"contents":"READ"}""", false)]   // an unknown spelling is not read-only
    [InlineData("""{"contents":1}""", false)]
    [InlineData("[1]", false)]
    [InlineData("not json", false)]
    public void Only_read_permissions_are_read_only(string json, bool expected) => Assert.Equal(expected, GitHubAppDefinition.IsReadOnlyJson(json));

    [Theory]
    [InlineData("Acme/Shop", "acme/shop")]
    [InlineData(" acme/shop.v2 ", "acme/shop.v2")]
    [InlineData("acme/shop/extra", null)]
    [InlineData("acme", null)]
    [InlineData("acme/", null)]
    [InlineData("/shop", null)]
    [InlineData("acme/sh op", null)]
    [InlineData("acme/..", null)]
    [InlineData("ac me/shop", null)]
    [InlineData("", null)]
    public void Repository_names(string input, string? expected) => Assert.Equal(expected, GitHubNames.Repository(input));

    [Theory]
    [InlineData("v1.0.0", "v1.0.0")]
    [InlineData("release/2026.12+build-5", "release/2026.12+build-5")]
    [InlineData("v 1", null)]
    [InlineData("v1\n", "v1")]
    [InlineData("tag;drop", null)]
    public void Tag_names(string input, string? expected) => Assert.Equal(expected, GitHubNames.Tag(input));

    private static GitHubPull P(int n, string sha, int day, string title = "t") => new(n, title, "ann", "main", new DateTime(2026, 11, day, 9, 0, 0, DateTimeKind.Utc), sha);

    [Fact]
    public void The_manifest_is_exactly_the_pull_requests_whose_merge_commit_is_in_the_range()
    {
        var range = new HashSet<string> { "c4", "c5", "c6", "c7" };
        var chosen = GitHubManifestRules.Select([P(1, "c2", 2), P(5, "c7", 14), P(2, "c4", 10), P(4, "c6", 12), P(6, "c8", 20), P(7, "zz", 13), P(2, "c4", 10)], range);
        Assert.Equal([2, 4, 5], chosen.Select(p => p.Number));   // by merge time; #2 once although it was listed twice; #1, #6 and #7 are out
    }

    [Fact]
    public void An_empty_range_is_an_empty_manifest() => Assert.Empty(GitHubManifestRules.Select([P(1, "c2", 2)], new HashSet<string>()));

    [Fact]
    public void The_csv_escapes_and_defuses_formulas()
    {
        var csv = GitHubManifestRules.Csv("acme/shop", "v1.0.0", "v1.1.0", [new(4, "Fix =SUM(a,b), \"q\"", "bob", new DateTime(2026, 11, 12, 9, 0, 0, DateTimeKind.Utc), new string('a', 40)), new(5, "@cmd", null, new DateTime(2026, 11, 14, 9, 0, 0, DateTimeKind.Utc), new string('b', 40))]);
        var lines = csv.TrimEnd().Split("\r\n");
        Assert.Equal("repository,from_tag,to_tag,number,title,author,merged_at,merge_commit", lines[0]);
        Assert.Equal("acme/shop,v1.0.0,v1.1.0,4,\"Fix =SUM(a,b), \"\"q\"\"\",bob,2026-11-12T09:00:00Z," + new string('a', 40), lines[1]);
        Assert.StartsWith("acme/shop,v1.0.0,v1.1.0,5,'@cmd,,", lines[2]);
        Assert.EndsWith("\r\n", csv);
    }

    [Theory]
    [InlineData(429, null, false, null, true)]
    [InlineData(403, null, true, null, true)]                                           // a Retry-After on a 403
    [InlineData(403, 0, false, null, true)]                                             // the primary budget is spent
    [InlineData(403, 4000, false, "You have exceeded a secondary rate limit.", true)]   // the secondary limit's own message
    [InlineData(403, 4000, false, "Resource not accessible by integration", false)]     // a refusal, not a limit
    [InlineData(403, null, false, null, false)]
    [InlineData(401, null, true, null, false)]
    [InlineData(500, null, true, null, false)]
    public void A_403_is_a_rate_limit_only_when_it_says_so(int status, int? remaining, bool retryAfter, string? message, bool expected) =>
        Assert.Equal(expected, GitHubRateLimit.IsRateLimit(status, remaining, retryAfter, message));

    [Fact]
    public void The_wait_follows_retry_after_then_the_reset_then_a_doubling_minute()
    {
        var now = DateTimeOffset.Parse("2026-12-03T12:00:00Z");
        Assert.Equal(TimeSpan.FromSeconds(17), GitHubRateLimit.Wait(1, TimeSpan.FromSeconds(17), now.AddSeconds(500), now));   // Retry-After wins over the reset
        Assert.Equal(TimeSpan.FromSeconds(31), GitHubRateLimit.Wait(1, null, now.AddSeconds(30), now));                         // a second past the reset
        Assert.Equal(TimeSpan.FromSeconds(60), GitHubRateLimit.Wait(1, null, null, now));
        Assert.Equal(TimeSpan.FromSeconds(120), GitHubRateLimit.Wait(2, null, null, now));
        Assert.Equal(TimeSpan.FromSeconds(240), GitHubRateLimit.Wait(3, null, null, now));
        Assert.Equal(GitHubRateLimit.Cap, GitHubRateLimit.Wait(9, null, null, now));
        Assert.Equal(GitHubRateLimit.Cap, GitHubRateLimit.Wait(1, TimeSpan.FromHours(3), null, now));
        Assert.Equal(TimeSpan.Zero, GitHubRateLimit.Wait(1, null, now.AddSeconds(-30), now));                                   // a reset already past
    }
}
