using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using ReleaseMgmt.Api.Webhooks;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Domain.Sync;
using ReleaseMgmt.Infrastructure.GitHub.Protection;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Reminders;
using ReleaseMgmt.Infrastructure.Services;

namespace ReleaseMgmt.Api.GitHubProtection;

/// <summary>What the receiver answers: a status, a JSON body and, for 429, when to come back. Never carries a secret, a signature or any of the request body.</summary>
public sealed record GitHubProtectionResponse(int Status, object? Body, int? RetryAfterSeconds = null);

/// <summary>
/// REOS-171: the receiver of the protection App's webhook, <c>POST /api/github-protection/v1/{appId}</c>, modelled on the Slack receiver. The order is the security argument: (1) an address that keeps failing is refused with no
/// database work; (2) the App is found (unknown or revoked: 404, counted against the address) and the workspace's <c>deployment-gate</c> module must be on (off: the same 404, as if the route did not exist); (3) the delivery is
/// verified with the App's webhook secret from the per-tenant secret store, <c>X-Hub-Signature-256</c> compared in constant time (a forged or unsigned one is 401, one answer for each cause, one deduplicated alert whose count rises, a bounded number
/// of audit rows); (4) a signed <c>ping</c> is answered even while the App is Disabled (so the address can be proven before enabling) and everything else is ignored while it is Disabled and recorded nowhere; (5) the delivery id
/// (<c>X-GitHub-Delivery</c>) is the idempotency key: GitHub redelivers, a repeat is answered 200 and counted; (6) the decision is made by <see cref="GitHubProtectionDecisionService"/>, which only reads gates.
/// The callback address in the body is never called: the answer goes to the address ReleaseOS builds from the repository and the run.
/// </summary>
public sealed class GitHubProtectionReceiver(IDbContextFactory<ReleaseDbContext> dbf, TimeProvider time, IGitHubProtectionCredentials credentials, IModuleGate modules, InboundLimiter limiter,
    GitHubProtectionService apps, GitHubProtectionDecisionService decisions, SyncAlertWriter alerts, ILogger<GitHubProtectionReceiver> log, IRealtimePublisher? realtime = null) : ServiceBase(dbf, time, realtime)
{
    private readonly IDbContextFactory<ReleaseDbContext> _dbf = dbf;

    private sealed record AppRow(string Id, string WorkspaceId, string TenantId, string Status, long AppId);

    private static GitHubProtectionResponse Refuse(int status, string guard, string message) => new(status, new { guard, message });
    private static bool PlausibleId(string id) => id.Length is > 0 and <= 64 && id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');
    private static bool ValidDelivery(string? k) => k is { Length: > 0 and <= 128 } && k.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or ':' or '@' or '/' or '=' or '+' or '-');
    private static GitHubProtectionResponse Nothing() => Refuse(404, "GitHubProtectionOff", "There is nothing at this address");

    public async Task<GitHubProtectionResponse> ReceiveAsync(string appRowId, Func<string, string?> header, byte[] body, string address, CancellationToken ct)
    {
        if (limiter.AddressBlocked(address)) return new(429, new { guard = "Throttled", message = "Too many refused requests from this address; try again in a minute" }, 60);
        var a = PlausibleId(appRowId) ? await FindAsync(appRowId, ct) : null;
        if (a is null || a.Status == GitHubProtectionStates.AppRevoked || !await modules.IsEnabledAsync(a.WorkspaceId, ModuleKeys.DeploymentGate, ct))
        {
            limiter.NoteFailure(address);
            log.LogWarning("A deployment protection request for an unknown or revoked App, or with the module off, from {Address}", address);
            return Nothing();
        }
        using var tenant = TenantScope.Enter(a.TenantId);
        using var scope = WorkspaceScope.Enter(a.WorkspaceId);

        GitHubProtectionSecret? secret;
        try { secret = await credentials.GetAsync(a.Id, ct); }
        catch (InvalidOperationException ex)
        {
            await RaiseAsync(a, "secret", $"The GitHub protection App cannot verify requests: {ex.Message}", ct);
            return Refuse(503, "GitHubProtectionSecretUnavailable", "The credentials of this App cannot be read; an administrator must enter them again");
        }
        if (secret is null)
        {
            await RaiseAsync(a, "secret", "The GitHub protection App has no credentials, so it refuses every request; enter them again", ct);
            return Refuse(503, "GitHubProtectionSecretUnavailable", "This App has no credentials; an administrator must enter them again");
        }
        var check = GitHubWebhookSignature.Verify(secret.WebhookSecret, body, header(GitHubWebhookSignature.Header));
        if (check != GitHubSignatureResult.Ok)
        {
            limiter.NoteFailure(address);
            return await RefuseSignatureAsync(a, check, address, ct);   // never the signature, never the body
        }
        // From here the sender holds the secret.
        if (!limiter.TryTake("ghprot:" + a.Id, out var retry)) return new(429, new { guard = "Throttled", message = "This App is taking requests faster than it accepts them; retry after the pause" }, retry);
        await apps.TouchAsync(a.Id, decided: false, ct);
        var evt = header("X-GitHub-Event");
        if (evt == "ping") return new(200, new { status = "pong" });
        if (evt != GitHubProtectionDefinition.Event) return new(200, new { status = "ignored", reason = "event" });
        if (a.Status != GitHubProtectionStates.AppActive) return new(200, new { status = "ignored", reason = "disabled" });
        var delivery = header("X-GitHub-Delivery");
        if (!ValidDelivery(delivery)) return Refuse(400, "GitHubProtectionInvalid", "The delivery id is missing or unusual");
        DeploymentRequest? req;
        try
        {
            using var doc = JsonDocument.Parse(new UTF8Encoding(false, true).GetString(body));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return Refuse(400, "GitHubProtectionInvalid", "The body is not what GitHub sends");
            if (doc.RootElement.TryGetProperty("action", out var act) && act.ValueKind == JsonValueKind.String && act.GetString() != "requested") return new(200, new { status = "ignored", reason = "action" });
            req = DeploymentRequestParser.Parse(doc.RootElement, out var problem);
            if (req is null) return Refuse(400, "GitHubProtectionInvalid", "The request cannot be decided: " + problem);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException) { return Refuse(400, "GitHubProtectionInvalid", "The body is not valid JSON in UTF-8"); }
        var o = await decisions.HandleAsync(a.Id, delivery!, req, ct);
        return new(200, new { status = o.Duplicate ? "duplicate" : o.State.ToLowerInvariant(), decisionId = o.DecisionId, callback = o.CallbackStatus });
    }

    private async Task<AppRow?> FindAsync(string id, CancellationToken ct)
    {
        using var _ = WorkspaceScope.HostWide();
        using var t = TenantScope.HostWide();
        await using var db = await OpenAsync(ct);
        return await (from s in db.Set<GitHubProtectionApps>().IgnoreQueryFilters().AsNoTracking()
                      join w in db.Set<Workspaces>().IgnoreQueryFilters().AsNoTracking() on s.WorkspaceId equals w.Id
                      where s.Id == id && w.ArchivedAt == null
                      select new AppRow(s.Id, s.WorkspaceId, s.TenantId, s.Status, s.AppId)).SingleOrDefaultAsync(ct);
    }

    private async Task<GitHubProtectionResponse> RefuseSignatureAsync(AppRow a, GitHubSignatureResult why, string address, CancellationToken ct)
    {
        log.LogWarning("A deployment protection request was refused: App {AppId}, {Reason}, from {Address}", a.Id, why, address);
        if (limiter.Within("ghprot-audit:" + a.Id, 10))
        {
            var r = await RunAsync<bool>(async db =>
            {
                Audit(db, null, null, GitHubProtectionService.AppEntity, a.Id, "Rejected", null, new { reason = why.ToString(), remoteAddress = address });
                await db.SaveChangesAsync(ct);
                return ServiceResult<bool>.Ok(true);
            }, ct);
            if (!r.IsOk) log.LogError("A deployment protection refusal could not be audited for App {AppId}", a.Id);
        }
        await RaiseAsync(a, "signature", "The GitHub protection App refused requests with a missing or wrong signature. Each is counted on this alert; check the webhook secret in ReleaseOS and in the App's settings on GitHub, or whether someone is forging requests", ct);
        return Refuse(401, "GitHubProtectionSignatureInvalid", "The signature is missing or does not match");
    }

    private async Task RaiseAsync(AppRow a, string key, string message, CancellationToken ct)
    {
        if (!limiter.Within("ghprot-alert:" + a.Id + ":" + key, 20)) return;
        try { await alerts.RaiseAsync("Webhook", "AuthFailed", $"github-protection:{a.Id}:{key}", message, ct: ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "A GitHub protection alert ({Key}) could not be raised for App {AppId}", key, a.Id); }
    }
}
