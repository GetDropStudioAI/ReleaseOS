using Microsoft.EntityFrameworkCore;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Entities;

namespace ReleaseMgmt.Infrastructure.Persistence;

/// <summary>
/// REOS-229: the few questions that are about <b>all</b> tenants on purpose, because the thing asked about is unique across the whole server (Q-199b: <c>Users.Email</c>, the identity-provider identity). On Postgres the application role cannot
/// see another tenant's rows, so each runs as the host role and returns a yes or no, never a row: the caller says "taken" and not by whom.
/// </summary>
public static class CrossTenantLookup
{
    /// <summary>True when an account other than <paramref name="exceptUserId"/> and outside <paramref name="exceptTenant"/> already has this email address (case-insensitive, as the column is).</summary>
    public static async Task<bool> EmailTakenAsync(IDbContextFactory<ReleaseDbContext> dbf, string email, string? exceptUserId = null, string? exceptTenant = null, CancellationToken ct = default)
    {
        using var _ = TenantScope.HostWide();
        using var __ = WorkspaceScope.HostWide();
        await using var db = await dbf.CreateDbContextAsync(ct);
        return await db.Set<Users>().IgnoreQueryFilters().AsNoTracking()
            .AnyAsync(u => u.Email == email && (exceptUserId == null || u.Id != exceptUserId) && (exceptTenant == null || u.TenantId != exceptTenant), ct);
    }
}
