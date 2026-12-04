using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using ReleaseMgmt.Domain.Secrets;

namespace ReleaseMgmt.Infrastructure.Secrets;

/// <summary>
/// The default KMS (and what the tests use). A tenant's KEK is 32 random bytes per version, kept in <c>{Directory}/{tenant}/v{n}.kek</c> and protected by the ASP.NET Data Protection key ring
/// with one purpose per tenant and version (<c>ReleaseMgmt.TenantKek.v1:{tenant}:{kekVersion}</c>): without the ring the files are unreadable, and a KEK file moved to another tenant's folder
/// does not unprotect. Destroying a KEK overwrites and deletes its files and leaves a marker, so crypto-shredding is real even though the ring survives (Q-202i).
/// The wrapped data key is <c>0x01 | kekVersion (4 bytes) | nonce | ct | tag</c> (AES-256-GCM, AAD = the tenant), so the bytes carry the version that made them.
/// </summary>
public sealed class LocalKmsProvider(IDataProtectionProvider ring, SecretOptions options) : IKmsProvider
{
    public const string PurposeBase = "ReleaseMgmt.TenantKek.v1";
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> Locks = new();

    public string Kind => KmsKinds.Local;

    private static string RefFor(string tenantId) => "local:" + tenantId;

    private string Folder(string tenantId)
    {
        if (!SecretOptions.IsSafeId(tenantId)) throw new KmsException(KmsErrorKind.Denied, "The tenant id cannot name a key folder");
        return Path.Combine(options.LocalDirectory, tenantId);
    }

    private static string Tenant(string keyRef) => keyRef.StartsWith("local:", StringComparison.Ordinal) ? keyRef[6..] : throw new KmsException(KmsErrorKind.Denied, "That key reference is not a local key");

    private string KekPath(string tenantId, int version) => Path.Combine(Folder(tenantId), $"v{version}.kek");
    private string Marker(string tenantId) => Path.Combine(Folder(tenantId), "destroyed");
    private IDataProtector Protector(string tenantId, int version) => ring.CreateProtector($"{PurposeBase}:{tenantId}:{version}");

    private static SemaphoreSlim LockFor(string tenantId) => Locks.GetOrAdd(tenantId, _ => new SemaphoreSlim(1, 1));

    private int LatestVersion(string tenantId)
    {
        var dir = Folder(tenantId);
        if (!Directory.Exists(dir)) return 0;
        return Directory.EnumerateFiles(dir, "v*.kek").Select(f => int.TryParse(Path.GetFileNameWithoutExtension(f)[1..], out var v) ? v : 0).DefaultIfEmpty(0).Max();
    }

    public async Task<KmsKey> CreateKekAsync(string tenantId, CancellationToken ct = default)
    {
        await LockFor(tenantId).WaitAsync(ct);
        try
        {
            if (File.Exists(Marker(tenantId))) throw new KmsException(KmsErrorKind.KeyDestroyed, $"The key of tenant '{tenantId}' was destroyed");
            var v = LatestVersion(tenantId);
            if (v == 0) { WriteKek(tenantId, 1); v = 1; }
            return new KmsKey(RefFor(tenantId), v);
        }
        finally { LockFor(tenantId).Release(); }
    }

    private void WriteKek(string tenantId, int version)
    {
        Directory.CreateDirectory(Folder(tenantId));
        var path = KekPath(tenantId, version);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, Protector(tenantId, version).Protect(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Move(tmp, path, overwrite: false);
    }

    private byte[] ReadKek(string tenantId, int version)
    {
        if (File.Exists(Marker(tenantId))) throw new KmsException(KmsErrorKind.KeyDestroyed, $"The key of tenant '{tenantId}' was destroyed");
        var path = KekPath(tenantId, version);
        if (!File.Exists(path)) throw new KmsException(KmsErrorKind.Unavailable, $"the local key file for tenant '{tenantId}' version {version} is missing; restore the secrets directory together with the key ring");
        try { return Convert.FromBase64String(Protector(tenantId, version).Unprotect(File.ReadAllText(path))); }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            throw new KmsException(KmsErrorKind.Unavailable, "the local key cannot be read because the Data Protection key ring changed", ex);
        }
    }

