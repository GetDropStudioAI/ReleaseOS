using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Domain.Secrets;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Services;

namespace ReleaseMgmt.Infrastructure.Secrets;

/// <summary>
/// Tenant data-key lifecycle (REOS-202, docs/TENANT_SECRETS_DESIGN.md). Every write stamps <c>Version</c> and <c>LastChanged*</c>, writes its <c>AuditEvents</c> row and <c>SecretAccessLog</c> row in the
/// same transaction (CLAUDE.md rule 3), and takes its time from the injected <see cref="TimeProvider"/>. The KMS is called before the transaction, never inside it: a SQLite write lock is not held over a
/// network call. Nothing here returns, logs or audits a wrapped or plain key. A call made inside another tenant's scope is refused (<see cref="SecretTenantMismatchException"/>).
/// </summary>
public sealed class TenantKeyService(IDbContextFactory<ReleaseDbContext> dbf, TimeProvider time, IKmsProvider kms, SecretOptions options, SecretAccessRecorder recorder, ILogger<TenantKeyService> log)
    : ServiceBase(dbf, time), ITenantKeyService, ITenantDataKeys
{
    private const string KeyName = "tenant-key";
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Locks = new();
    private readonly ConcurrentDictionary<string, (DataKey Key, DateTime Expires)> _cache = new();

    private static SemaphoreSlim LockFor(string tenantId) => Locks.GetOrAdd(tenantId, _ => new SemaphoreSlim(1, 1));

    private static TenantKeyInfo Info(TenantKeys k) => new(k.Id, k.TenantId, k.KeyVersion, k.ProviderKind, k.KmsKeyRef, k.KekVersion, k.Status, k.CreatedAt, k.RewrappedAt, k.RetiredAt, k.DestroyedAt, k.DestroyReason, k.Version);

    private async Task RefuseForeignAsync(string tenantId, string operation, CancellationToken ct)
    {
        if (SecretScope.Foreign(tenantId) is not { } ambient) return;
        await recorder.RecordAsync(ambient, null, KeyName, operation, SecretOutcomes.Denied, ct: ct);
        throw new SecretTenantMismatchException("The tenant keys of another tenant cannot be used from here");
    }

    private void Forget(string tenantId) { foreach (var k in _cache.Keys.Where(k => k.StartsWith(tenantId + ":", StringComparison.Ordinal))) _cache.TryRemove(k, out _); }

    // ---- reading -----------------------------------------------------------------------------------------------------------------

    public async Task<IReadOnlyList<TenantKeyInfo>> ListKeysAsync(string tenantId, CancellationToken ct = default)
    {
        await RefuseForeignAsync(tenantId, SecretOperations.Read, ct);
        using var _ = SecretScope.ForTenant(tenantId);
        await using var db = await OpenAsync(ct);
        return (await db.Set<TenantKeys>().AsNoTracking().Where(k => k.TenantId == tenantId).OrderBy(k => k.KeyVersion).ToListAsync(ct)).Select(Info).ToList();
    }

    public async Task<DataKey> GetActiveAsync(string tenantId, CancellationToken ct = default)
    {
        var info = await EnsureKeyAsync(tenantId, null, ct);
        return await GetAsync(tenantId, info.KeyVersion, ct);
    }

    public async Task<DataKey> GetAsync(string tenantId, int keyVersion, CancellationToken ct = default)
    {
        await RefuseForeignAsync(tenantId, SecretOperations.Read, ct);
        var cacheKey = $"{tenantId}:{keyVersion}";
        if (options.DekCacheTtl > TimeSpan.Zero && _cache.TryGetValue(cacheKey, out var hit) && hit.Expires > Now) return hit.Key;
        TenantKeys? row;
        using (SecretScope.ForTenant(tenantId))
        {
            await using var db = await OpenAsync(ct);
            row = await db.Set<TenantKeys>().AsNoTracking().SingleOrDefaultAsync(k => k.TenantId == tenantId && k.KeyVersion == keyVersion, ct);
        }
        if (row is null) throw new SecretTenantMismatchException($"Tenant '{tenantId}' has no data key version {keyVersion}; the secret does not belong here");
        if (row.Status == "Destroyed") throw new TenantKeyDestroyedException(tenantId);
        if (row.ProviderKind != kms.Kind) throw new SecretUnreadableException(SecretUnreadableReason.KeyRingChanged, $"The tenant key was wrapped by the {row.ProviderKind} KMS but Secrets:Kms:Provider is {kms.Kind}");
        byte[] material;
        try { material = await kms.UnwrapAsync(row.KmsKeyRef, Convert.FromBase64String(row.WrappedDataKey), new KmsContext(tenantId), ct); }
        catch (KmsException ex) { throw ex.Kind switch
        {
            KmsErrorKind.KeyDestroyed => new TenantKeyDestroyedException(tenantId),
            KmsErrorKind.Denied => new SecretTenantMismatchException("The KMS refused to unwrap the tenant key for this tenant"),
            _ => new SecretUnreadableException(SecretUnreadableReason.KeyRingChanged, ex.Message, ex),
        }; }
        var key = new DataKey(row.Id, row.KeyVersion, material);
        if (options.DekCacheTtl > TimeSpan.Zero) _cache[cacheKey] = (key, Now + options.DekCacheTtl);
        return key;
    }

    // ---- creating and rotating the data key ---------------------------------------------------------------------------------------

    public async Task<TenantKeyInfo> EnsureKeyAsync(string tenantId, Actor? actor = null, CancellationToken ct = default)
    {
        await RefuseForeignAsync(tenantId, SecretOperations.Write, ct);
        var ws = SecretAccessRecorder.WorkspaceFor(tenantId);
        using var _ = SecretScope.ForTenant(tenantId);
        var gate = LockFor(tenantId);
        await gate.WaitAsync(ct);
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                await using (var db = await OpenAsync(ct))
                {
                    var rows = await db.Set<TenantKeys>().AsNoTracking().Where(k => k.TenantId == tenantId).ToListAsync(ct);
                    if (rows.FirstOrDefault(k => k.Status == "Active") is { } active) return Info(active);
                    if (rows.Any(k => k.Status == "Destroyed")) throw new TenantKeyDestroyedException(tenantId);
                    if (!await db.Set<Tenants>().AnyAsync(t => t.Id == tenantId, ct)) throw new InvalidOperationException($"Tenant '{tenantId}' does not exist; it has no secrets to protect");
                }
                try { return await CreateKeyAsync(tenantId, 1, actor, ws, null, ct); }
                catch (DbUpdateException) when (attempt < 2) { /* another process created the first key between the check and the insert: read it */ }
            }
        }
        finally { gate.Release(); }
    }

    private async Task<TenantKeyInfo> CreateKeyAsync(string tenantId, int version, Actor? actor, string? workspaceId, string? retireKeyId, CancellationToken ct)
    {
        KmsWrapped wrapped;
        var dek = RandomNumberGenerator.GetBytes(32);
        try
        {
            var kek = await kms.CreateKekAsync(tenantId, ct);
            wrapped = await kms.WrapAsync(kek.KeyRef, dek, new KmsContext(tenantId), ct);
        }
        catch (KmsException ex) when (ex.Kind == KmsErrorKind.KeyDestroyed) { throw new TenantKeyDestroyedException(tenantId); }
        catch (KmsException ex) { throw new SecretUnreadableException(SecretUnreadableReason.KeyRingChanged, ex.Message, ex); }
        finally { CryptographicOperations.ZeroMemory(dek); }

        var result = await RunAsync<TenantKeyInfo>(async db =>
        {
            var now = Now;
            if (retireKeyId is not null)
            {
                var old = await db.Set<TenantKeys>().SingleAsync(k => k.Id == retireKeyId, ct);
                old.Status = "Retired"; old.RetiredAt = now; old.LastChangedByUserId = actor?.UserId; old.LastChangedAt = now; old.Version++;
                Audit(db, actor, null, "TenantKey", old.Id, "Retired", after: new { old.TenantId, old.KeyVersion, old.Status }).WorkspaceId = null;
                await db.SaveChangesAsync(ct);   // first: the one-Active-key index must see the old key retired before the new one is inserted
            }
            var key = new TenantKeys
            {
                TenantId = tenantId, KeyVersion = version, ProviderKind = kms.Kind, KmsKeyRef = wrapped.KeyRef, KekVersion = wrapped.KekVersion, WrappedDataKey = Convert.ToBase64String(wrapped.Wrapped),
                Status = "Active", CreatedAt = now, CreatedByUserId = actor?.UserId, LastChangedByUserId = actor?.UserId, LastChangedAt = now, Version = 1,
            };
            db.Set<TenantKeys>().Add(key);
            Audit(db, actor, null, "TenantKey", key.Id, retireKeyId is null ? "Created" : "Rotated", after: new { key.TenantId, key.KeyVersion, key.ProviderKind, key.KmsKeyRef, key.KekVersion, key.Status }).WorkspaceId = null;
            recorder.Add(db, tenantId, key.Id, KeyName, retireKeyId is null ? SecretOperations.Write : SecretOperations.Rotate, SecretOutcomes.Ok, actor?.UserId, workspaceId);
            await db.SaveChangesAsync(ct);
            return ServiceResult<TenantKeyInfo>.Ok(Info(key));
        }, ct);
        if (!result.IsOk) throw new InvalidOperationException("The tenant key could not be written: " + (result.Failures.Count > 0 ? result.Failures[0].Message : "refused"));
        return result.Value!;
    }

    public async Task<ServiceResult<TenantKeyInfo>> RotateDataKeyAsync(string tenantId, Actor? actor = null, int? ifMatch = null, CancellationToken ct = default)
    {
        await RefuseForeignAsync(tenantId, SecretOperations.Rotate, ct);
        var ws = SecretAccessRecorder.WorkspaceFor(tenantId);
        using var _ = SecretScope.ForTenant(tenantId);
        await EnsureKeyAsync(tenantId, actor, ct);   // a tenant with no key gets its first one; "rotate" then adds the next
        var gate = LockFor(tenantId);
        await gate.WaitAsync(ct);
        try
        {
            TenantKeys active; int maxVersion;
            await using (var db = await OpenAsync(ct))
            {
                var rows = await db.Set<TenantKeys>().AsNoTracking().Where(k => k.TenantId == tenantId).ToListAsync(ct);
                active = rows.FirstOrDefault(k => k.Status == "Active") ?? throw new TenantKeyDestroyedException(tenantId);
                maxVersion = rows.Max(k => k.KeyVersion);
            }
            if (VersionMismatch(ifMatch, active.Version)) return ServiceResult<TenantKeyInfo>.Conflict(Info(active));
            try { return ServiceResult<TenantKeyInfo>.Ok(await CreateKeyAsync(tenantId, maxVersion + 1, actor, ws, active.Id, ct)); }
            catch (DbUpdateException)
            {
                await using var db = await OpenAsync(ct);   // lost a race with another process: it holds the truth now
                var now = await db.Set<TenantKeys>().AsNoTracking().SingleAsync(k => k.TenantId == tenantId && k.Status == "Active", ct);
                return ServiceResult<TenantKeyInfo>.Conflict(Info(now));
            }
            catch (SecretUnreadableException ex)
            {
                await recorder.RecordAsync(tenantId, active.Id, KeyName, SecretOperations.Rotate, SecretOutcomes.Failed, actor?.UserId, ct);
                await recorder.AlertAsync(tenantId, "rotate", $"The data key of tenant {tenantId} could not be rotated: {ex.Message}", ct);
                return ServiceResult<TenantKeyInfo>.Fail(new GuardFailure(SecretGuards.KmsFailed, ex.Message));
            }
        }
        finally { gate.Release(); }
    }

    // ---- KEK rotation: rewrap -----------------------------------------------------------------------------------------------------

    public async Task<ServiceResult<RewrapSummary>> RewrapAsync(string tenantId, Actor? actor = null, CancellationToken ct = default)
    {
        await RefuseForeignAsync(tenantId, SecretOperations.Rewrap, ct);
        var ws = SecretAccessRecorder.WorkspaceFor(tenantId);
        using var _ = SecretScope.ForTenant(tenantId);
        var gate = LockFor(tenantId);
        await gate.WaitAsync(ct);
        try
        {
            List<TenantKeys> rows;
            await using (var db = await OpenAsync(ct))
                rows = await db.Set<TenantKeys>().AsNoTracking().Where(k => k.TenantId == tenantId).OrderBy(k => k.KeyVersion).ToListAsync(ct);
            var live = rows.Where(k => k.Status != "Destroyed").ToList();
            if (live.Count == 0) return rows.Count > 0 ? ServiceResult<RewrapSummary>.Fail(new GuardFailure(SecretGuards.TenantKeyDestroyed, "The tenant's keys were destroyed")) : ServiceResult<RewrapSummary>.Ok(new RewrapSummary(1, 0, 0));
            var plan = new List<(TenantKeys Row, KmsWrapped Wrapped)>();
            var newVersion = 0;
            try
            {
                foreach (var g in live.GroupBy(k => k.KmsKeyRef))
                {
                    newVersion = Math.Max(newVersion, await kms.RotateKekAsync(g.Key, ct));   // old versions stay usable: readers are never blocked
                    foreach (var row in g)
                    {
                        var dek = await kms.UnwrapAsync(row.KmsKeyRef, Convert.FromBase64String(row.WrappedDataKey), new KmsContext(tenantId), ct);
                        try { plan.Add((row, await kms.WrapAsync(row.KmsKeyRef, dek, new KmsContext(tenantId), ct))); }
                        finally { CryptographicOperations.ZeroMemory(dek); }
                    }
                }
            }
            catch (KmsException ex)
            {
                await recorder.RecordAsync(tenantId, null, KeyName, SecretOperations.Rewrap, SecretOutcomes.Failed, actor?.UserId, ct);
                await recorder.AlertAsync(tenantId, "rewrap", $"The keys of tenant {tenantId} could not be re-wrapped: {ex.Message}", ct);
                log.LogError(ex, "Rewrap of tenant {Tenant} failed", tenantId);
                return ServiceResult<RewrapSummary>.Fail(new GuardFailure(SecretGuards.KmsFailed, ex.Message));
            }
            var result = await RunAsync<RewrapSummary>(async db =>
            {
                var now = Now;
                foreach (var (snap, wrapped) in plan)
                {
                    var row = await db.Set<TenantKeys>().SingleAsync(k => k.Id == snap.Id, ct);
                    if (row.Version != snap.Version || row.Status == "Destroyed") return ServiceResult<RewrapSummary>.Conflict(Info(row));   // moved while we worked (a shred, a retire): nothing is written
                    row.WrappedDataKey = Convert.ToBase64String(wrapped.Wrapped); row.KekVersion = Math.Max(newVersion, wrapped.KekVersion); row.RewrappedAt = now;
                    row.LastChangedByUserId = actor?.UserId; row.LastChangedAt = now; row.Version++;
                    Audit(db, actor, null, "TenantKey", row.Id, "Rewrapped", after: new { row.TenantId, row.KeyVersion, row.KekVersion, row.Status }).WorkspaceId = null;
                    recorder.Add(db, tenantId, row.Id, KeyName, SecretOperations.Rewrap, SecretOutcomes.Ok, actor?.UserId, ws);
                }
                await db.SaveChangesAsync(ct);
                return ServiceResult<RewrapSummary>.Ok(new RewrapSummary(1, plan.Count, newVersion));
            }, ct);
            return result;
        }
        finally { gate.Release(); }
    }

    public async Task<ServiceResult<RewrapSummary>> RewrapAllAsync(Actor? actor = null, CancellationToken ct = default)
    {
        if (TenantScope.Current is not null) throw new SecretTenantMismatchException("Re-wrapping every tenant's keys is host-wide work and cannot run inside a tenant");
        List<string> tenants;
        using (SecretScope.HostWide())
        {
            await using var db = await OpenAsync(ct);
            tenants = await db.Set<TenantKeys>().AsNoTracking().Where(k => k.Status != "Destroyed").Select(k => k.TenantId).Distinct().OrderBy(t => t).ToListAsync(ct);
        }
        int keys = 0, version = 0; var failed = new List<string>();
        foreach (var t in tenants)
        {
            var r = await RewrapAsync(t, actor, ct);
            if (r.IsOk) { keys += r.Value!.KeysRewrapped; version = Math.Max(version, r.Value.KekVersion); }
            else failed.Add(t);
        }
        return failed.Count == 0 ? ServiceResult<RewrapSummary>.Ok(new RewrapSummary(tenants.Count, keys, version))
            : ServiceResult<RewrapSummary>.Fail(new GuardFailure(SecretGuards.KmsFailed, $"{failed.Count} of {tenants.Count} tenants could not be re-wrapped (alerts were raised)", failed));
    }

    // ---- crypto-shredding ----------------------------------------------------------------------------------------------------------

    public async Task<ServiceResult<ShredResult>> ShredAsync(string tenantId, string confirmSlug, string reason, Actor actor, CancellationToken ct = default)
    {
        await RefuseForeignAsync(tenantId, SecretOperations.Shred, ct);
        var ws = SecretAccessRecorder.WorkspaceFor(tenantId);
        reason = (reason ?? "").Trim();
        if (actor is null) return ServiceResult<ShredResult>.Fail(new GuardFailure(SecretGuards.ActorRequired, "Shredding a tenant's keys needs a named person"));
        if (reason.Length is 0 or > 500) return ServiceResult<ShredResult>.Fail(new GuardFailure(SecretGuards.ReasonRequired, "A reason of 1 to 500 characters is required"));
        using var _ = SecretScope.ForTenant(tenantId);
        var gate = LockFor(tenantId);
        await gate.WaitAsync(ct);
        try
        {
            Tenants? tenant; List<TenantKeys> live;
            await using (var db = await OpenAsync(ct))
            {
                tenant = await db.Set<Tenants>().AsNoTracking().SingleOrDefaultAsync(t => t.Id == tenantId, ct);
                live = await db.Set<TenantKeys>().AsNoTracking().Where(k => k.TenantId == tenantId && k.Status != "Destroyed").ToListAsync(ct);
            }
            if (tenant is null) return ServiceResult<ShredResult>.NotFound("Tenant");
            if (!string.Equals((confirmSlug ?? "").Trim(), tenant.Slug, StringComparison.OrdinalIgnoreCase))
            {
                await recorder.RecordAsync(tenantId, null, KeyName, SecretOperations.Shred, SecretOutcomes.Denied, actor.UserId, ct);
                return ServiceResult<ShredResult>.Fail(new GuardFailure(SecretGuards.SlugMismatch, "Type the tenant's slug exactly to confirm; nothing was destroyed"));
            }
            if (live.Count == 0) return ServiceResult<ShredResult>.Fail(new GuardFailure(SecretGuards.NothingToShred, "The tenant has no live keys (nothing to destroy, or already shredded)"));
            try
            {
                // The KEK goes first: a wrapped key left in a backup is then useless. If this fails nothing else has changed and the shred can be retried.
                foreach (var keyRef in live.Select(k => k.KmsKeyRef).Distinct()) await kms.DestroyKekAsync(keyRef, ct);
            }
            catch (KmsException ex)
            {
                await recorder.RecordAsync(tenantId, null, KeyName, SecretOperations.Shred, SecretOutcomes.Failed, actor.UserId, ct);
                await recorder.AlertAsync(tenantId, "shred", $"Shredding the keys of tenant {tenantId} failed at the KMS: {ex.Message}", ct);
                return ServiceResult<ShredResult>.Fail(new GuardFailure(SecretGuards.KmsFailed, ex.Message));
            }
            Forget(tenantId);
            return await RunAsync<ShredResult>(async db =>
            {
                var now = Now;
                var rows = await db.Set<TenantKeys>().Where(k => k.TenantId == tenantId && k.Status != "Destroyed").ToListAsync(ct);
                foreach (var k in rows)
                {
                    k.Status = "Destroyed"; k.WrappedDataKey = ""; k.DestroyedAt = now; k.DestroyedByUserId = actor.UserId; k.DestroyReason = reason; k.RetiredAt ??= now;
                    k.LastChangedByUserId = actor.UserId; k.LastChangedAt = now; k.Version++;
                }
                Audit(db, actor, null, "TenantKeys", tenantId, "Shredded", after: new { tenantId, versions = rows.Select(k => k.KeyVersion).ToArray(), reason }).WorkspaceId = null;
                recorder.Add(db, tenantId, rows.OrderByDescending(k => k.KeyVersion).First().Id, KeyName, SecretOperations.Shred, SecretOutcomes.Ok, actor.UserId, ws);
                await db.SaveChangesAsync(ct);
                return ServiceResult<ShredResult>.Ok(new ShredResult(tenantId, rows.Count, now));
            }, ct);
        }
        finally { gate.Release(); }
    }
}
