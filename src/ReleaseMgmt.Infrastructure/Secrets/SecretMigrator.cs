using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Domain.Secrets;
using ReleaseMgmt.Infrastructure.Ai;
using ReleaseMgmt.Infrastructure.GitHub;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Sync;

namespace ReleaseMgmt.Infrastructure.Secrets;

/// <summary>What <see cref="SecretMigrator.RunAsync"/> did. Counts only; never a name that holds a value.</summary>
public sealed record SecretMigrationReport(int Migrated, int AlreadyEnvelope, int Skipped, int Failed);

/// <summary>
/// Upgrades every secret file written before REOS-202 (Data Protection blobs: connector credentials, the AI provider key, GitHub App keys) to envelope form. Invoked at start-up (Program.cs, after the
/// database is migrated) and callable from tests. Idempotent: a file already in envelope form is left byte-for-byte as it is. Never loses a credential: a file is replaced only after its envelope read back to
/// the same bytes; one that cannot be read (key ring changed) stays untouched. A failure writes a <c>SecretAccessLog</c> 'Migrate'/'Failed' row and raises a SyncAlert with a SignalR push (CLAUDE.md rule 8);
/// a success writes 'Migrate'/'Ok'. It also runs the explicit data-key sweep (<see cref="ReencryptAsync"/>).
/// </summary>
public sealed class SecretMigrator(IDbContextFactory<ReleaseDbContext> dbf, ISecretEnvelope envelope, ITenantKeyService keys, SecretFileStore files, IDataProtectionProvider ring, SyncOptions sync,
    IOptionsMonitor<AiOptions> ai, SecretAccessRecorder recorder, ILogger<SecretMigrator> log)
{
    private sealed record Candidate(string Path, string? Workspace, string Name, Func<string, string> Legacy);

    private IEnumerable<Candidate> Candidates()
    {
        var root = sync.CredentialsDirectory;
        foreach (var f in Files(root, "*.cred")) if (DataProtectionCredentialStore.IsKnownSource(Path.GetFileNameWithoutExtension(f))) yield return new(f, null, DataProtectionCredentialStore.SecretName(Path.GetFileNameWithoutExtension(f), null), DataProtectionCredentialStore.Legacy(ring, null));
        foreach (var dir in Dirs(Path.Combine(root, "workspaces")).Where(d => SecretOptions.IsSafeId(Path.GetFileName(d))))
        {
            var ws = Path.GetFileName(dir);
            foreach (var f in Files(dir, "*.cred")) if (DataProtectionCredentialStore.IsKnownSource(Path.GetFileNameWithoutExtension(f))) yield return new(f, ws, DataProtectionCredentialStore.SecretName(Path.GetFileNameWithoutExtension(f), ws), DataProtectionCredentialStore.Legacy(ring, ws));
        }
        foreach (var dir in Dirs(Path.Combine(root, "github-app")).Where(d => SecretOptions.IsSafeId(Path.GetFileName(d))))
        {
            var ws = Path.GetFileName(dir);
            foreach (var f in Files(dir, "app.key")) yield return new(f, ws, DataProtectionGitHubAppCredentials.SecretName(ws), DataProtectionGitHubAppCredentials.Legacy(ring, ws));
        }
        foreach (var dir in Dirs(Path.Combine(root, "slack")).Where(d => SecretOptions.IsSafeId(Path.GetFileName(d))))
        {
            // REOS-173: a Slack connection's credentials are born as envelopes (there is no legacy form), so the upgrade finds them already done; the sweep after a data-key rotation re-seals them like any other.
            var ws = Path.GetFileName(dir);
            foreach (var f in Files(dir, "*.cred")) yield return new(f, ws, ReleaseMgmt.Infrastructure.Slack.SecretStoreSlackCredentials.SecretName(Path.GetFileNameWithoutExtension(f)), _ => throw new System.Security.Cryptography.CryptographicException("There is no legacy form of this secret"));
        }
        foreach (var dir in Dirs(Path.Combine(root, "github-protection")).Where(d => SecretOptions.IsSafeId(Path.GetFileName(d))))
        {
            // REOS-171: the protection App's credentials are born as envelopes (there is no legacy form), so the upgrade finds them already done; the sweep after a data-key rotation re-seals them like any other.
            var ws = Path.GetFileName(dir);
            foreach (var f in Files(dir, "*.cred")) yield return new(f, ws, ReleaseMgmt.Infrastructure.GitHub.Protection.SecretStoreGitHubProtectionCredentials.SecretName(Path.GetFileNameWithoutExtension(f)), _ => throw new System.Security.Cryptography.CryptographicException("There is no legacy form of this secret"));
        }
        var aiFile = DataProtectionAiKeyStore.PathFor(ai.CurrentValue.CredentialsDirectory, TenantIds.Default);
        if (File.Exists(aiFile)) yield return new(aiFile, null, DataProtectionAiKeyStore.SecretName, DataProtectionAiKeyStore.Legacy(ring));
    }

    private static IEnumerable<string> Files(string dir, string pattern) => Directory.Exists(dir) ? Directory.EnumerateFiles(dir, pattern).OrderBy(f => f, StringComparer.Ordinal) : [];
    private static IEnumerable<string> Dirs(string dir) => Directory.Exists(dir) ? Directory.EnumerateDirectories(dir).OrderBy(f => f, StringComparer.Ordinal) : [];

    /// <summary>The tenant of a workspace folder: null when no such workspace exists (a leftover folder; skipped, never deleted).</summary>
    private async Task<string?> TenantOfAsync(string? workspace, CancellationToken ct)
    {
        if (workspace is null) workspace = WorkspaceIds.Default;
        await using var db = await dbf.CreateDbContextAsync(ct);
        return await db.Set<Workspaces>().IgnoreQueryFilters().AsNoTracking().Where(w => w.Id == workspace).Select(w => w.TenantId).SingleOrDefaultAsync(ct)
            ?? (workspace == WorkspaceIds.Default ? TenantIds.Default : null);
    }

    public async Task<SecretMigrationReport> RunAsync(CancellationToken ct = default)
    {
        int migrated = 0, already = 0, skipped = 0, failed = 0;
        using var _ = WorkspaceScope.HostWide();
        foreach (var c in Candidates().ToList())
        {
            var tenant = await TenantOfAsync(c.Workspace, ct);
            if (tenant is null) { skipped++; log.LogWarning("Secret file for unknown workspace {Workspace} left as it is", c.Workspace); continue; }
            try
            {
                switch (await files.MigrateAsync(c.Path, tenant, c.Name, c.Legacy, ct))
                {
                    case SecretFileStore.MigrateOutcome.Migrated:
                        migrated++;
                        await envelope.RecordAsync(tenant, c.Name, SecretOperations.Migrate, SecretOutcomes.Ok, ct);
                        break;
                    case SecretFileStore.MigrateOutcome.AlreadyEnvelope: already++; break;
                    default: skipped++; break;
                }
            }
            catch (Exception ex) when (ex is SecretUnreadableException or SecretTenantMismatchException or TenantKeyDestroyedException or IOException or UnauthorizedAccessException)
            {
                failed++;
                log.LogError(ex, "Upgrading secret {Secret} of tenant {Tenant} to envelope form failed; the file was left as it was", c.Name, tenant);
                await envelope.RecordAsync(tenant, c.Name, SecretOperations.Migrate, SecretOutcomes.Failed, ct);
                await recorder.AlertAsync(tenant, "migrate:" + c.Name, $"The {c.Name} secret could not be upgraded to the per-tenant envelope ({ex.Message}); it was left as it was and still reads where it could before", ct);
            }
        }
        return new SecretMigrationReport(migrated, already, skipped, failed);
    }

    /// <summary>
    /// The explicit sweep after a data-key rotation: every envelope file written under an older key version is re-sealed under the tenant's Active key (a write does the same lazily). Returns how many files moved.
    /// <paramref name="tenantId"/> limits it to one tenant.
    /// </summary>
    public async Task<int> ReencryptAsync(string? tenantId = null, CancellationToken ct = default)
    {
        var moved = 0;
        using var _ = WorkspaceScope.HostWide();
        var versions = new Dictionary<string, int>();
        foreach (var c in Candidates().Concat(TenantFolders()).ToList())
        {
            var tenant = c.Workspace is null && c.Path.Contains($"{Path.DirectorySeparatorChar}tenants{Path.DirectorySeparatorChar}") ? TenantFromPath(c.Path) : await TenantOfAsync(c.Workspace, ct);
            if (tenant is null || (tenantId is not null && tenant != tenantId)) continue;
            try
            {
                if (!versions.TryGetValue(tenant, out var active)) versions[tenant] = active = (await keys.EnsureKeyAsync(tenant, null, ct)).KeyVersion;
                if (await files.ReencryptAsync(c.Path, tenant, c.Name, active, ct)) moved++;
            }
            catch (Exception ex) when (ex is SecretUnreadableException or SecretTenantMismatchException or TenantKeyDestroyedException or IOException)
            {
                log.LogError(ex, "Re-encrypting secret {Secret} of tenant {Tenant} failed; the file was left as it was", c.Name, tenant);
                await envelope.RecordAsync(tenant, c.Name, SecretOperations.Rotate, SecretOutcomes.Failed, ct);
                await recorder.AlertAsync(tenant, "reencrypt:" + c.Name, $"The {c.Name} secret could not be re-encrypted under the new data key ({ex.Message}); it still reads under its old key", ct);
            }
        }
        return moved;
    }

    // Files of non-default tenants without a workspace (tenants/{id}/...): envelope only, so only the sweep visits them.
    private IEnumerable<Candidate> TenantFolders()
    {
        foreach (var dir in Dirs(Path.Combine(sync.CredentialsDirectory, "tenants")).Where(d => SecretOptions.IsSafeId(Path.GetFileName(d))))
            foreach (var f in Files(dir, "*.cred")) if (DataProtectionCredentialStore.IsKnownSource(Path.GetFileNameWithoutExtension(f))) yield return new(f, null, DataProtectionCredentialStore.SecretName(Path.GetFileNameWithoutExtension(f), null), _ => throw new InvalidOperationException());
        var aiRoot = Path.Combine(ai.CurrentValue.CredentialsDirectory, "tenants");
        foreach (var dir in Dirs(aiRoot).Where(d => SecretOptions.IsSafeId(Path.GetFileName(d))))
            if (File.Exists(Path.Combine(dir, "provider.key"))) yield return new(Path.Combine(dir, "provider.key"), null, DataProtectionAiKeyStore.SecretName, _ => throw new InvalidOperationException());
    }

    private static string? TenantFromPath(string path) => Path.GetFileName(Path.GetDirectoryName(path));
}
