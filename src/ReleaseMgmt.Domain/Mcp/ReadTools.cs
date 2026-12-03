using System.Text.Json.Nodes;

namespace ReleaseMgmt.Domain.Mcp;

/// <summary>
/// REOS-190 (D58): the read-only tools shared by the MCP server and the natural-language query. A tool can only <b>read</b>: <see cref="IReadTool"/> has no write member, every tool is declared
/// <c>readOnlyHint: true</c>, and tests enumerate the tool list, scan the tool sources for any write path and compare the database before and after every tool is called. The caller is the person an API
/// token acts as (or the signed-in person for the in-app query), in the workspace the request resolved; a tool never takes a workspace or a user from its arguments.
/// </summary>
/// <param name="Via">Where the call came from, for the audit row: <c>mcp:&lt;token name&gt;</c> or <c>query</c>.</param>
public sealed record ReadCaller(string WorkspaceId, string UserId, string? Role, string Via);

/// <summary>One row a tool read, and what an answer cites. <c>Type</c> + <c>Id</c> name the record in the app (a release, a gate, an approval request, a metric); <c>Text</c> is a one-paragraph reading of it.</summary>
public sealed record ReadRecord(string Type, string Id, string Title, string Text, JsonObject? Data = null);

/// <param name="Truncated">The tool had more rows than it returns (every tool caps what it returns); the text says so too.</param>
public sealed record ReadToolResult(IReadOnlyList<ReadRecord> Records, bool Truncated = false, string? Note = null);

/// <summary>A tool as the MCP <c>tools/list</c> shows it. <see cref="Roles"/> are the roles that may call it: exactly the roles the matching API endpoint admits (a test compares).</summary>
public sealed record ReadToolSpec(string Name, string Description, JsonObject InputSchema, IReadOnlyList<string> Roles);

public enum ReadToolOutcome { Ok, UnknownTool, InvalidArguments, Denied, NotFound, Failed }

public sealed record ReadToolCall(ReadToolOutcome Outcome, ReadToolResult? Result = null, string? Message = null)
{
    public bool IsOk => Outcome == ReadToolOutcome.Ok;
}

/// <summary>A read-only tool. There is deliberately no write member, and no way to be handed one.</summary>
public interface IReadTool
{
    ReadToolSpec Spec { get; }
    Task<ReadToolResult> RunAsync(ReadCaller caller, JsonObject args, CancellationToken ct);
}

/// <summary>Raised by a tool for a request that is wrong, not a fault: an unknown id, a bad date.</summary>
public sealed class ReadToolException(ReadToolOutcome outcome, string message) : Exception(message)
{
    public ReadToolOutcome Outcome { get; } = outcome;
}

/// <summary>The one door to the tools: lists them for a role and calls one as a person. Validates the arguments against the tool's schema, checks the role, and answers every failure as a <see cref="ReadToolCall"/>.</summary>
public interface IReadToolCatalog
{
    IReadOnlyList<ReadToolSpec> Specs(string? role);
    Task<ReadToolCall> CallAsync(ReadCaller caller, string name, JsonObject? args, CancellationToken ct = default);
}
