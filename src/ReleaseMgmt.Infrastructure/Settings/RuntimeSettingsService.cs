using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using QuestPDF.Infrastructure;
using ReleaseMgmt.Domain.Ai;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Ai.Providers;
using ReleaseMgmt.Infrastructure.Exports;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Services;

namespace ReleaseMgmt.Infrastructure.Settings;

public static class RuntimeSettingsGuards
{
    public const string Deployment = "RuntimeSetByDeployment", Tier = "RuntimeLicenceTier", Confirm = "RuntimeLicenceConfirm", Provider = "RuntimeAiProvider", Key = "RuntimeAiKey", Storage = "RuntimeSettingsFile";
}

/// <summary>The PDF licence as the screen shows it. <c>State</c>: NotSet, SetByDeployment or SetHere. <c>Problem</c> is the words an export would answer with, or null when exports can run.</summary>
public sealed record PdfLicenceView(string State, string? Tier, bool ReadOnly, bool Ready, string? Problem, string? ConfirmedBy, string? ConfirmedAt, IReadOnlyList<string> Tiers);

/// <summary><c>KeyPresent</c> is yes or no: the key, a prefix of it and its length are never in any view. <c>ProviderSource</c>: Deployment, Settings or Default.</summary>
public sealed record AiCredentialView(string Provider, string ProviderSource, bool ProviderReadOnly, IReadOnlyList<string> Providers, bool KeyRequired, bool KeyPresent, string? KeyChangedBy, string? KeyChangedAt);

public sealed record RuntimeSettingsView(PdfLicenceView Pdf, AiCredentialView Ai, string? Problem);

