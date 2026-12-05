using ReleaseMgmt.Domain.Sync;

namespace ReleaseMgmt.Domain.Tests;

/// <summary>REOS-172: the pure rules of the Microsoft 365 write-back, and the permission list the Entra app asks for.</summary>
public class Microsoft365RulesTests
{
    // ---- the permissions: stated, minimal, delegated, asserted -----------------------------------------------------------------------

    [Fact]
    public void The_requested_scope_list_is_exactly_these_three_delegated_permissions()
    {
        Assert.Equal(["offline_access", "Calendars.ReadWrite", "ChannelMessage.Send"], Microsoft365Permissions.Delegated);
        Assert.Equal("offline_access Calendars.ReadWrite ChannelMessage.Send", Microsoft365Permissions.ScopeParameter);
    }

    [Fact]
    public void No_application_permission_no_mail_permission_and_nothing_tenant_wide_is_requested()
    {
        Assert.Empty(Microsoft365Permissions.Application);   // the client-credentials grant is never used: posting to a channel is delegated-only
        Assert.DoesNotContain(Microsoft365Permissions.Delegated, s => s.StartsWith("Mail", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(Microsoft365Permissions.Delegated, s => s.EndsWith(".All", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(Microsoft365Permissions.Delegated, s => s.Contains("Read", StringComparison.Ordinal) && !s.StartsWith("Calendars.ReadWrite"));   // nothing is read except the calendar the app writes
        Assert.DoesNotContain(".default", Microsoft365Permissions.ScopeParameter);
        Assert.Equal(Microsoft365Permissions.Delegated.Length, Microsoft365Permissions.Delegated.Distinct().Count());
    }

    [Fact]
    public void A_consent_that_carries_more_than_was_asked_is_recognised_and_what_is_missing_is_named()
    {
        var granted = Microsoft365Permissions.Parse("https://graph.microsoft.com/Calendars.ReadWrite https://graph.microsoft.com/ChannelMessage.Send offline_access openid profile email");
        Assert.Empty(Microsoft365Permissions.Unexpected(granted));
        Assert.Empty(Microsoft365Permissions.Missing(granted, outlook: true, teams: true));
        Assert.Equal(["Mail.Read"], Microsoft365Permissions.Unexpected([.. granted, "Mail.Read"]));
        Assert.Equal(["ChannelMessage.Send"], Microsoft365Permissions.Missing(["Calendars.ReadWrite", "offline_access"], outlook: true, teams: true));
        Assert.Equal(["offline_access"], Microsoft365Permissions.Missing(["Calendars.ReadWrite"], outlook: true, teams: false));
        Assert.Empty(Microsoft365Permissions.Missing(["offline_access"], outlook: false, teams: false));
    }

    // ---- ids, uids, text --------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("11111111-2222-4333-8444-555555555555", true)]
    [InlineData("11111111-2222-4333-8444-55555555555", false)]
    [InlineData("11111111-2222-4333-8444-55555555555G", false)]
    [InlineData("11111111-2222-4333-8444-55555555555A", false)]   // lower case only, as the database checks
    [InlineData("", false)]
    public void A_guid_is_the_lower_case_36_character_form(string s, bool ok) => Assert.Equal(ok, Microsoft365Rules.IsGuid(s));

    [Theory]
    [InlineData("19:abc123@thread.tacv2", true)]
    [InlineData("19:abc123@thread.skype", true)]
    [InlineData("general", false)]
    [InlineData("19:ab c@thread.tacv2", false)]
    [InlineData("19:", false)]
    public void A_channel_id_is_a_teams_thread_id(string s, bool ok) => Assert.Equal(ok, Microsoft365Rules.IsChannelId(s));

    [Theory]
    [InlineData("w1-window@releasemgmt", "DeploymentWindow", "w1")]
    [InlineData("t1-target@releasemgmt", "ReleaseTargetDate", "t1")]
    [InlineData("f1-freeze@releasemgmt", "FreezeWindow", "f1")]
    [InlineData("f2-chill@releasemgmt", "FreezeWindow", "f2")]
    [InlineData("m1-cab@releasemgmt", "CabMeeting", "m1")]
    public void An_ics_uid_names_what_the_event_is_about(string uid, string type, string id) => Assert.Equal((type, id), Microsoft365Rules.SubjectOfUid(uid));

    [Theory]
    [InlineData("g1-gate@releasemgmt")]
    [InlineData("m1-milestone@releasemgmt")]
    [InlineData("s1-step@releasemgmt")]
    [InlineData("t1-standard-clients@releasemgmt")]
    [InlineData("-window@releasemgmt")]
    [InlineData("something-else")]
    public void The_rest_of_the_feed_is_not_written_to_outlook(string uid) => Assert.Null(Microsoft365Rules.SubjectOfUid(uid));

    [Fact]
    public void A_post_is_html_encoded_and_links_only_to_http_addresses()
    {
        var html = Microsoft365Rules.PostHtml(new("announcement", "R26.10 <b>& more</b>", "Line one\nLine <script>x</script>", "https://releaseos.example.com/trains/t1?a=1&b=2"));
        Assert.Contains("<b>R26.10 &lt;b&gt;&amp; more&lt;/b&gt;</b>", html);
        Assert.Contains("<p>Line &lt;script&gt;x&lt;/script&gt;</p>", html);
        Assert.DoesNotContain("<script", html);
        Assert.Contains("href=\"https://releaseos.example.com/trains/t1?a=1&amp;b=2\"", html);
        Assert.DoesNotContain("href", Microsoft365Rules.PostHtml(new("announcement", "t", "x", "javascript:alert(1)")));
        Assert.DoesNotContain("href", Microsoft365Rules.PostHtml(new("announcement", "t", "x", null)));
    }

    [Fact]
    public void Plain_text_loses_control_characters_and_is_cut()
    {
        Assert.Equal("ab", Microsoft365Rules.Plain("a\u0007b\r", 10));
        Assert.Equal("a\nb", Microsoft365Rules.Plain("a\nb", 10));
        Assert.Equal("abc", Microsoft365Rules.Plain("abcdef", 3));
        Assert.Null(Microsoft365Rules.Plain("  \u0001 ", 10));
        Assert.Null(Microsoft365Rules.Plain(null, 10));
    }

    [Fact]
    public void The_hash_tells_a_delete_from_fields_and_a_create_from_an_update_not_at_all()
    {
        Assert.Equal(Microsoft365Rules.Hash("Create", "{\"a\":1}"), Microsoft365Rules.Hash("Update", "{\"a\":1}"));
        Assert.NotEqual(Microsoft365Rules.Hash("Update", "{\"a\":1}"), Microsoft365Rules.Hash("Delete", "{\"a\":1}"));
        Assert.NotEqual(Microsoft365Rules.Hash("Update", "{\"a\":1}"), Microsoft365Rules.Hash("Update", "{\"a\":2}"));
        Assert.Equal(64, Microsoft365Rules.Hash("Update", "x").Length);
    }

    [Fact]
    public void The_ics_sequence_does_not_change_what_an_event_is()
    {
        var e = new Microsoft365EventValue("t1-target@releasemgmt", "R26.10: target", "2026-12-10", "2026-12-11", true, null, ["Production"], "Release type: Production", "free", 3);
        var a = Microsoft365Rules.PlanEvent(e, false);
        var b = Microsoft365Rules.PlanEvent(e with { Sequence = 9 }, false);
        Assert.Equal(a.Value, b.Value);
        Assert.Equal(Microsoft365Operations.Delete, Microsoft365Rules.PlanEvent(e, true).Operation);
        Assert.NotEqual(a.Value, Microsoft365Rules.PlanEvent(e with { Start = "2026-12-12" }, false).Value);
    }

    [Fact]
    public void An_event_and_its_transaction_id_are_stable_per_uid()
    {
        Assert.Equal(Microsoft365Rules.TransactionId("a@x"), Microsoft365Rules.TransactionId("a@x"));
        Assert.NotEqual(Microsoft365Rules.TransactionId("a@x"), Microsoft365Rules.TransactionId("b@x"));
        Assert.StartsWith("releaseos-", Microsoft365Rules.TransactionId("a@x"));
        Assert.True(Microsoft365Rules.TransactionId("a@x").Length <= 255);
    }

    [Theory]
    [InlineData("2026-12-10", "2026-12-10T00:00:00")]
    [InlineData("2026-12-10T02:30:00Z", "2026-12-10T02:30:00")]
    public void Graph_gets_the_time_without_a_zone_suffix_and_the_zone_apart(string iso, string graph) => Assert.Equal(graph, Microsoft365Rules.GraphDateTime(iso));

    [Fact]
    public void Backoff_doubles_honours_retry_after_and_is_capped()
    {
        var b = TimeSpan.FromSeconds(30);
        Assert.Equal(TimeSpan.FromSeconds(30), Microsoft365Rules.Backoff(1, b, null, TimeSpan.FromHours(1)));
        Assert.Equal(TimeSpan.FromSeconds(120), Microsoft365Rules.Backoff(3, b, null, TimeSpan.FromHours(1)));
        Assert.Equal(TimeSpan.FromMinutes(10), Microsoft365Rules.Backoff(1, b, TimeSpan.FromMinutes(10), TimeSpan.FromHours(1)));
        Assert.Equal(TimeSpan.FromMinutes(15), Microsoft365Rules.Backoff(9, b, null, TimeSpan.FromMinutes(15)));
    }

    // ---- the token bucket -------------------------------------------------------------------------------------------------------

    [Fact]
    public void The_bucket_allows_a_burst_then_makes_the_caller_wait_and_refills_with_the_clock()
    {
        var t0 = new DateTime(2026, 12, 4, 10, 0, 0, DateTimeKind.Utc);
        var bucket = new TokenBucket(3, 2, t0);
        for (var i = 0; i < 3; i++) Assert.True(bucket.TryTake(t0, out var w) && w == TimeSpan.Zero);
        Assert.False(bucket.TryTake(t0, out var wait));
        Assert.Equal(TimeSpan.FromSeconds(0.5), wait);   // one token at two a second
        Assert.False(bucket.TryTake(t0.AddSeconds(0.25), out wait));
        Assert.Equal(TimeSpan.FromSeconds(0.25), wait);
        Assert.True(bucket.TryTake(t0.AddSeconds(0.5), out _));
        Assert.False(bucket.TryTake(t0.AddSeconds(0.5), out _));
        Assert.True(bucket.TryTake(t0.AddHours(1), out _));   // refilled, but never above its capacity
        Assert.True(bucket.TryTake(t0.AddHours(1), out _));
        Assert.True(bucket.TryTake(t0.AddHours(1), out _));
        Assert.False(bucket.TryTake(t0.AddHours(1), out _));
    }
}
