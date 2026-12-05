using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Secrets;
using ReleaseMgmt.Domain.Sync;
using ReleaseMgmt.Infrastructure.Secrets;

namespace ReleaseMgmt.Infrastructure.Sync;

/// <summary>
/// Connector credentials (D12, CLAUDE.md rule 11) in one file per connector under <c>Sync:Credentials:Directory</c>, never in SQLite (the schema comment on ConnectorState says the same) and never in config.
/// REOS-202: a file is a per-tenant envelope (<c>REOSENV1.</c>..., AES-256-GCM with the tenant's data key, AAD = tenant|secret name; docs/TENANT_SECRETS_DESIGN.md). A Data Protection blob written before
/// REOS-202 is still read, and is upgraded by <see cref="SecretMigrator"/> at start-up or by the next write. Unprotected in memory only when a cycle needs them, never returned, logged or audited.
/// Without the key ring (or after the tenant's keys were shredded) the files cannot be read and the connector reports AuthFailed until the credentials are entered again (DR runbook).
/// REOS-105: credentials belong to the current workspace's connector (<see cref="WorkspaceScope"/>). The default workspace keeps the files from before workspaces (<c>{source}.cred</c>); another workspace's
/// are under <c>workspaces/{id}/</c> and their secret name names the workspace, so a file copied into another workspace's folder cannot be read there (Q-105f). The tenant is the entered tenant, else the workspace's.
/// </summary>
public sealed class DataProtectionCredentialStore(IDataProtectionProvider provider, SyncOptions options, SecretFileStore files, ISecretTenantResolver tenants) : ICredentialStore
{
    /// <summary>The legacy Data Protection purpose (files written before REOS-202).</summary>
    public const string Purpose = "ReleaseMgmt.Connector.Credentials.v1";

    private sealed record Payload(string Kind, string Username, string Secret);

    private static string? Workspace => WorkspaceScope.Current is { } ws && ws != WorkspaceIds.Default ? ws : null;

    public static bool IsKnownSource(string source) => ExternalKeys.Sources.Contains(source) || source == ExternalKeys.JiraWriteSlot || source == ExternalKeys.ServiceNowWriteSlot
        || source == ExternalKeys.Microsoft365ClientSlot || source == ExternalKeys.Microsoft365TokenSlot;

    /// <summary>The name in the AAD and the access log: <c>connector:Jira</c>, or <c>ws:{id}:connector:Jira</c> outside the default workspace. Never a value.</summary>
    public static string SecretName(string source, string? workspace) => workspace is { } ws && ws != WorkspaceIds.Default ? $"ws:{ws}:connector:{source}" : $"connector:{source}";

    public static Func<string, string> Legacy(IDataProtectionProvider provider, string? workspace)
    {
        var p = provider.CreateProtector(Purpose);
        if (workspace is { } ws && ws != WorkspaceIds.Default) p = p.CreateProtector("workspace:" + ws);
        return p.Unprotect;
    }

    private async Task<(string Tenant, string Path, string Name)> LocateAsync(string source, CancellationToken ct)
    {
        if (!IsKnownSource(source)) throw new ArgumentException("Unknown source system", nameof(source));
        var tenant = await tenants.ResolveAsync(ct);
        if (Workspace is { } ws && !SecretOptions.IsSafeId(ws)) throw new InvalidOperationException("The workspace id cannot name a folder");
        return (tenant, Path.Combine(SecretFileStore.Folder(options.CredentialsDirectory, tenant, Workspace), source + ".cred"), SecretName(source, Workspace));
    }

    public async Task SetAsync(string source, ConnectorCredentials c, CancellationToken ct = default)
    {
        var (tenant, path, name) = await LocateAsync(source, ct);
        try { await files.WriteAsync(path, tenant, name, JsonSerializer.Serialize(new Payload(c.Kind, c.Username, c.Secret)), ct); }
        catch (TenantKeyDestroyedException ex) { throw new ConnectorException(ConnectorErrorKind.Auth, $"The {source} credentials cannot be stored: {ex.Message}"); }
    }

    public async Task<ConnectorCredentials?> GetAsync(string source, CancellationToken ct = default)
    {
        var p = await ReadAsync(source, ct, tolerant: false);
        return p is null ? null : new ConnectorCredentials(p.Kind, p.Username, p.Secret);
    }

    public async Task<string?> KindAsync(string source, CancellationToken ct = default) => (await ReadAsync(source, ct, tolerant: true))?.Kind;

    public async Task<bool> ClearAsync(string source, CancellationToken ct = default)
    {
        var (tenant, path, name) = await LocateAsync(source, ct);
        return await files.DeleteAsync(path, tenant, name, ct);
    }

    private async Task<Payload?> ReadAsync(string source, CancellationToken ct, bool tolerant)
    {
        var (tenant, path, name) = await LocateAsync(source, ct);
        try
        {
            var text = await files.ReadAsync(path, tenant, name, Legacy(provider, Workspace), logRead: !tolerant, ct);
            return text is null ? null : JsonSerializer.Deserialize<Payload>(text);
        }
        catch (Exception ex) when (ex is SecretUnreadableException or SecretTenantMismatchException or TenantKeyDestroyedException or JsonException)
        {
            if (tolerant) return null;   // listing must not fail because the key ring changed; the cycle reports it
            throw new ConnectorException(ConnectorErrorKind.Auth, ex is SecretTenantMismatchException
                ? $"The stored {source} credentials do not belong to this tenant; enter them again"
                : $"The stored {source} credentials cannot be read: {(ex is JsonException ? "the stored value is damaged" : ex.Message)}; enter them again");
        }
    }
}
