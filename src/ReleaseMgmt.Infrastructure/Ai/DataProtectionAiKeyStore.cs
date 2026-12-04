using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using ReleaseMgmt.Domain.Ai;
using ReleaseMgmt.Domain.Secrets;
using ReleaseMgmt.Infrastructure.Secrets;

namespace ReleaseMgmt.Infrastructure.Ai;

/// <summary>
/// The provider key (D12, CLAUDE.md rule 11) in one file under <c>Ai:CredentialsDirectory</c>; never in SQLite, appsettings or a log, and never returned by an endpoint. REOS-202: the file is a per-tenant
/// envelope (secret name <c>ai:provider-key</c>); the default tenant keeps <c>provider.key</c>, another tenant's is under <c>tenants/{id}/</c>. A Data Protection blob from before is still read and upgraded
/// by <see cref="SecretMigrator"/>. Like the connector credentials it depends on the key ring (part of the DR runbook): if the key cannot be unwrapped, it reads as absent and the status says so, so the person enters it again.
/// </summary>
public sealed class DataProtectionAiKeyStore(IDataProtectionProvider provider, IOptionsMonitor<AiOptions> options, SecretFileStore files, ISecretTenantResolver tenants) : IAiKeyStore
{
    /// <summary>The legacy Data Protection purpose.</summary>
    public const string Purpose = "ReleaseMgmt.Ai.ProviderKey.v1";
    public const string SecretName = "ai:provider-key";

    public static string PathFor(string directory, string tenantId) => Path.Combine(SecretFileStore.Folder(directory, tenantId, null), "provider.key");
    public static Func<string, string> Legacy(IDataProtectionProvider provider) => provider.CreateProtector(Purpose).Unprotect;

    private async Task<(string Tenant, string Path)> LocateAsync(CancellationToken ct)
    {
        var tenant = await tenants.ResolveAsync(ct);
        return (tenant, PathFor(options.CurrentValue.CredentialsDirectory, tenant));
    }

    public async Task<bool> HasKeyAsync(CancellationToken ct = default) => await ReadAsync(logRead: false, ct) is not null;

    public Task<string?> GetKeyAsync(CancellationToken ct = default) => ReadAsync(logRead: true, ct);

    private async Task<string?> ReadAsync(bool logRead, CancellationToken ct)
    {
        var (tenant, path) = await LocateAsync(ct);
        try { return await files.ReadAsync(path, tenant, SecretName, Legacy(provider), logRead, ct); }
        catch (Exception ex) when (ex is SecretUnreadableException or SecretTenantMismatchException or TenantKeyDestroyedException) { return null; }   // enter the key again (the message never carries the key; the access log says why)
    }

    public async Task SetKeyAsync(string key, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(key)) throw new ArgumentException("The key is empty", nameof(key));
        var (tenant, path) = await LocateAsync(ct);
        await files.WriteAsync(path, tenant, SecretName, key.Trim(), ct);
    }

    public async Task<bool> ClearKeyAsync(CancellationToken ct = default)
    {
        var (tenant, path) = await LocateAsync(ct);
        return await files.DeleteAsync(path, tenant, SecretName, ct);
    }
}
