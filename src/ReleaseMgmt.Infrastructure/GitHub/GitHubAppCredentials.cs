using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Infrastructure.Sync;

namespace ReleaseMgmt.Infrastructure.GitHub;

/// <summary>The App id and its private key as the REST client needs them, in memory only. <c>ToString</c> never prints the key.</summary>
public sealed record GitHubAppSecret(long AppId, string PrivateKeyPem)
{
    public override string ToString() => $"GitHubAppSecret {{ AppId = {AppId}, PrivateKeyPem = *** }}";
}

/// <summary>
/// The GitHub App's private key (CLAUDE.md rule 11): one file per workspace under <c>{Sync:Credentials:Directory}/github-app/{workspace}/app.key</c>, protected with ASP.NET Data Protection and a purpose naming the workspace,
/// so a file copied elsewhere cannot be read there. Never in SQLite, configuration, an audit row, a log or an answer: the screen can only say that a key is set.
/// </summary>
public interface IGitHubAppCredentials
{
    Task<bool> ExistsAsync(CancellationToken ct = default);
    /// <summary>Null when none is set. Throws <see cref="InvalidOperationException"/> when the stored value cannot be unprotected (the key ring changed): enter the key again.</summary>
    Task<GitHubAppSecret?> GetAsync(CancellationToken ct = default);
    Task SetAsync(GitHubAppSecret secret, CancellationToken ct = default);
    Task<bool> ClearAsync(CancellationToken ct = default);
}

public sealed class DataProtectionGitHubAppCredentials(IDataProtectionProvider provider, SyncOptions options) : IGitHubAppCredentials
{
    public const string Purpose = "ReleaseMgmt.GitHubApp.PrivateKey.v1";
    private readonly IDataProtector _protector = provider.CreateProtector(Purpose);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private static string Workspace => WorkspaceScope.Current ?? WorkspaceIds.Default;

    private string PathFor()
    {
        if (!Workspace.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')) throw new InvalidOperationException("The workspace id cannot name a folder");
        return Path.Combine(options.CredentialsDirectory, "github-app", Workspace, "app.key");
    }

    private IDataProtector Protector => _protector.CreateProtector("workspace:" + Workspace);

    public Task<bool> ExistsAsync(CancellationToken ct = default) => Task.FromResult(File.Exists(PathFor()));

    public async Task<GitHubAppSecret?> GetAsync(CancellationToken ct = default)
    {
        var path = PathFor();
        string blob;
        await _gate.WaitAsync(ct);
        try { if (!File.Exists(path)) return null; blob = await File.ReadAllTextAsync(path, ct); }
        finally { _gate.Release(); }
        try
        {
            var o = JsonSerializer.Deserialize<GitHubAppSecret>(Protector.Unprotect(blob));
            return o is { AppId: > 0 } && !string.IsNullOrWhiteSpace(o.PrivateKeyPem) ? o : throw new InvalidOperationException("The stored GitHub App key is unreadable; enter it again");
        }
        catch (CryptographicException) { throw new InvalidOperationException("The GitHub App private key cannot be read (the Data Protection key ring changed); enter it again"); }
        catch (JsonException) { throw new InvalidOperationException("The stored GitHub App key is unreadable; enter it again"); }
    }

    public async Task SetAsync(GitHubAppSecret secret, CancellationToken ct = default)
    {
        var path = PathFor();
        var blob = Protector.Protect(JsonSerializer.Serialize(secret));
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

    public async Task<bool> ClearAsync(CancellationToken ct = default)
    {
        var path = PathFor();
        await _gate.WaitAsync(ct);
        try { var had = File.Exists(path); if (had) File.Delete(path); return had; }
        finally { _gate.Release(); }
    }
}

/// <summary>The short-lived JWT a GitHub App signs (RS256) to ask for an installation token. Ten minutes at most, issued a minute in the past for clock skew (GitHub docs).</summary>
public static class GitHubJwt
{
    /// <summary>Null when the PEM is not an RSA private key of at least 2048 bits (the only thing a GitHub App key is).</summary>
    public static string? ValidatePem(string pem)
    {
        try
        {
            using var rsa = RSA.Create();
            rsa.ImportFromPem(pem.AsSpan());
            return rsa.KeySize >= 2048 ? null : "The key is shorter than 2048 bits";
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException) { return "That is not an RSA private key in PEM form"; }
    }

    public static string Create(long appId, string pem, DateTimeOffset now)
    {
        static string B64(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var header = B64("{\"alg\":\"RS256\",\"typ\":\"JWT\"}"u8.ToArray());
        var payload = B64(System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { iat = now.AddSeconds(-60).ToUnixTimeSeconds(), exp = now.AddMinutes(9).ToUnixTimeSeconds(), iss = appId.ToString(System.Globalization.CultureInfo.InvariantCulture) })));
        using var rsa = RSA.Create();
        rsa.ImportFromPem(pem.AsSpan());
        var sig = rsa.SignData(System.Text.Encoding.ASCII.GetBytes(header + "." + payload), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return header + "." + payload + "." + B64(sig);
    }
}
