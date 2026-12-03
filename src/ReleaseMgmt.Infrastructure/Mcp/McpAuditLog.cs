using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using ReleaseMgmt.Domain.Ai;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Persistence;

namespace ReleaseMgmt.Infrastructure.Mcp;

/// <summary>One audited MCP request: who (token and the person it acts as), what (method, tool, arguments), and how it ended.</summary>
public sealed record McpAuditEntry(string WorkspaceId, string UserId, string TokenId, string TokenName, string Method, string? Tool, string? Arguments, string Outcome, int Records, bool Truncated);

/// <summary>
/// REOS-190: every MCP request is one <c>AuditEvents</c> row (entity <c>McpCall</c>, action = the JSON-RPC method), written with the service clock before the answer is sent: if the row cannot be written the
/// request fails and nothing is returned (an unaudited read is not allowed). Arguments are redacted and clipped; answers are never stored. No schema change: <c>AuditEvents</c> takes any entity and action.
/// </summary>
public sealed class McpAuditLog(IDbContextFactory<ReleaseDbContext> dbf, TimeProvider time)
{
    public const string Entity = "McpCall";
    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    public async Task RecordAsync(McpAuditEntry e, CancellationToken ct)
    {
        var t = time.GetUtcNow().UtcDateTime;
        var now = new DateTime(t.Ticks - t.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);
        var args = e.Arguments is null ? null : AiRedactor.Redact(e.Arguments.Length > 500 ? e.Arguments[..500] : e.Arguments, out _);
        using var hostWide = WorkspaceScope.HostWide();
        await using var db = await dbf.CreateDbContextAsync(ct);
        db.Set<AuditEvents>().Add(new AuditEvents
        {
            OccurredAt = now, ActorUserId = e.UserId, EntityType = Entity, EntityId = e.TokenId, Action = e.Method.Length > 60 ? e.Method[..60] : e.Method, WorkspaceId = e.WorkspaceId,
            AfterJson = JsonSerializer.Serialize(new { apiToken = e.TokenName, tool = e.Tool, arguments = args, outcome = e.Outcome, records = e.Records, truncated = e.Truncated }, Json),
        });
        await db.SaveChangesAsync(ct);
        AuditSealSignal.Notify();
    }
}