/// <summary>
/// REOS-212: the Runtime settings an administrator changes from the app: the PDF licence tier and the AI provider and key. Each change is audited (who, when, what; never the key, a prefix of it or its length) in the
/// same database transaction as the write: the write goes first, and if the audit row cannot be committed the write is put back and the call fails, so there is no change without a trail. The licence tier and the
/// provider live in the host settings file (<see cref="RuntimeSettingsStore"/>); the AI key lives only in the Data Protection key store (<see cref="IAiKeyStore"/>). Deployment configuration still wins for the
/// licence (<c>Pdf:QuestPdfLicense</c>) and the provider (<c>Ai:Provider</c>): then nothing here can change it (422 RuntimeSetByDeployment).
/// </summary>
public sealed class RuntimeSettingsService(IDbContextFactory<ReleaseDbContext> dbf, TimeProvider time, RuntimeSettingsStore store, ExportOptions export, IAiKeyStore keys, IConfiguration config,
    AiConnectionTester tester, ILogger<RuntimeSettingsService> log, bool isDevelopment = false) : ServiceBase(dbf, time)
{
    /// <summary>The tiers an administrator may choose. Evaluation is not one of them (it is not permitted outside Development), and none is the default.</summary>
    public static readonly string[] Tiers = [nameof(LicenseType.Community), nameof(LicenseType.Professional), nameof(LicenseType.Enterprise)];

    private IReadOnlyList<string> Providers => isDevelopment ? RuntimeAiProvider.Known : [RuntimeAiProvider.Default];

    public async Task<RuntimeSettingsView> GetAsync(CancellationToken ct = default)
    {
        var s = store.Current;
        var names = await UserNamesAsync([s.PdfLicenseConfirmedByUserId, s.AiKeyChangedByUserId], ct);
        string? Name(string? id) => id is null ? null : names.GetValueOrDefault(id, "A former user");

        var problem = export.TryLicense(out _);
        var state = export.LicenseSetByDeployment ? "SetByDeployment" : string.IsNullOrWhiteSpace(export.EffectiveLicense) ? "NotSet" : "SetHere";
        var pdf = new PdfLicenceView(state, export.EffectiveLicense?.Trim(), export.LicenseSetByDeployment, problem is null, problem,
            state == "SetHere" ? Name(s.PdfLicenseConfirmedByUserId) : null, state == "SetHere" ? s.PdfLicenseConfirmedAt : null, Tiers);

        var (provider, source) = RuntimeAiProvider.Resolve(config, store);
        var hasKey = await keys.HasKeyAsync(ct);
        var ai = new AiCredentialView(provider, source.ToString(), source == AiProviderSource.Deployment, Providers, provider != "fake", hasKey,
            hasKey ? Name(s.AiKeyChangedByUserId) : null, hasKey ? s.AiKeyChangedAt : null);
        return new RuntimeSettingsView(pdf, ai, store.Problem);
    }

    /// <summary>Chooses the tier. <paramref name="confirmedEligibility"/> must be true: the person says they have checked that the tier is one they may use (QuestPDF's licence terms). 422 RuntimeSetByDeployment when the deployment sets it.</summary>
    public async Task<ServiceResult<RuntimeSettingsView>> SetPdfLicenseAsync(string? tier, bool confirmedEligibility, Actor actor, CancellationToken ct = default)
    {
        if (export.LicenseSetByDeployment)
            return ServiceResult<RuntimeSettingsView>.Fail(new GuardFailure(RuntimeSettingsGuards.Deployment, $"The PDF licence is set by the deployment ({ExportOptions.DefaultLicenseKey}), so it cannot be changed here."));
        var chosen = Tiers.FirstOrDefault(t => string.Equals(t, tier?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (chosen is null) return ServiceResult<RuntimeSettingsView>.Fail(new GuardFailure(RuntimeSettingsGuards.Tier, "Choose Community, Professional or Enterprise. There is no default."));
        if (!confirmedEligibility)
            return ServiceResult<RuntimeSettingsView>.Fail(new GuardFailure(RuntimeSettingsGuards.Confirm, "Confirm that you have checked that your organisation may use this licence tier before saving."));
        var current = store.Current;
        if (string.Equals(current.PdfLicense, chosen, StringComparison.Ordinal)) return ServiceResult<RuntimeSettingsView>.Ok(await GetAsync(ct));   // already so: nothing to write, nothing to audit

        var stamp = Now.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        return await WriteAsync(actor, "RuntimeSettings", "pdf-licence", current.PdfLicense is null ? "LicenceChosen" : "LicenceChanged",
            before: new { tier = current.PdfLicense },
            after: new { tier = chosen, confirmedEligibilityChecked = true, confirmedByUserId = actor.UserId, confirmedAt = stamp },
            apply: Sync(() => { var was = store.Update(s => { s.PdfLicense = chosen; s.PdfLicenseConfirmedByUserId = actor.UserId; s.PdfLicenseConfirmedAt = stamp; }); return () => store.Restore(was); }), ct);
    }

    public async Task<ServiceResult<RuntimeSettingsView>> SetAiProviderAsync(string? provider, Actor actor, CancellationToken ct = default)
    {
        var (_, source) = RuntimeAiProvider.Resolve(config, store);
        if (source == AiProviderSource.Deployment)
            return ServiceResult<RuntimeSettingsView>.Fail(new GuardFailure(RuntimeSettingsGuards.Deployment, "The AI provider is set by the deployment (Ai:Provider), so it cannot be changed here."));
        var chosen = Providers.FirstOrDefault(p => string.Equals(p, provider?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (chosen is null) return ServiceResult<RuntimeSettingsView>.Fail(new GuardFailure(RuntimeSettingsGuards.Provider, $"The AI provider must be one of: {string.Join(", ", Providers)}."));
        var current = store.Current;
        if (string.Equals(RuntimeAiProvider.Resolve(config, store).Name, chosen, StringComparison.Ordinal) && current.AiProvider == chosen) return ServiceResult<RuntimeSettingsView>.Ok(await GetAsync(ct));
        return await WriteAsync(actor, "RuntimeSettings", "ai-provider", "AiProviderChanged", before: new { provider = current.AiProvider }, after: new { provider = chosen },
            apply: Sync(() => { var was = store.Update(s => s.AiProvider = chosen); return () => store.Restore(was); }), ct);
    }

    /// <summary>Saves or replaces the key. The audit row says that it was set, by whom and when; nothing else. 422 RuntimeAiKey for an empty key.</summary>
    public async Task<ServiceResult<RuntimeSettingsView>> SaveAiKeyAsync(string? key, Actor actor, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(key)) return ServiceResult<RuntimeSettingsView>.Fail(new GuardFailure(RuntimeSettingsGuards.Key, "The key is empty"));
        var replaced = await keys.HasKeyAsync(ct);
        var stamp = Now.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        return await WriteAsync(actor, "AiKey", "provider", "Set", before: null, after: new { changed = "Set", replaced },
            apply: async () =>
            {
                var previousKey = await keys.GetKeyAsync(ct);
                var was = store.Current;
                await keys.SetKeyAsync(key, ct);
                try { store.Update(s => { s.AiKeyChangedByUserId = actor.UserId; s.AiKeyChangedAt = stamp; }); }
                catch { await Undo(previousKey, ct); throw; }
                return () => { Undo(previousKey, CancellationToken.None).GetAwaiter().GetResult(); store.Restore(was); };
            }, ct);
    }

    /// <summary>Clears the key (the caller has confirmed). Nothing saved: nothing to clear and nothing audited.</summary>
    public async Task<ServiceResult<RuntimeSettingsView>> ClearAiKeyAsync(Actor actor, CancellationToken ct = default)
    {
        if (!await keys.HasKeyAsync(ct)) return ServiceResult<RuntimeSettingsView>.Ok(await GetAsync(ct));
        var stamp = Now.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        return await WriteAsync(actor, "AiKey", "provider", "Removed", before: null, after: new { changed = "Removed" },
            apply: async () =>
            {
                var previousKey = await keys.GetKeyAsync(ct);
                var was = store.Current;
                await keys.ClearKeyAsync(ct);
                try { store.Update(s => { s.AiKeyChangedByUserId = actor.UserId; s.AiKeyChangedAt = stamp; }); }
                catch { await Undo(previousKey, ct); throw; }
                return () => { Undo(previousKey, CancellationToken.None).GetAwaiter().GetResult(); store.Restore(was); };
            }, ct);
    }

    /// <summary>"Test connection": works, refused (and why) or no key. Read-only, not audited (it changes nothing); the log says that a test was run, never the key.</summary>
    public async Task<AiConnectionResult> TestAiAsync(Actor actor, CancellationToken ct = default)
    {
        var r = await tester.TestAsync(ct);
        log.LogInformation("AI connection test by user {User}: {Outcome}", actor.UserId, r.Outcome);
        return r;
    }

    private async Task Undo(string? previousKey, CancellationToken ct)
    {
        if (previousKey is null) await keys.ClearKeyAsync(ct); else await keys.SetKeyAsync(previousKey, ct);
    }

    private static Func<Task<Action>> Sync(Func<Action> f) => () => Task.FromResult(f());

    private async Task<Dictionary<string, string>> UserNamesAsync(IEnumerable<string?> ids, CancellationToken ct)
    {
        var wanted = ids.Where(i => i is not null).Select(i => i!).Distinct().ToList();
        if (wanted.Count == 0) return [];
        await using var db = await OpenAsync(ct);
        return await db.Set<Users>().AsNoTracking().Where(u => wanted.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.DisplayName, ct);
    }

    /// <summary>The write, then the audit row; if the audit cannot be committed the write is undone. The audit row is host-wide (these are the host's settings, not a workspace's).</summary>
    private async Task<ServiceResult<RuntimeSettingsView>> WriteAsync(Actor actor, string entityType, string entityId, string action, object? before, object? after, Func<Task<Action>> apply, CancellationToken ct)
    {
        using var _ = WorkspaceScope.HostWide();
        Action? undo = null;
        try
        {
            // The write goes first and the audit row after it, in its own transaction: the AI key store (REOS-202) writes its tenant key rows and access log through its own connection, and
            // a transaction here (BEGIN IMMEDIATE) would hold the write lock against it. If the audit row cannot be written the change is put back.
            try { undo = await apply(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log.LogError(ex, "A runtime setting could not be written ({Action})", action);
                return ServiceResult<RuntimeSettingsView>.Fail(new GuardFailure(RuntimeSettingsGuards.Storage, $"The setting could not be saved because the host settings file or key folder is not writable ({ex.GetType().Name}). Nothing was changed."));
            }
            var result = await RunAsync(async db =>
            {
                var row = Audit(db, actor, null, entityType, entityId, action, before, after);
                row.WorkspaceId = null;
                await db.SaveChangesAsync(ct);
                return ServiceResult<bool>.Ok(true);
            }, ct);
            if (!result.IsOk) { undo?.Invoke(); undo = null; return result.Failed<RuntimeSettingsView>(); }
            undo = null;   // committed: keep the write
            log.LogInformation("Runtime setting {Entity}/{Id} {Action} by user {User}", entityType, entityId, action, actor.UserId);   // names the change, never a value that is secret
            return ServiceResult<RuntimeSettingsView>.Ok(await GetAsync(ct));
        }
        catch
        {
            try { undo?.Invoke(); }
            catch (Exception ex) { log.LogError(ex, "A runtime setting could not be put back after its audit row failed ({Action}); check the settings file and the key folder", action); }
            throw;
        }
    }
}
