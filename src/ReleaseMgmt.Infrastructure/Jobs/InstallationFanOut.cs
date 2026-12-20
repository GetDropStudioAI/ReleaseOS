using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Reminders;

namespace ReleaseMgmt.Infrastructure.JobQueue;

/// <summary>One thing a pass works on (a workspace, or a webhook receiver host) and the external installation it talks to; <see cref="Installation"/> is null when it names none (the connector is not configured).</summary>
public sealed record InstallationUnit(string Unit, string? Installation);

/// <summary>
/// REOS-228: what one integration job type needs to be fanned out per installation. <see cref="Units"/> lists the work and its installation ids (normalised: trimmed, lower-cased); <see cref="RunUnit"/> does the work of one unit
/// (and must be safe to repeat). <see cref="AlertSource"/>/<see cref="AlertKind"/>/<see cref="HostKey"/> are the pass's own host-wide alert; a failure for one installation raises the same source and kind under <c>HostKey:installation</c>.
/// </summary>
public sealed record InstallationPass(string Type, string What, string AlertSource, string AlertKind, string HostKey, Func<CancellationToken, Task<IReadOnlyList<InstallationUnit>>> Units,
    Func<InstallationUnit, CancellationToken, Task> RunUnit, Func<Exception, string>? HostMessage = null);

/// <summary>
/// REOS-228 (Q-201o, Q-228a): runs an integration pass per installation. The scheduled job of a type carries an EMPTY payload and is the fan-out: it queues one job per installation (<c>{"installation":"&lt;id&gt;"}</c>, so
/// <c>Jobs:InstallationMax</c> bites on it), then runs inline the units that name no installation (exactly the old host-wide pass, so a host with no installation behaves as before). A job that names an installation runs only
/// the units of that installation. A failure is isolated: the units of one installation do not stop each other, one installation's job never stops another's, and each failure raises a SyncAlerts row (with its live push) that
/// NAMES the installation, then is rethrown so the queue retries that one job with backoff and dead-letters it (rule 8). A clean pass resolves its own alert.
/// </summary>
public sealed class InstallationFanOut(JobQueueService queue, SyncAlertWriter alerts, IDbContextFactory<ReleaseDbContext> dbf, ILogger<InstallationFanOut> log)
{
    /// <summary>The id as the queue's key sees it: trimmed, lower-cased, null when blank.</summary>
    public static string? Normalise(string? id) { var s = id?.Trim().ToLowerInvariant(); return string.IsNullOrEmpty(s) ? null : s; }

    /// <summary>The host of a connector base URL (the Jira site, the ServiceNow instance), or null when it is blank or not a URL.</summary>
    public static string? HostOf(string? baseUrl) => Uri.TryCreate(baseUrl?.Trim(), UriKind.Absolute, out var u) && !string.IsNullOrEmpty(u.Host) ? Normalise(u.Host) : null;

    public async Task RunAsync(JobContext job, InstallationPass pass, CancellationToken ct)
    {
        var installation = Normalise(job.String(PayloadInstallationKey.Property));
        var units = await pass.Units(ct);
        if (installation is not null) { await RunInstallationAsync(pass, installation, units.Where(u => u.Installation == installation).ToList(), ct); return; }

        Exception? first = null;
        foreach (var id in units.Where(u => u.Installation is not null).Select(u => u.Installation!).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            try { await queue.EnqueueInstallationAsync(pass.Type, id, job.Id, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "The {What} pass could not be queued for installation {Installation}", pass.What, id);
                first ??= ex;
                await RaiseAsync(pass, pass.HostKey + ":" + id, $"The {pass.What} pass could not be queued for installation {id}: {ex.GetType().Name}", ct);
            }
        }
        // Units that name no installation are the old host-wide pass, run here so nothing is left behind.
        var own = units.Where(u => u.Installation is null).ToList();
        Exception? ownFailure = null;
        foreach (var u in own)
        {
            ct.ThrowIfCancellationRequested();
            try { await pass.RunUnit(u, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "The {What} pass failed for {Unit}", pass.What, u.Unit); ownFailure ??= ex; }
        }
        if (ownFailure is null) await ResolveAsync(pass, pass.HostKey, ct);
        else await RaiseAsync(pass, pass.HostKey, pass.HostMessage?.Invoke(ownFailure) ?? $"The {pass.What} pass failed: {ownFailure.GetType().Name}", ct);
        Rethrow(ownFailure ?? first);
    }