    public async Task<KmsWrapped> WrapAsync(string keyRef, ReadOnlyMemory<byte> dek, KmsContext context, CancellationToken ct = default)
    {
        var tenant = Tenant(keyRef);
        if (tenant != context.TenantId) throw new KmsException(KmsErrorKind.Denied, "The encryption context names another tenant than the key");
        await LockFor(tenant).WaitAsync(ct);
        try
        {
            var v = LatestVersion(tenant);
            if (v == 0) throw new KmsException(KmsErrorKind.Unavailable, $"Tenant '{tenant}' has no local key");
            var kek = ReadKek(tenant, v);
            var nonce = RandomNumberGenerator.GetBytes(12);
            var ct_ = new byte[dek.Length]; var tag = new byte[16];
            using (var gcm = new AesGcm(kek, 16)) gcm.Encrypt(nonce, dek.Span, ct_, tag, Encoding.UTF8.GetBytes(tenant));
            var blob = new byte[1 + 4 + 12 + ct_.Length + 16];
            blob[0] = 1; System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(blob.AsSpan(1), v);
            nonce.CopyTo(blob, 5); ct_.CopyTo(blob, 17); tag.CopyTo(blob, 17 + ct_.Length);
            return new KmsWrapped(blob, keyRef, v);
        }
        finally { LockFor(tenant).Release(); }
    }

    public Task<byte[]> UnwrapAsync(string keyRef, ReadOnlyMemory<byte> wrapped, KmsContext context, CancellationToken ct = default)
    {
        var tenant = Tenant(keyRef);
        if (tenant != context.TenantId) throw new KmsException(KmsErrorKind.Denied, "The encryption context names another tenant than the key");
        var b = wrapped.Span;
        if (b.Length < 1 + 4 + 12 + 16 || b[0] != 1) throw new KmsException(KmsErrorKind.Denied, "The wrapped key is not a local wrapped key");
        var v = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(b[1..]);
        var kek = ReadKek(tenant, v);
        var pt = new byte[b.Length - 33];
        try { using var gcm = new AesGcm(kek, 16); gcm.Decrypt(b.Slice(5, 12), b.Slice(17, pt.Length), b[^16..], pt, Encoding.UTF8.GetBytes(tenant)); }
        catch (CryptographicException ex) { throw new KmsException(KmsErrorKind.Denied, "The wrapped key does not unwrap under this tenant's key", ex); }
        return Task.FromResult(pt);
    }

    public async Task<int> RotateKekAsync(string keyRef, CancellationToken ct = default)
    {
        var tenant = Tenant(keyRef);
        await LockFor(tenant).WaitAsync(ct);
        try
        {
            if (File.Exists(Marker(tenant))) throw new KmsException(KmsErrorKind.KeyDestroyed, $"The key of tenant '{tenant}' was destroyed");
            var next = LatestVersion(tenant) + 1;
            WriteKek(tenant, next);
            return next;
        }
        finally { LockFor(tenant).Release(); }
    }

    public async Task DestroyKekAsync(string keyRef, CancellationToken ct = default)
    {
        var tenant = Tenant(keyRef);
        await LockFor(tenant).WaitAsync(ct);
        try
        {
            Directory.CreateDirectory(Folder(tenant));
            File.WriteAllText(Marker(tenant), "destroyed");   // first: from now on nothing unwraps, even if a delete below fails
            foreach (var f in Directory.EnumerateFiles(Folder(tenant), "*.kek"))
            {
                var len = (int)new FileInfo(f).Length;
                File.WriteAllBytes(f, RandomNumberGenerator.GetBytes(Math.Max(len, 16)));   // best-effort overwrite; the files are ring-protected random keys anyway
                File.Delete(f);
            }
        }
        finally { LockFor(tenant).Release(); }
    }
}
