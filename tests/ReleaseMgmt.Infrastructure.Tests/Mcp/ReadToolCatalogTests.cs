using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using ReleaseMgmt.Domain.Ai;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Mcp;
using ReleaseMgmt.Infrastructure.Ai;
using ReleaseMgmt.Infrastructure.Mcp;

namespace ReleaseMgmt.Infrastructure.Tests.Mcp;

/// <summary>REOS-190: the catalog is the one door to the read-only tools: role, schema and failure handling, without a database.</summary>
public class ReadToolCatalogTests
{
    private sealed class FakeTool(string name, string[] roles, Func<JsonObject, ReadToolResult> run) : IReadTool
    {
        public int Runs;
        public ReadToolSpec Spec { get; } = new(name, "test", ToolKit.Schema(new JsonObject { ["id"] = ToolKit.Str("id", 8), ["limit"] = ToolKit.Int("n", 1, 5), ["status"] = ToolKit.Str("s", 10, "A", "B") }, "id"), roles);
        public Task<ReadToolResult> RunAsync(ReadCaller caller, JsonObject args, CancellationToken ct) { Runs++; return Task.FromResult(run(args)); }
    }

    private static readonly ReadCaller Viewer = new("w1", "u1", Roles.Viewer, "test");
    private static ReadToolCatalog Catalog(params IReadTool[] t) => new(t, NullLogger<ReadToolCatalog>.Instance);
    private static ReadToolResult One() => new([new("Release", "r1", "R", "text")]);

    [Fact]
    public async Task A_tool_a_role_does_not_admit_is_neither_listed_nor_run()
    {
        var gov = new FakeTool("get_gov", [Roles.GovernanceOfficer], _ => One());
        var all = new FakeTool("get_all", Roles.All, _ => One());
        var c = Catalog(gov, all);
        Assert.Equal(["get_all"], c.Specs(Roles.Viewer).Select(s => s.Name).ToArray());
        Assert.Equal(["get_all", "get_gov"], c.Specs(Roles.GovernanceOfficer).Select(s => s.Name).ToArray());
        Assert.Empty(c.Specs(null));
        var r = await c.CallAsync(Viewer, "get_gov", new JsonObject { ["id"] = "x" });
        Assert.Equal(ReadToolOutcome.Denied, r.Outcome);
        Assert.Equal(0, gov.Runs);   // refused before the tool ran
        Assert.Equal(ReadToolOutcome.Denied, (await c.CallAsync(Viewer with { Role = null }, "get_all", new JsonObject { ["id"] = "x" })).Outcome);
        Assert.Equal(ReadToolOutcome.Denied, (await c.CallAsync(Viewer with { WorkspaceId = "" }, "get_all", new JsonObject { ["id"] = "x" })).Outcome);
        Assert.Equal(ReadToolOutcome.Denied, (await c.CallAsync(Viewer with { UserId = "" }, "get_all", new JsonObject { ["id"] = "x" })).Outcome);
        Assert.Equal(ReadToolOutcome.UnknownTool, (await c.CallAsync(Viewer, "advance_release", new JsonObject())).Outcome);
    }

    [Theory]
    [InlineData("""{}""", "required")]
    [InlineData("""{"id":"x","workspaceId":"w2"}""", "not an argument")]
    [InlineData("""{"id":"x","limit":9}""", "at most 5")]
    [InlineData("""{"id":"x","limit":0}""", "at least 1")]
    [InlineData("""{"id":"x","limit":"3"}""", "whole number")]
    [InlineData("""{"id":"x","limit":1.5}""", "whole number")]
    [InlineData("""{"id":5}""", "must be text")]
    [InlineData("""{"id":"123456789"}""", "at most 8 characters")]
    [InlineData("""{"id":"x","status":"C"}""", "one of A, B")]
    public async Task Arguments_outside_the_schema_never_reach_the_tool(string json, string why)
    {
        var tool = new FakeTool("get_x", Roles.All, _ => One());
        var r = await Catalog(tool).CallAsync(Viewer, "get_x", JsonNode.Parse(json)!.AsObject());
        Assert.Equal(ReadToolOutcome.InvalidArguments, r.Outcome);
        Assert.Contains(why, r.Message);
        Assert.Equal(0, tool.Runs);
    }

    [Fact]
    public async Task A_valid_call_runs_and_a_fault_is_answered_without_its_text()
    {
        var ok = Catalog(new FakeTool("get_x", Roles.All, _ => One()));
        var r = await ok.CallAsync(Viewer, "get_x", new JsonObject { ["id"] = "x", ["limit"] = 3, ["status"] = "A" });
        Assert.True(r.IsOk);
        Assert.Single(r.Result!.Records);

        var boom = Catalog(new FakeTool("get_x", Roles.All, _ => throw new InvalidOperationException("secret connection string")));
        var f = await boom.CallAsync(Viewer, "get_x", new JsonObject { ["id"] = "x" });
        Assert.Equal(ReadToolOutcome.Failed, f.Outcome);
        Assert.DoesNotContain("secret", f.Message);

        var nf = Catalog(new FakeTool("get_x", Roles.All, _ => throw new ReadToolException(ReadToolOutcome.NotFound, "There is no release with that id")));
        Assert.Equal(ReadToolOutcome.NotFound, (await nf.CallAsync(Viewer, "get_x", new JsonObject { ["id"] = "x" })).Outcome);
    }

    [Fact]
    public void The_query_names_a_release_by_key_or_by_title_and_nothing_else()
    {
        ReadRecord R(string id, string key, string title) => new("Release", id, title, "t", new JsonObject { ["id"] = id, ["key"] = key, ["title"] = title });
        var rows = new[] { R("1", "REL-12", "Spring release"), R("2", "REL-7", "Autumn"), R("3", "", "Hotfix 4"), new ReadRecord("Gate", "g", "Spring release", "t") };
        Assert.Equal(["1"], AiReleaseQuery.Match("what is the status of rel-12?", rows).Select(r => r.Id).ToArray());
        Assert.Equal(["2"], AiReleaseQuery.Match("is Autumn on track", rows).Select(r => r.Id).ToArray());
        Assert.Equal(["1", "3"], AiReleaseQuery.Match("Spring release and hotfix 4 and REL-12", rows).Select(r => r.Id).ToArray());
        Assert.Empty(AiReleaseQuery.Match("what is blocked", rows));
        Assert.Empty(AiReleaseQuery.Match("REL-99", rows));
    }

    [Fact]
    public void The_query_source_is_readable_by_every_role_and_unknown_sources_are_refused()
    {
        foreach (var role in Roles.All) Assert.True(AiReadPolicy.Allows(role, AiSources.QueryTools));
        Assert.False(AiReadPolicy.Allows(null, AiSources.QueryTools));
    }
}
