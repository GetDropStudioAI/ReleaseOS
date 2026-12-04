using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Secrets;

namespace ReleaseMgmt.Infrastructure.Secrets;

/// <summary>
/// The one place a secret file is read, written, deleted or upgraded (REOS-202). A file holds an envelope (<c>REOSENV1.</c>...) or, before the upgrade, a Data Protection blob that the caller's
/// <c>legacyUnprotect</c> can still read. Writes are atomic (temp file, then move) and per-path serialised, so a store, the startup migration and a sweep never interleave on one file;
/// the file's location never changes, so backups and the DR drill keep copying the same directories.
/// </summary>
public sealed class SecretFileStore(ISecretEnvelope envelope)
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Locks = new(StringComparer.Ordinal);
    private static SemaphoreSlim LockFor(string path) => Locks.GetOrAdd(Path.GetFullPath(path), _ => new SemaphoreSlim(1, 1));

    public enum MigrateOutcome { Missing, AlreadyEnvelope, Migrated }

    public static string Folder(string baseDirectory, string tenantId, string? workspaceId) =>
        workspaceId is { } ws && ws != WorkspaceIds.Default ? Path.Combine(baseDirectory, "workspaces", Safe(ws))
        : tenantId != TenantIds.Default ? Path.Combine(baseDirectory, "tenants", Safe(tenantId))
        : baseDirectory;

    public static string Safe(string id) => SecretOptions.IsSafeId(id) ? id : throw new InvalidOperationException("The id cannot name a folder");

    public bool Exists(string path) => File.Exists(path);

    /// <summary>Null when the file does not exist. Throws <see cref="SecretUnreadableException"/>, <see cref="SecretTenantMismatchException"/>, <see cref="TenantKeyDestroyedException"/>.</summary>
    public async Task<string?> ReadAsync(string path, string tenantId, string secretName, Func<string, string> legacyUnprotect, bool logRead, CancellationToken ct)
    {
        var text = await ReadTextAsync(path, ct);
        if (text is null) return null;
        if (EnvelopeFormat.IsEnvelope(text)) return Encoding.UTF8.GetString(await envelope.OpenAsync(tenantId, secretName, text, logRead, ct));
        var plain = Legacy(text, legacyUnprotect);
        if (logRead) await envelope.RecordAsync(tenantId, secretName, SecretOperations.Read, SecretOutcomes.Ok, ct);
        return plain;
    }

    private static string Legacy(string text, Func<string, string> legacyUnprotect)
    {
        try { return legacyUnprotect(text); }
        catch (Exception ex) when (ex is CryptographicException or FormatException or ArgumentException)
        {
            throw new SecretUnreadableException(SecretUnreadableReason.KeyRingChanged, "the Data Protection key ring changed", ex);
        }
    }

    private static async Task<string?> ReadTextAsync(string path, CancellationToken ct)
    {
        var gate = LockFor(path);
        await gate.WaitAsync(ct);
        try { return File.Exists(path) ? await File.ReadAllTextAsync(path, ct) : null; }
        finally { gate.Release(); }
    }

    public async Task WriteAsync(string path, string tenantId, string secretName, string plaintext, CancellationToken ct)
    {
        var text = await envelope.SealAsync(tenantId, secretName, Encoding.UTF8.GetBytes(plaintext), ct);
        var gate = LockFor(path);
        await gate.WaitAsync(ct);
        try { Replace(path, text); }
        finally { gate.Release(); }
    }

    public async Task<bool> DeleteAsync(string path, string tenantId, string secretName, CancellationToken ct)
    {
        var gate = LockFor(path);
        bool had;
        await gate.WaitAsync(ct);
        try { had = File.Exists(path); if (had) File.Delete(path); }
        finally { gate.Release(); }
        if (had) await envelope.RecordAsync(tenantId, secretName, SecretOperations.Delete, SecretOutcomes.Ok, ct);
        return had;
    }

    /// <summary>
    /// Upgrades one legacy file to envelope form. Idempotent. The legacy file is replaced only after the envelope was written to a temp file AND read back to the same bytes through the real open path:
    /// a credential is never lost. Nothing changes when the legacy blob cannot be read (the file stays as it was); that and any seal failure throw.
    /// </summary>
    public async Task<MigrateOutcome> MigrateAsync(string path, string tenantId, string secretName, Func<string, string> legacyUnprotect, CancellationToken ct)
    {
        var gate = LockFor(path);
        await gate.WaitAsync(ct);
        try
        {
            if (!File.Exists(path)) return MigrateOutcome.Missing;
            var text = await File.ReadAllTextAsync(path, ct);
            if (EnvelopeFormat.IsEnvelope(text)) return MigrateOutcome.AlreadyEnvelope;
            var plain = Encoding.UTF8.GetBytes(Legacy(text, legacyUnprotect));
            var sealedText = await envelope.SealAsync(tenantId, secretName, plain, ct);
            var back = await envelope.OpenAsync(tenantId, secretName, sealedText, logRead: false, ct);
            if (!back.AsSpan().SequenceEqual(plain)) throw new SecretUnreadableException(SecretUnreadableReason.Corrupt, $"The upgraded {secretName} secret did not read back identically; the old file was kept");
            Replace(path, sealedText);
            CryptographicOperations.ZeroMemory(plain);
            return MigrateOutcome.Migrated;
        }
        finally { gate.Release(); }
    }

    /// <summary>Re-seals an envelope file under the tenant's Active key (the sweep after a data-key rotation). False when it was already on <paramref name="activeVersion"/> or is not an envelope.</summary>
    public async Task<bool> ReencryptAsync(string path, string tenantId, string secretName, int activeVersion, CancellationToken ct)
    {
        var gate = LockFor(path);
        await gate.WaitAsync(ct);
        try
        {
            if (!File.Exists(path)) return false;
            var text = await File.ReadAllTextAsync(path, ct);
            var h = EnvelopeFormat.TryParse(text);
            if (h is null || h.KeyVersion >= activeVersion || h.Tenant != tenantId) return false;
            var plain = await envelope.OpenAsync(tenantId, secretName, text, logRead: false, ct);
            var sealedText = await envelope.SealAsync(tenantId, secretName, plain, ct);
            var back = await envelope.OpenAsync(tenantId, secretName, sealedText, logRead: false, ct);
            if (!back.AsSpan().SequenceEqual(plain)) throw new SecretUnreadableException(SecretUnreadableReason.Corrupt, $"The re-encrypted {secretName} secret did not read back identically; the old file was kept");
            Replace(path, sealedText);
            return true;
        }
        finally { gate.Release(); }
    }

    private static void Replace(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, text);
        File.Move(tmp, path, overwrite: true);
        if (OperatingSystem.IsWindows()) return;   // the profile ACL applies; POSIX modes do not exist there
        try { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException) { /* best effort: the content is encrypted anyway */ }
    }
}
