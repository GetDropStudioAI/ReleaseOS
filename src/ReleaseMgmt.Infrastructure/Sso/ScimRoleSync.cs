using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Services;

namespace ReleaseMgmt.Infrastructure.Sso;

/// <summary>
/// Keeps a provisioned person's access in step with what the identity provider said, and nothing more (REOS-200). A person is active only when the provider says they are active AND one of their groups is listed in
/// <c>TenantGroupRoleMappings</c>: no mapped group, no role, no access. Their role is the mapped one (<see cref="TenantRoles"/>), held as a membership of the tenant's sign-in workspace. Every change bumps Version and writes one
/// audit row in the caller's transaction (CLAUDE.md rule 3; the actor is null, the identity provider). People whose access ended are returned so the caller closes their sessions after the commit.
/// </summary>
public static class ScimRoleSync
{
    public static JsonSerializerOptions Json { get; } = new() { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    public static async Task<List<string>> RecomputeAsync(ReleaseDbContext db, string tenantId, string workspaceId, IEnumerable<string> userIds, DateTime now, string reason, CancellationToken ct)
    {
        var ended = new List<string>();
        var ids = userIds.Distinct().ToList();
        if (ids.Count == 0) return ended;
        var map = await TenantRoles.MapAsync(db, tenantId, ct);
        var scim = await db.Set<ScimUsers>().Where(s => s.TenantId == tenantId && ids.Contains(s.UserId)).ToListAsync(ct);
        foreach (var su in scim)
        {
            var user = await db.Set<Users>().SingleAsync(u => u.Id == su.UserId, ct);
            var keys = await (from m in db.Set<ScimGroupMembers>() join g in db.Set<ScimGroups>() on m.GroupId equals g.Id where m.UserId == su.UserId && g.TenantId == tenantId select new { g.DisplayName, g.ExternalId }).ToListAsync(ct);
            var role = TenantRoles.Resolve(keys.SelectMany(k => k.ExternalId is null ? [k.DisplayName] : new[] { k.DisplayName, k.ExternalId }), map);
            var active = su.Active && role is not null;
            var before = new Dictionary<string, object?>(); var after = new Dictionary<string, object?>();
            if (role is not null && user.Role != role) { before["Role"] = user.Role; after["Role"] = role; user.Role = role; }
            if (user.IsActive != active) { before["IsActive"] = user.IsActive; after["IsActive"] = active; user.IsActive = active; if (!active) ended.Add(user.Id); }
            if (role is not null) await EnsureMembershipAsync(db, user, workspaceId, role, now, ct);
            if (after.Count == 0) continue;
            user.Version++;
            Audit(db, workspaceId, "User", user.Id, "ScimAccessChanged", before, after, now, reason);
        }
        return ended;
    }

    /// <summary>The person's membership of the sign-in workspace, with the role (created or updated; never removed: an inactive person cannot use it).</summary>
    public static async Task EnsureMembershipAsync(ReleaseDbContext db, Users user, string workspaceId, string role, DateTime now, CancellationToken ct)
    {
        var m = await db.Set<WorkspaceMembers>().IgnoreQueryFilters().SingleOrDefaultAsync(x => x.WorkspaceId == workspaceId && x.UserId == user.Id, ct);
        if (m is null) WorkspaceService.Join(db, user, workspaceId, role, now);
        else if (m.Role != role) { m.Role = role; m.Version++; }
    }

    public static AuditEvents Audit(ReleaseDbContext db, string workspaceId, string entityType, string entityId, string action, object? before, object? after, DateTime now, string? reason = null, string? actor = null) =>
        db.Set<AuditEvents>().Add(new AuditEvents
        {
            OccurredAt = now, ActorUserId = actor, EntityType = entityType, EntityId = entityId, Action = action, WorkspaceId = workspaceId,
            BeforeJson = before is null ? null : JsonSerializer.Serialize(before, Json),
            AfterJson = JsonSerializer.Serialize(reason is null ? after : new { change = after, via = reason }, Json),
        }).Entity;
}
