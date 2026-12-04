using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Secrets;
using ReleaseMgmt.Infrastructure.Secrets;
using ReleaseMgmt.Infrastructure.Sync;

namespace ReleaseMgmt.Infrastructure.GitHub;

/// <summary>The App id and its private key as the REST client needs them, in memory only. <c>ToString</c> never prints the key.</summary>
public sealed record GitHubAppSecret(long AppId, string PrivateKeyPem)
{
    public override string ToString() => $"GitHubAppSecret {{ AppId = {AppId}, PrivateKeyPem = *** }}";
}

/// <summary>
/// The GitHub App's private key (CLAUDE.md rule 11): one file per workspace under <c>{Sync:Credentials:Directory}/github-app/{workspace}/app.key</c>, a per-tenant envelope (REOS-202; a Data Protection blob from before is still read and upgraded) whose secret name names the workspace,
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

public sealed class DataProtectionGitHubAppCredentials(IDataProtectionProvider provider, SyncOptions options, SecretFileStore files, ISecretTenantResolver tenants) : IGitHubAppCredentials
{
    /// <summary>The legacy Data Protection purpose (files written before REOS-202).</summary>
    public const string Purpose = "ReleaseMgmt.GitHubApp.PrivateKey.v1";
    private static string Workspace => WorkspaceScope.Current ?? WorkspaceIds.Default;

    /// <summary>The name in the AAD and the access log; it names the workspace, so a file copied to another workspace cannot be read there.</summary>
    public static string SecretName(string workspace) => "github-app:" + workspace;
    public static string PathFor(string credentialsDirectory, string workspace) => Path.Combine(credentialsDirectory, "github-app", SecretFileStore.Safe(workspace), "app.key");
    public static Func<string, string> Legacy(IDataProtectionProvider provider, string workspace) => provider.CreateProtector(Purpose).CreateProtector("workspace:" + workspace).Unprotect;

    private string Path_()
    {
        if (!Workspace.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')) throw new InvalidOperationException("The workspace id cannot name a folder");
        return PathFor(options.CredentialsDirectory, Workspace);
    }

    public Task<bool> ExistsAsync(CancellationToken ct = default) => Task.FromResult(files.Exists(Path_()));

    public async Task<GitHubAppSecret?> GetAsync(CancellationToken ct = default)
    {
        var path = Path_();
        var tenant = await tenants.ResolveAsync(ct);
        try
        {
            var text = await files.ReadAsync(path, tenant, SecretName(Workspace), Legacy(provider, Workspace), logRead: true, ct);
            if (text is null) return null;
            var o = JsonSerializer.Deserialize<GitHubAppSecret>(text);
            return o is { AppId: > 0 } && !string.IsNullOrWhiteSpace(o.PrivateKeyPem) ? o : throw new InvalidOperationException("The stored GitHub App key is unreadable; enter it again");
        }
        catch (SecretUnreadableException ex) { throw new InvalidOperationException($"The GitHub App private key cannot be read: {ex.Message}; enter it again"); }
        catch (SecretTenantMismatchException) { throw new InvalidOperationException("The stored GitHub App key does not belong to this tenant; enter it again"); }
        catch (TenantKeyDestroyedException) { throw new InvalidOperationException("The GitHub App private key was destroyed with the tenant's keys; enter it again"); }
        catch (JsonException) { throw new InvalidOperationException("The stored GitHub App key is unreadable; enter it again"); }
    }

    public async Task SetAsync(GitHubAppSecret secret, CancellationToken ct = default)
    {
        var tenant = await tenants.ResolveAsync(ct);
        await files.WriteAsync(Path_(), tenant, SecretName(Workspace), JsonSerializer.Serialize(secret), ct);
    }

    public async Task<bool> ClearAsync(CancellationToken ct = default)
    {
        var tenant = await tenants.ResolveAsync(ct);
        return await files.DeleteAsync(Path_(), tenant, SecretName(Workspace), ct);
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
