using Microsoft.EntityFrameworkCore;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Domain.Secrets;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Services;

namespace ReleaseMgmt.Infrastructure.Secrets;

/// <summary>The tenant a key screen is about. Never a key.</summary>
public sealed record TenantSecretsTenant(string Id, string Slug, string Name, string Status);

/// <summary>What the key screen shows: the tenant, the provider in use and its key rows (no wrapped key, see <see cref="TenantKeyInfo"/>).</summary>
public sealed record TenantSecretsStatus(TenantSecretsTenant Tenant, string Provider, IReadOnlyList<TenantKeyInfo> Keys, DateTime AsOf);

/// <summary>One line of the access log: names, never a value.</summary>
public sealed record SecretAccessEntry(string Id, string SecretName, string Operation, string Outcome, string? ActorUserId, string? ActorName, DateTime OccurredAt);

public sealed record SweepSummary(string TenantId, int Reencrypted);

/// <summary>
/// REOS-202 step 3: what the operator screen and its API need beyond <see cref="ITenantKeyService"/>: the key status, the recent access log and the data-key sweep. The sweep rewrites secret files
/// (no database row changes), so this service gives it the audit row and the log row the key service gives the other operations (CLAUDE.md rule 3), in one transaction, actor and time stamped from the injected clock.
/// The tenant is always an argument the caller took from the signed-in session; a call inside another tenant's scope is refused like the key service does.
/// </summary>
public sealed class TenantSecretsAdminService(IDbContextFactory<ReleaseDbContext> dbf, TimeProvider time, ITenantKeyService keys, SecretMigrator migrator, SecretOptions options, SecretAccessRecorder recorder)
    : ServiceBase(dbf, time)
{
    public const int MaxLog = 200, DefaultLog = 50;

    public async Task<ServiceResult<TenantSecretsStatus>> GetStatusAsync(string tenantId, CancellationToken ct = default)
    {
        var list = await keys.ListKeysAsync(tenantId, ct);   // refuses a foreign tenant
        using var _ = SecretScope.ForTenant(tenantId);
        await using var db = await OpenAsync(ct);
        var t = await db.Set<Tenants>().AsNoTracking().Where(x => x.Id == tenantId).Select(x => new TenantSecretsTenant(x.Id, x.Slug, x.Name, x.Status)).SingleOrDefaultAsync(ct);
        return t is null ? ServiceResult<TenantSecretsStatus>.NotFound("Tenant") : ServiceResult<TenantSecretsStatus>.Ok(new(t, options.Provider, list, Now));
    }

    public async Task<IReadOnlyList<SecretAccessEntry>> ListAccessAsync(string tenantId, int limit, CancellationToken ct = default)
    {
        if (SecretScope.Foreign(tenantId) is { } ambient)
        {
            await recorder.RecordAsync(ambient, null, "access-log", SecretOperations.Read, SecretOutcomes.Denied, ct: ct);
            throw new SecretTenantMismatchException("The access log of another tenant cannot be read from here");
        }
        limit = Math.Clamp(limit, 1, MaxLog);
        using var _ = SecretScope.ForTenant(tenantId);
        await using var db = await OpenAsync(ct);
        var rows = await db.Set<SecretAccessLog>().AsNoTracking().Where(l => l.TenantId == tenantId).OrderByDescending(l => l.OccurredAt).ThenByDescending(l => l.Id).Take(limit).ToListAsync(ct);
        var ids = rows.Where(r => r.ActorUserId != null).Select(r => r.ActorUserId!).Distinct().ToList();
        var names = ids.Count == 0 ? [] : await db.Set<Users>().IgnoreQueryFilters().AsNoTracking().Where(u => ids.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.DisplayName, ct);
        return [.. rows.Select(r => new SecretAccessEntry(r.Id, r.SecretName, r.Operation, r.Outcome, r.ActorUserId, r.ActorUserId is { } a && names.TryGetValue(a, out var n) ? n : null, r.OccurredAt))];
    }

    /// <summary>Re-encrypts the tenant's secret files that still sit under an older data key (after a rotation). One audit row and one log row record who ran it and how many files moved.</summary>
    public async Task<ServiceResult<SweepSummary>> SweepAsync(string tenantId, Actor actor, CancellationToken ct = default)
    {
        if (SecretScope.Foreign(tenantId) is { } ambient)
        {
            await recorder.RecordAsync(ambient, null, "tenant-secrets", SecretOperations.Rotate, SecretOutcomes.Denied, actor.UserId, ct);
            throw new SecretTenantMismatchException("The secrets of another tenant cannot be re-encrypted from here");
        }
        var moved = await migrator.ReencryptAsync(tenantId, ct);
        var ws = SecretAccessRecorder.WorkspaceFor(tenantId);
        using var _ = SecretScope.ForTenant(tenantId);
        return await RunAsync<SweepSummary>(async db =>
        {
            Audit(db, actor, null, "TenantKeys", tenantId, "Swept", after: new { tenantId, reencrypted = moved }).WorkspaceId = null;
            recorder.Add(db, tenantId, null, "tenant-secrets", SecretOperations.Rotate, SecretOutcomes.Ok, actor.UserId, ws);
            await db.SaveChangesAsync(ct);
            return ServiceResult<SweepSummary>.Ok(new SweepSummary(tenantId, moved));
        }, ct);
    }
}
