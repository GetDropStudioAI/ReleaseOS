using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Domain.Secrets;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Reminders;

namespace ReleaseMgmt.Infrastructure.Secrets;

/// <summary>Work for one tenant on a host-wide footing: no workspace (the audit and log rows are the tenant's, not a workspace's) and the tenant entered, so strict mode is satisfied and every row is stamped.</summary>
internal static class SecretScope
{
    public static IDisposable ForTenant(string tenantId) => new Both(WorkspaceScope.HostWide(), TenantScope.Enter(tenantId));
    public static IDisposable HostWide() => WorkspaceScope.HostWide();

    private sealed class Both(IDisposable outer, IDisposable inner) : IDisposable
    {
        public void Dispose() { inner.Dispose(); outer.Dispose(); }
    }

    /// <summary>The ambient tenant when it is not <paramref name="tenantId"/>: the request is inside another tenant, and must not touch this one.</summary>
    public static string? Foreign(string tenantId) => TenantScope.Current is { } t && t != tenantId ? t : null;
}

/// <summary>
/// Appends <c>SecretAccessLog</c> rows (names only, never a value or a wrapped key) and raises <c>SyncAlerts</c> for secret failures (CLAUDE.md rule 8). A failure to write the log row is logged,
/// alerted and does not replace the outcome of the operation that was being recorded (Q-202k); rows that belong to a service write are added inside its transaction by <see cref="Add"/>.
/// </summary>
public sealed class SecretAccessRecorder(IDbContextFactory<ReleaseDbContext> dbf, TimeProvider time, ILogger<SecretAccessRecorder> log, SyncAlertWriter? alerts = null)
{
    private DateTime Now { get { var t = time.GetUtcNow().UtcDateTime; return new DateTime(t.Ticks - t.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc); } }

    /// <summary>The workspace the work runs for, when it belongs to this tenant (the log's trigger refuses a workspace of another tenant).</summary>
    public static string? WorkspaceFor(string tenantId) => WorkspaceScope.Current is { } w && WorkspaceTenants.TryGet(w, out var t) && t == tenantId ? w : null;

    public SecretAccessLog Add(ReleaseDbContext db, string tenantId, string? keyId, string secretName, string operation, string outcome, string? actorUserId, string? workspaceId) =>
        db.Set<SecretAccessLog>().Add(new SecretAccessLog { TenantId = tenantId, KeyId = keyId, SecretName = secretName, Operation = operation, Outcome = outcome, ActorUserId = actorUserId, WorkspaceId = workspaceId, OccurredAt = Now }).Entity;

    public async Task RecordAsync(string tenantId, string? keyId, string secretName, string operation, string outcome, string? actorUserId = null, CancellationToken ct = default)
    {
        var ws = WorkspaceFor(tenantId);   // read before the scope below clears the workspace
        try
        {
            using var _ = SecretScope.ForTenant(tenantId);
            await using var db = await dbf.CreateDbContextAsync(ct);
            Add(db, tenantId, keyId, secretName, operation, outcome, actorUserId, ws);
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException or Npgsql.NpgsqlException)
        {
            log.LogError(ex, "The secret access log row for {Operation} of {Secret} ({Outcome}) could not be written", operation, secretName, outcome);
            await AlertAsync(tenantId, "access-log", $"The secret access log could not be written for {operation} of {secretName}: {ex.GetType().Name}", ct);
        }
    }

    /// <summary>A SyncAlerts row and the live push. Never throws: an alert that cannot be raised is logged.</summary>
    public async Task AlertAsync(string tenantId, string key, string message, CancellationToken ct = default)
    {
        if (alerts is null) { log.LogError("Secrets alert not raised (no alert writer): {Message}", message); return; }
        try
        {
            using var _ = SecretScope.ForTenant(tenantId);
            await alerts.RaiseAsync("SyncEngine", "IntegrityFailed", "secrets:" + key, message, null, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError(ex, "Secrets alert could not be raised: {Message}", message);
        }
    }
}

/// <summary>The tenant a secret is kept for (<see cref="ISecretTenantResolver"/>): the entered tenant, else the workspace's tenant (remembered; a workspace never changes tenant), else <c>default</c>.</summary>
public sealed class SecretTenantResolver(IDbContextFactory<ReleaseDbContext> dbf) : ISecretTenantResolver
{
    public async Task<string> ResolveAsync(CancellationToken ct = default)
    {
        if (TenantScope.Current is { } t) return t;
        if (WorkspaceScope.Current is not { } ws) return TenantIds.Default;
        if (WorkspaceTenants.TryGet(ws, out var known)) return known;
        await using var db = await dbf.CreateDbContextAsync(ct);
        var tenant = await db.Set<Workspaces>().IgnoreQueryFilters().AsNoTracking().Where(w => w.Id == ws).Select(w => w.TenantId).SingleOrDefaultAsync(ct);
        if (tenant is null) return TenantIds.Default;   // an unknown workspace id (a path that was never created) has no tenant of its own
        await WorkspaceTenants.LoadAsync(db, [ws], ct);
        return tenant;
    }
}
