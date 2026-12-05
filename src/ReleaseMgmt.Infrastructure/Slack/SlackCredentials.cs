using System.Security.Cryptography;
using System.Text.Json;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Secrets;
using ReleaseMgmt.Infrastructure.Secrets;
using ReleaseMgmt.Infrastructure.Sync;

namespace ReleaseMgmt.Infrastructure.Slack;

/// <summary>The bot token and the signing secret of a connection, in memory only. <c>ToString</c> never prints either.</summary>
public sealed record SlackSecret(string BotToken, string SigningSecret)
{
    public override string ToString() => "SlackSecret { BotToken = ***, SigningSecret = *** }";
}

/// <summary>
/// The credentials of a Slack connection (CLAUDE.md rule 11, REOS-202): one envelope file per connection under <c>{Sync:Credentials:Directory}/slack/{workspace}/{connection id}.cred</c>, sealed with the tenant's data key and a secret name
/// (<c>slack:{connection id}</c>) that is part of the encryption's AAD, so a file copied to another connection or tenant cannot be read there. Never in SQLite, configuration, an audit row, a log or an answer.
/// </summary>
public interface ISlackCredentials
{
    Task<bool> ExistsAsync(string connectionId, CancellationToken ct = default);
    /// <summary>Null when none is set. Throws <see cref="InvalidOperationException"/> (readable, no secret) when the stored value cannot be read: enter the credentials again.</summary>
    Task<SlackSecret?> GetAsync(string connectionId, CancellationToken ct = default);
    Task SetAsync(string connectionId, SlackSecret secret, CancellationToken ct = default);
    Task<bool> ClearAsync(string connectionId, CancellationToken ct = default);
}

public sealed class SecretStoreSlackCredentials(SyncOptions options, SecretFileStore files, ISecretTenantResolver tenants) : ISlackCredentials
{
    private static string Workspace => WorkspaceScope.Current ?? WorkspaceIds.Default;
    public static string SecretName(string connectionId) => "slack:" + connectionId;
    public static string PathFor(string credentialsDirectory, string workspace, string connectionId) => Path.Combine(credentialsDirectory, "slack", SecretFileStore.Safe(workspace), SecretFileStore.Safe(connectionId) + ".cred");

    private string Path_(string connectionId)
    {
        if (connectionId.Length is 0 or > 64 || !connectionId.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')) throw new ArgumentException("Not a connection id", nameof(connectionId));
        if (!Workspace.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')) throw new InvalidOperationException("The workspace id cannot name a folder");
        return PathFor(options.CredentialsDirectory, Workspace, connectionId);
    }

    public Task<bool> ExistsAsync(string connectionId, CancellationToken ct = default) => Task.FromResult(files.Exists(Path_(connectionId)));

    public async Task<SlackSecret?> GetAsync(string connectionId, CancellationToken ct = default)
    {
        var path = Path_(connectionId);
        var tenant = await tenants.ResolveAsync(ct);
        try
        {
            var text = await files.ReadAsync(path, tenant, SecretName(connectionId), _ => throw new CryptographicException("There is no legacy form of this secret"), logRead: true, ct);
            if (text is null) return null;
            var o = JsonSerializer.Deserialize<SlackSecret>(text);
            return o is not null && !string.IsNullOrWhiteSpace(o.BotToken) && !string.IsNullOrWhiteSpace(o.SigningSecret) ? o : throw new InvalidOperationException("The stored Slack credentials are unreadable; enter them again");
        }
        catch (SecretUnreadableException ex) { throw new InvalidOperationException($"The Slack credentials cannot be read: {ex.Message}; enter them again"); }
        catch (SecretTenantMismatchException) { throw new InvalidOperationException("The stored Slack credentials do not belong to this tenant; enter them again"); }
        catch (TenantKeyDestroyedException) { throw new InvalidOperationException("The Slack credentials were destroyed with the tenant's keys; enter them again"); }
        catch (JsonException) { throw new InvalidOperationException("The stored Slack credentials are unreadable; enter them again"); }
    }

    public async Task SetAsync(string connectionId, SlackSecret secret, CancellationToken ct = default)
    {
        var tenant = await tenants.ResolveAsync(ct);
        await files.WriteAsync(Path_(connectionId), tenant, SecretName(connectionId), JsonSerializer.Serialize(secret), ct);
    }

    public async Task<bool> ClearAsync(string connectionId, CancellationToken ct = default)
    {
        var tenant = await tenants.ResolveAsync(ct);
        return await files.DeleteAsync(Path_(connectionId), tenant, SecretName(connectionId), ct);
    }
}
