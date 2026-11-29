using Microsoft.AspNetCore.DataProtection;
using System.Security.Cryptography;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Sync;

namespace ReleaseMgmt.Infrastructure.Webhooks;

/// <summary>
/// The signing secret of an inbound webhook endpoint (CLAUDE.md rule 11): one file per endpoint under <c>{Sync:Credentials:Directory}/inbound-webhooks/{workspace}/</c>, protected with ASP.NET Data Protection and a purpose that names
/// the workspace and the endpoint, so a file copied elsewhere cannot be read there. It is never in SQLite, never in configuration, never logged, and only the answer to create or rotate ever shows it.
/// </summary>
public interface IInboundWebhookSecrets
{
    Task<bool> ExistsAsync(string endpointId, CancellationToken ct = default);
    /// <summary>Null when none is set. Throws <see cref="InvalidOperationException"/> when the stored value cannot be unprotected (the key ring changed): rotate it.</summary>
    Task<string?> GetAsync(string endpointId, CancellationToken ct = default);
    /// <summary>Makes a new secret (replacing any earlier one) and returns it. The only time it is shown.</summary>
    Task<string> RotateAsync(string endpointId, CancellationToken ct = default);
    /// <summary>Puts a secret back (undoing a rotation whose transaction failed).</summary>
    Task SetAsync(string endpointId, string secret, CancellationToken ct = default);
    Task<bool> ClearAsync(string endpointId, CancellationToken ct = default);
}

public sealed class DataProtectionInboundSecrets(IDataProtectionProvider provider, SyncOptions options) : IInboundWebhookSecrets
{
    public const string Purpose = "ReleaseMgmt.InboundWebhook.Signing.v1";
    private readonly IDataProtector _protector = provider.CreateProtector(Purpose);
    private readonly SemaphoreSlim _gate = new(1, 1);

    private static string Workspace => WorkspaceScope.Current ?? WorkspaceIds.Default;

    private string PathFor(string id)
    {
        if (id.Length is 0 or > 64 || !id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')) throw new ArgumentException("Not an endpoint id", nameof(id));
        if (!Workspace.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')) throw new InvalidOperationException("The workspace id cannot name a folder");
        return Path.Combine(options.CredentialsDirectory, "inbound-webhooks", Workspace, id + ".secret");
    }

    private IDataProtector ProtectorFor(string id) => _protector.CreateProtector("workspace:" + Workspace).CreateProtector("endpoint:" + id);

    public Task<bool> ExistsAsync(string endpointId, CancellationToken ct = default) => Task.FromResult(File.Exists(PathFor(endpointId)));

    public async Task<string?> GetAsync(string endpointId, CancellationToken ct = default)
    {
        var path = PathFor(endpointId);
        string blob;
        await _gate.WaitAsync(ct);
        try { if (!File.Exists(path)) return null; blob = await File.ReadAllTextAsync(path, ct); }
        finally { _gate.Release(); }
        try { return ProtectorFor(endpointId).Unprotect(blob); }
        catch (CryptographicException) { throw new InvalidOperationException("The signing secret cannot be read (the Data Protection key ring changed); rotate the secret"); }
    }

    public async Task<string> RotateAsync(string endpointId, CancellationToken ct = default)
    {
        var secret = WebhookSignature.NewSecret();
        await SetAsync(endpointId, secret, ct);
        return secret;
    }

    public async Task SetAsync(string endpointId, string secret, CancellationToken ct = default)
    {
        var path = PathFor(endpointId);
        var blob = ProtectorFor(endpointId).Protect(secret);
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

    public async Task<bool> ClearAsync(string endpointId, CancellationToken ct = default)
    {
        var path = PathFor(endpointId);
        await _gate.WaitAsync(ct);
        try { var had = File.Exists(path); if (had) File.Delete(path); return had; }
        finally { _gate.Release(); }
    }
}
