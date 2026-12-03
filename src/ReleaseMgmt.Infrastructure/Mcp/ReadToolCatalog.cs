using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using ReleaseMgmt.Domain.Mcp;

namespace ReleaseMgmt.Infrastructure.Mcp;

/// <summary>
/// REOS-190: the one door to the read-only tools. Order of checks: the tool exists; the caller has a workspace, a person and a role the tool admits; the arguments match the tool's schema (unknown
/// arguments are refused, so a caller cannot pass a workspace or user id the tool does not declare); then the tool runs. Each tool filters by the caller's workspace itself (on top of the database's own workspace filter), so a record of another workspace is "not found".
/// Nothing here writes, and an unexpected fault is logged and answered as <see cref="ReadToolOutcome.Failed"/> without its text.
/// </summary>
public sealed class ReadToolCatalog(IEnumerable<IReadTool> tools, ILogger<ReadToolCatalog> log) : IReadToolCatalog
{
    private readonly IReadOnlyDictionary<string, IReadTool> _tools = tools.ToDictionary(t => t.Spec.Name, StringComparer.Ordinal);

    public IReadOnlyList<ReadToolSpec> Specs(string? role) =>
        [.. _tools.Values.Select(t => t.Spec).Where(s => role is not null && s.Roles.Contains(role)).OrderBy(s => s.Name, StringComparer.Ordinal)];

    public async Task<ReadToolCall> CallAsync(ReadCaller caller, string name, JsonObject? args, CancellationToken ct = default)
    {
        if (!_tools.TryGetValue(name ?? "", out var tool)) return new(ReadToolOutcome.UnknownTool, Message: $"There is no tool named '{Clip(name)}'");
        if (string.IsNullOrWhiteSpace(caller.WorkspaceId) || string.IsNullOrWhiteSpace(caller.UserId))
            return new(ReadToolOutcome.Denied, Message: "There is no signed-in person or workspace for this call");
        if (caller.Role is null || !tool.Spec.Roles.Contains(caller.Role))
            return new(ReadToolOutcome.Denied, Message: $"The role {caller.Role ?? "(none)"} may not use {name}");
        var bad = Validate(tool.Spec.InputSchema, args);
        if (bad is not null) return new(ReadToolOutcome.InvalidArguments, Message: bad);
        try
        {
            var result = await tool.RunAsync(caller, args ?? new JsonObject(), ct);
            return new(ReadToolOutcome.Ok, result);
        }
        catch (ReadToolException ex) { return new(ex.Outcome, Message: ex.Message); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            log.LogError(ex, "Read tool {Tool} failed in workspace {Workspace}", name, caller.WorkspaceId);   // surfaced in the log; the caller gets no exception text
            return new(ReadToolOutcome.Failed, Message: "The tool could not be completed; if it keeps failing, report the time and the tool name");
        }
    }

    private static string Clip(string? s) => s is null ? "" : s.Length > 60 ? s[..60] : s;

    /// <summary>A small JSON-Schema check: object with <c>properties</c>, <c>required</c>; each property a string (<c>maxLength</c>, <c>enum</c>) or an integer (<c>minimum</c>, <c>maximum</c>). Unknown properties are refused.</summary>
    public static string? Validate(JsonObject schema, JsonObject? args)
    {
        var props = schema["properties"] as JsonObject ?? new JsonObject();
        args ??= new JsonObject();
        foreach (var (key, _) in args)
            if (!props.ContainsKey(key)) return $"'{Clip(key)}' is not an argument of this tool; it takes: {(props.Count == 0 ? "none" : string.Join(", ", props.Select(p => p.Key)))}";
        foreach (var r in (schema["required"] as JsonArray) ?? [])
            if (r?.GetValue<string>() is { } req && args[req] is null) return $"'{req}' is required";
        foreach (var (key, def) in props)
        {
            var v = args[key];
            if (v is null) continue;
            var type = (string?)def?["type"];
            if (type == "string")
            {
                if (v is not JsonValue sv || !sv.TryGetValue<string>(out var s)) return $"'{key}' must be text";
                if (def?["maxLength"] is { } ml && s.Length > (int)ml) return $"'{key}' is at most {(int)ml} characters";
                if (def?["enum"] is JsonArray en && !en.Any(e => string.Equals((string?)e, s, StringComparison.Ordinal))) return $"'{key}' is one of {string.Join(", ", en.Select(e => (string?)e))}";
            }
            else if (type == "integer")
            {
                if (v is not JsonValue iv || !iv.TryGetValue<int>(out var i)) return $"'{key}' must be a whole number";
                if (def?["minimum"] is { } mn && i < (int)mn) return $"'{key}' is at least {(int)mn}";
                if (def?["maximum"] is { } mx && i > (int)mx) return $"'{key}' is at most {(int)mx}";
            }
            else return $"'{key}' has an unsupported type";
        }
        return null;
    }
}
