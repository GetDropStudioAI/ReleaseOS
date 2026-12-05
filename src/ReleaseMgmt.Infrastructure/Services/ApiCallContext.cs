using System.Text.Json;
using System.Text.Json.Nodes;

namespace ReleaseMgmt.Infrastructure.Services;

/// <summary>
/// REOS-162: the API token a request came in with, carried on the request's flow the way <see cref="ReleaseMgmt.Domain.Common.WorkspaceScope"/> carries the workspace.
/// A service write made under it keeps the person the token acts as in <c>ActorUserId</c> (the audit actor, and the user the foreign keys need) and names the token in the
/// row's <c>AfterJson</c> as <c>_via</c>, so a reader can tell a person's own click from their token's call. Rows that triggers write carry only the person (no service code runs there).
/// </summary>
public static class ApiCallContext
{
    public sealed record Token(string Id, string Name, string OwnerUserId);

    private static readonly AsyncLocal<Token?> Ambient = new();
    public static Token? Current => Ambient.Value;

    /// <summary>Synchronous on purpose, like <c>WorkspaceScope.Enter</c>: the value then flows to everything the caller awaits afterwards.</summary>
    public static IDisposable Enter(string tokenId, string tokenName, string ownerUserId)
    {
        var previous = Ambient.Value;
        Ambient.Value = new Token(tokenId, tokenName, ownerUserId);
        return new Exit(previous);
    }

    private sealed class Exit(Token? previous) : IDisposable
    {
        private bool _done;
        public void Dispose() { if (_done) return; _done = true; Ambient.Value = previous; }
    }

    /// <summary>REOS-173: the Slack person a call was made for. An Approve or Reject button runs the same domain service as the web app as the ReleaseOS person the Slack user maps to; the audit row names the Slack identity too.</summary>
    public sealed record SlackIdentity(string ConnectionId, string TeamId, string SlackUserId, string Action);

    private static readonly AsyncLocal<SlackIdentity?> AmbientSlack = new();
    public static SlackIdentity? CurrentSlack => AmbientSlack.Value;

    /// <summary>Synchronous on purpose (see <see cref="Enter"/>).</summary>
    public static IDisposable EnterSlack(string connectionId, string teamId, string slackUserId, string action)
    {
        var previous = AmbientSlack.Value;
        AmbientSlack.Value = new SlackIdentity(connectionId, teamId, slackUserId, action);
        return new ExitSlack(previous);
    }

    private sealed class ExitSlack(SlackIdentity? previous) : IDisposable
    {
        private bool _done;
        public void Dispose() { if (_done) return; _done = true; AmbientSlack.Value = previous; }
    }

    /// <summary>The audit row's after-image with the token and the Slack identity that made the call added; unchanged outside both.</summary>
    public static string? WithVia(string? afterJson)
    {
        var t = Current; var sl = CurrentSlack;
        if (t is null && sl is null) return afterJson;
        var via = new JsonObject();
        if (t is not null) { via["apiTokenId"] = t.Id; via["apiToken"] = t.Name; }
        if (sl is not null) via["slack"] = new JsonObject { ["connectionId"] = sl.ConnectionId, ["teamId"] = sl.TeamId, ["slackUserId"] = sl.SlackUserId, ["action"] = sl.Action };
        JsonNode? node = afterJson is null ? null : JsonNode.Parse(afterJson);
        var obj = node as JsonObject ?? (node is null ? new JsonObject() : new JsonObject { ["value"] = node });
        obj["_via"] = via;
        return obj.ToJsonString(new JsonSerializerOptions());
    }
}
