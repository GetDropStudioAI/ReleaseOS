using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using ReleaseMgmt.Infrastructure.Sync;

namespace ReleaseMgmt.Infrastructure.Sso;

/// <summary>
/// A tenant's OIDC client secret (CLAUDE.md rule 11): one file per tenant under <c>{Sync:Credentials:Directory}/tenant-sso/{tenant}/oidc.secret</c>, protected with ASP.NET Data Protection and a
/// purpose naming the tenant, so a file copied to another tenant's folder cannot be read there. Never in SQLite, configuration, an audit row, a log or an answer: the screen can only say that a secret is set.
/// </summary>
public interface ITenantSsoCredentials
{
    Task<bool> ExistsAsync(string tenantId, CancellationToken ct = default);
    /// <summary>Null when none is set. Throws <see cref="InvalidOperationException"/> when the stored value cannot be unprotected (the key ring changed): enter it again.</summary>
    Task<string?> GetAsync(string tenantId, CancellationToken ct = default);
    Task SetAsync(string tenantId, string secret, CancellationToken ct = default);
    Task<bool> ClearAsync(string tenantId, CancellationToken ct = default);
}

public sealed class DataProtectionTenantSsoCredentials(IDataProtectionProvider provider, SyncOptions options) : ITenantSsoCredentials
{
    public const string Purpose = "ReleaseMgmt.TenantSso.OidcSecret.v1";
    private readonly IDataProtector _protector = provider.CreateProtector(Purpose);
    private readonly SemaphoreSlim _gate = new(1, 1);

    private string PathFor(string tenantId)
    {
        if (tenantId.Length is 0 or > 64 || !tenantId.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')) throw new InvalidOperationException("The tenant id cannot name a folder");
        return Path.Combine(options.CredentialsDirectory, "tenant-sso", tenantId, "oidc.secret");
    }

    public Task<bool> ExistsAsync(string tenantId, CancellationToken ct = default) => Task.FromResult(File.Exists(PathFor(tenantId)));

    public async Task<string?> GetAsync(string tenantId, CancellationToken ct = default)
    {
        var path = PathFor(tenantId);
        string blob;
        await _gate.WaitAsync(ct);
        try { if (!File.Exists(path)) return null; blob = await File.ReadAllTextAsync(path, ct); }
        finally { _gate.Release(); }
        try { return _protector.CreateProtector("tenant:" + tenantId).Unprotect(blob); }
        catch (CryptographicException) { throw new InvalidOperationException("The tenant's OIDC client secret cannot be read (the Data Protection key ring changed); enter it again"); }
    }

    public async Task SetAsync(string tenantId, string secret, CancellationToken ct = default)
    {
        var path = PathFor(tenantId);
        var blob = _protector.CreateProtector("tenant:" + tenantId).Protect(secret);
        await _gate.WaitAsync(ct);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + ".tmp";
            await File.WriteAllTextAsync(tmp, blob, ct);
            File.Move(tmp, path, overwrite: true);
            if (!OperatingSystem.IsWindows())
            {
                try { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException) { /* best effort: the content is encrypted anyway */ }
            }
        }
        finally { _gate.Release(); }
    }

    public async Task<bool> ClearAsync(string tenantId, CancellationToken ct = default)
    {
        var path = PathFor(tenantId);
        await _gate.WaitAsync(ct);
        try { var had = File.Exists(path); if (had) File.Delete(path); return had; }
        finally { _gate.Release(); }
    }
}