    private async Task RunInstallationAsync(InstallationPass pass, string installation, IReadOnlyList<InstallationUnit> units, CancellationToken ct)
    {
        Exception? first = null;
        foreach (var u in units)
        {
            ct.ThrowIfCancellationRequested();
            try { await pass.RunUnit(u, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "The {What} pass failed for installation {Installation} ({Unit})", pass.What, installation, u.Unit); first ??= ex; }
        }
        var key = pass.HostKey + ":" + installation;
        if (first is null) { await ResolveAsync(pass, key, ct); return; }
        await RaiseAsync(pass, key, $"The {pass.What} pass failed for installation {installation}: {first.GetType().Name}", ct);
        Rethrow(first);
    }

    private async Task RaiseAsync(InstallationPass pass, string key, string message, CancellationToken ct)
    {
        try { using (WorkspaceScope.HostWide()) await alerts.RaiseAsync(pass.AlertSource, pass.AlertKind, key, message, ct: ct); }
        catch (Exception inner) when (inner is not OperationCanceledException) { log.LogError(inner, "The {What} failure ({Key}) could not be raised as an alert", pass.What, key); }
    }

    private async Task ResolveAsync(InstallationPass pass, string key, CancellationToken ct)
    {
        using (WorkspaceScope.HostWide()) await alerts.ResolveAsync(pass.AlertSource, pass.AlertKind, key, ct);
    }

    private static void Rethrow(Exception? failure) => DeliveryQueue.Rethrow(failure);

    // ---- where each provider's installation id comes from (Q-201o, Q-228a) ------------------------------------------------------------------

    /// <summary>Every active workspace with the host of its connector's base URL (Jira, ServiceNow). A workspace with no URL is a unit with no installation.</summary>
    public async Task<IReadOnlyList<InstallationUnit>> ByConnectorAsync(string sourceSystem, CancellationToken ct)
    {
        var units = new List<InstallationUnit>();
        foreach (var ws in await WorkspaceLoop.ActiveAsync(dbf, ct))
        {
            using (WorkspaceScope.Enter(ws))
            {
                await using var db = await dbf.CreateDbContextAsync(ct);
                var url = await db.Set<ConnectorState>().AsNoTracking().Where(s => s.SourceSystem == sourceSystem).Select(s => s.BaseUrl).SingleOrDefaultAsync(ct);
                units.Add(new(ws, HostOf(url)));
            }
        }
        return units;
    }

    /// <summary>Every active workspace with the account login of its live (not Removed) GitHub App installation (the first alphabetically when it has several; none when it has none).</summary>
    public async Task<IReadOnlyList<InstallationUnit>> ByGitHubAccountAsync(CancellationToken ct)
    {
        var units = new List<InstallationUnit>();
        foreach (var ws in await WorkspaceLoop.ActiveAsync(dbf, ct))
        {
            using (WorkspaceScope.Enter(ws))
            {
                await using var db = await dbf.CreateDbContextAsync(ct);
                var logins = await db.Set<GitHubInstallations>().AsNoTracking().Where(i => i.Status != "Removed").Select(i => i.AccountLogin).ToListAsync(ct);
                units.Add(new(ws, logins.Select(Normalise).Where(l => l is not null).Order(StringComparer.Ordinal).FirstOrDefault()));
            }
        }
        return units;
    }

    /// <summary>The receiver host of every Active webhook subscription (across workspaces), one unit each; with none, ONE unit with no installation (the old host-wide pass, which then finds nothing to send).</summary>
    public async Task<IReadOnlyList<InstallationUnit>> ByWebhookHostAsync(CancellationToken ct)
    {
        List<string> hosts;
        using (WorkspaceScope.HostWide())
        {
            await using var db = await dbf.CreateDbContextAsync(ct);
            hosts = await db.Set<WebhookSubscriptions>().AsNoTracking().Where(s => s.Status == "Active").Select(s => s.Host).Distinct().ToListAsync(ct);
        }
        var ids = hosts.Select(Normalise).Where(h => h is not null).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        return ids.Count == 0 ? [new("", null)] : [.. ids.Select(h => new InstallationUnit(h!, h))];
    }
}
