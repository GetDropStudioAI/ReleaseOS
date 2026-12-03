using System.Text.Json;
using ReleaseMgmt.Domain.Sync;

namespace ReleaseMgmt.Domain.Tests;

/// <summary>REOS-169: the pure rules of ServiceNow write-back: what to send, the idempotency hash and correlation id, the close mapping and how a CAB approval value is read.</summary>
public class ServiceNowWritebackRulesTests
{
    private static readonly DateTime S = new(2026, 10, 30, 2, 0, 0, DateTimeKind.Utc), E = new(2026, 10, 30, 6, 0, 0, DateTimeKind.Utc);
    private static Dictionary<string, string> Fields(ServiceNowDesired d) => JsonSerializer.Deserialize<Dictionary<string, string>>(d.Value)!;

    [Fact]
    public void An_open_release_plans_the_fields_and_never_a_state()
    {
        var d = ServiceNowWritebackRules.Plan("R26.10", "RLS-4", "Gated", null, "https://releaseos.example.com/trains/t1", S, E);
        Assert.Equal(ServiceNowOperations.Update, d.Operation);
        var f = Fields(d);
        Assert.Equal("ReleaseOS: RLS-4 R26.10", f["short_description"]);
        Assert.Equal("Release RLS-4 R26.10 is Gated in ReleaseOS. https://releaseos.example.com/trains/t1", f["description"]);
        Assert.Equal("2026-10-30 02:00:00", f["start_date"]);
        Assert.Equal("2026-10-30 06:00:00", f["end_date"]);
        Assert.False(f.ContainsKey("state"));   // ServiceNow's workflow and its CAB own the state
    }

    [Fact]
    public void A_missing_window_or_link_is_left_out_and_a_backwards_window_is_not_sent()
    {
        var f = Fields(ServiceNowWritebackRules.Plan("t", null, "Planning", null, null, null, null));
        Assert.False(f.ContainsKey("start_date"));
        Assert.Equal("Release t is Planning in ReleaseOS.", f["description"]);
        Assert.False(Fields(ServiceNowWritebackRules.Plan("t", null, "Planning", null, null, E, S)).ContainsKey("end_date"));
    }

    [Theory]
    [InlineData("Successful", "successful")]
    [InlineData("SuccessfulWithIssues", "successful_issues")]
    [InlineData("Unsuccessful", "unsuccessful")]
    [InlineData(null, "unsuccessful")]
    public void A_completed_release_closes_with_the_matching_close_code(string? releaseCode, string snCode)
    {
        var d = ServiceNowWritebackRules.Plan("R", "RLS-1", "Complete", releaseCode, null, S, E);
        Assert.Equal(ServiceNowOperations.Close, d.Operation);
        var f = Fields(d);
        Assert.Equal("3", f["state"]);
        Assert.Equal(snCode, f["close_code"]);
        Assert.Contains("ReleaseOS", f["close_notes"]);
        Assert.False(f.ContainsKey("short_description"));
    }

    [Fact]
    public void An_aborted_release_closes_as_unsuccessful()
    {
        var f = Fields(ServiceNowWritebackRules.Plan("R", null, "Aborted", null, null, null, null));
        Assert.Equal("unsuccessful", f["close_code"]);
        Assert.Contains("aborted", f["close_notes"]);
    }

    [Fact]
    public void Release_titles_lose_control_characters_and_are_cut()
    {
        var f = Fields(ServiceNowWritebackRules.Plan("Pay\r\nments\u0007 " + new string('x', 400), "RLS-1", "Planning", null, null, null, null));
        Assert.DoesNotContain("\n", f["short_description"], StringComparison.Ordinal);
        Assert.DoesNotContain("\u0007", f["short_description"], StringComparison.Ordinal);
        Assert.True(f["short_description"].Length <= ServiceNowWritebackRules.MaxShort);
        Assert.Null(ServiceNowWritebackRules.Plain("\r\n\t"));
    }

    [Fact]
    public void A_create_and_an_update_of_the_same_fields_have_the_same_hash_and_a_close_differs()
    {
        var u = ServiceNowWritebackRules.Plan("R", "RLS-1", "Planning", null, null, null, null);
        Assert.Equal(ServiceNowWritebackRules.Hash(ServiceNowOperations.Create, u.Value), ServiceNowWritebackRules.Hash(ServiceNowOperations.Update, u.Value));
        Assert.NotEqual(ServiceNowWritebackRules.Hash(ServiceNowOperations.Update, u.Value), ServiceNowWritebackRules.Hash(ServiceNowOperations.Close, u.Value));
        Assert.Equal(64, ServiceNowWritebackRules.Hash("Create", "x").Length);
        Assert.NotEqual(ServiceNowWritebackRules.Hash("Create", "x"), ServiceNowWritebackRules.Hash("Create", "y"));
    }

    [Fact]
    public void The_correlation_id_fits_the_column_and_sys_ids_are_32_lower_case_hex()
    {
        Assert.True(ServiceNowWritebackRules.CorrelationId(Guid.CreateVersion7().ToString()).Length is >= 10 and <= 60);
        Assert.True(ServiceNowWritebackRules.IsSysId(new string('a', 32)));
        Assert.False(ServiceNowWritebackRules.IsSysId(new string('A', 32)));
        Assert.False(ServiceNowWritebackRules.IsSysId(new string('a', 31)));
        Assert.False(ServiceNowWritebackRules.IsSysId(null));
    }

    [Theory]
    [InlineData("approved", ServiceNowCabApprovals.Approved)]
    [InlineData("Approved", ServiceNowCabApprovals.Approved)]
    [InlineData("rejected", ServiceNowCabApprovals.Rejected)]
    [InlineData("requested", ServiceNowCabApprovals.Requested)]
    [InlineData("not requested", ServiceNowCabApprovals.NotRequested)]
    [InlineData("not_requested", ServiceNowCabApprovals.NotRequested)]
    [InlineData("Not Yet Requested", ServiceNowCabApprovals.NotRequested)]
    public void The_approval_field_is_read_by_its_value_or_its_label(string raw, string expected) => Assert.Equal(expected, ServiceNowCabApprovals.Normalize(raw));

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("maybe")]
    [InlineData("approved by the board")]
    public void Anything_else_is_not_guessed(string raw) => Assert.Null(ServiceNowCabApprovals.Normalize(raw));

    [Fact]
    public void The_evidence_hash_ties_the_row_to_the_answer()
    {
        var a = ServiceNowWritebackRules.EvidenceHash("CHG0030001", new string('a', 32), "approved", "Scheduled");
        Assert.Equal(a, ServiceNowWritebackRules.EvidenceHash("CHG0030001", new string('a', 32), "approved", "Scheduled"));
        Assert.NotEqual(a, ServiceNowWritebackRules.EvidenceHash("CHG0030001", new string('a', 32), "rejected", "Scheduled"));
        Assert.NotEqual(a, ServiceNowWritebackRules.EvidenceHash("CHG0030002", new string('a', 32), "approved", "Scheduled"));
    }

    [Fact]
    public void Change_numbers_are_change_requests_not_change_tasks()
    {
        Assert.True(ExternalKeys.IsServiceNowChange("CHG0030001"));
        Assert.False(ExternalKeys.IsServiceNowChange("CTASK0010001"));
        Assert.False(ExternalKeys.IsServiceNowChange("chg0030001"));
        Assert.False(ExternalKeys.IsServiceNowChange("CHG1"));
    }
}
