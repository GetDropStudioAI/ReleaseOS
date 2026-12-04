using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.GitHub;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Reminders;
using ReleaseMgmt.Infrastructure.Services;
using ReleaseMgmt.Infrastructure.Sync;
using ReleaseMgmt.Infrastructure.Webhooks;

namespace ReleaseMgmt.Api.Webhooks;

/// <summary>What the receiver answers: a status, a JSON body, and (429) when to come back. Never carries a secret, a signature or any of the request body.</summary>
public sealed record InboundResponse(int Status, object Body, int? RetryAfterSeconds = null);

/// <summary>
/// REOS-166 (D61): the inbound webhook receiver, <c>POST /api/inbound/v1/{endpointId}</c>. The order is the security argument:
/// (1) an address that keeps failing is refused with no database work; (2) the endpoint is found (an unknown or malformed id is 404 and counts against the address); (3) the signature is verified with a constant-time compare, and for the
/// signed scheme the timestamp window is checked only after the MAC matches; a failure is 401 with one answer for every cause, one deduplicated <c>Webhook/AuthFailed</c> alert whose count rises with each refused request, and a bounded
/// number of audit rows (never one per request, never the body, never the signature); (4) the delivery id is the idempotency key: a repeat is answered 200 and dropped, the same id with another body is 409;
/// (5) the event is mapped (<see cref="InboundMapper"/>) onto the deployment ingest service, the same calls the ingest API makes, so no status is set here (rule 2); (6) the outcome is written with an audit row, and a verified event that cannot
/// be applied is a dead letter that keeps its body, raises an alert and can be replayed (or is retried by the sender's own retry). At-least-once, with an idempotent effect: the deployment is keyed by its external id.
/// </summary>
public sealed class InboundWebhookReceiver(IDbContextFactory<ReleaseDbContext> dbf, TimeProvider time, InboundWebhookOptions options, IInboundWebhookSecrets secrets, InboundLimiter limiter,
    DeploymentService deployments, SyncAlertWriter alerts, ILogger<InboundWebhookReceiver> log, JiraInboundSync jira, GitHubEventSync github, IRealtimePublisher? realtime = null) : ServiceBase(dbf, time, realtime)
{
    private const string EndpointEntity = "InboundWebhookEndpoint", DeliveryEntity = "InboundWebhookDelivery";
    private readonly IDbContextFactory<ReleaseDbContext> _dbf = dbf;
    private readonly TimeProvider _time = time;
    private static readonly TimeSpan HeartbeatEvery = TimeSpan.FromMinutes(1);

    private sealed record EndpointRow(string Id, string WorkspaceId, string Name, string Source, string Status, DateTime? LastReceivedAt);
    private sealed record Applied(string Status, string? Outcome, string? Guard, string? Message);

    private static InboundResponse Refuse(int status, string guard, string message) => new(status, new { guard, message });

    private static bool PlausibleId(string id) => id.Length is > 0 and <= 64 && id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

    private static string Sha(byte[] body) => Convert.ToHexStringLower(SHA256.HashData(body));

    // ---- the request ----------------------------------------------------------------------------------------------------------------

    public async Task<InboundResponse> ReceiveAsync(string endpointId, Func<string, string?> header, byte[] body, string address, CancellationToken ct)
    {
        if (limiter.AddressBlocked(address))
            return new(429, new { guard = InboundGuards.Throttled, message = "Too many refused requests from this address; try again in a minute" }, 60);

        var ep = PlausibleId(endpointId) ? await FindAsync(endpointId, ct) : null;
        if (ep is null)
        {
            limiter.NoteFailure(address);
            log.LogWarning("Inbound webhook for an unknown endpoint from {Address}", address);
            return Refuse(404, InboundGuards.UnknownEndpoint, "There is no webhook receiver at this address");
        }

        using var scope = WorkspaceScope.Enter(ep.WorkspaceId);
        if (ep.Status != "Active") return Refuse(423, InboundGuards.Paused, "This webhook receiver is paused");

        string? secret;
        try { secret = await secrets.GetAsync(ep.Id, ct); }
        catch (InvalidOperationException ex)
        {
            await RaiseAsync(ep, "AuthFailed", "secret", $"Inbound webhook \"{ep.Name}\" cannot verify requests: {ex.Message}", ct);
            return Refuse(503, InboundGuards.SecretUnavailable, "This receiver's secret cannot be read; an administrator must rotate it");
        }
        if (secret is null)
        {
            await RaiseAsync(ep, "AuthFailed", "secret", $"Inbound webhook \"{ep.Name}\" has no secret, so it refuses every request; rotate the secret", ct);
            return Refuse(503, InboundGuards.SecretUnavailable, "This receiver has no secret; an administrator must rotate it");
        }

        var github = InboundSources.UsesHubScheme(ep.Source);   // GitHub and Jira sign the raw body with one MAC and no timestamp (REOS-168: Jira's headers differ)
        var isJira = ep.Source == InboundSources.Jira;
        var deliveryId = isJira ? header(InboundSignature.JiraDeliveryHeader) : github ? header(InboundSignature.GitHubDeliveryHeader) : header(ControlSignature.DeliveryHeader);
        var check = github
            ? InboundSignature.VerifyGitHub(secret, body, header(isJira ? InboundSignature.JiraSignatureHeader : InboundSignature.GitHubSignatureHeader))
            : InboundSignature.VerifySigned(secret, header(ControlSignature.TimestampHeader), deliveryId, body, header(ControlSignature.SignatureHeader), _time.GetUtcNow().ToUnixTimeSeconds(), options.ToleranceSeconds);
        if (check != InboundSignatureResult.Ok)
        {
            limiter.NoteFailure(address);
            return await RefuseSignatureAsync(ep, check, address, ct);
        }

        // From here the sender holds the secret.
        if (!limiter.TryTake(ep.Id, out var retry))
            return new(429, new { guard = InboundGuards.Throttled, message = "This receiver is taking events faster than it accepts them; retry after the pause" }, retry);
        if (deliveryId is null || deliveryId.Length > 128 || deliveryId.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or ':' or '@' or '/' or '=' or '+' or '-')))
            return Refuse(400, InboundGuards.Invalid, "The delivery id header is missing or not 1 to 128 plain characters");
        var hash = Sha(body);
        string text;
        try { text = new System.Text.UTF8Encoding(false, true).GetString(body); }
        catch (ArgumentException) { return Refuse(400, InboundGuards.Invalid, "The body is not valid UTF-8"); }
        var eventType = isJira ? InboundMapper.JiraEventType(text) : EventTypeOf(ep.Source, header);

        await HeartbeatAsync(ep, ct);

        await using var db = await OpenAsync(ct);
        var existing = await db.Set<InboundWebhookDeliveries>().AsNoTracking().SingleOrDefaultAsync(d => d.EndpointId == ep.Id && d.SenderDeliveryId == deliveryId, ct);
        if (existing is not null)
        {
            if (existing.BodySha256 != hash)
            {
                await AuditRefusalAsync(ep, "Conflict", "the delivery id was seen before with a different body", address, ct);
                await RaiseAsync(ep, "Mismatch", "conflict", $"Inbound webhook \"{ep.Name}\" received a delivery id twice with different bodies; a sender must not reuse a delivery id", ct);
                return Refuse(409, InboundGuards.DeliveryConflict, "This delivery id was already received with a different body");
            }
            if (existing.Status != "DeadLetter")
            {
                await db.Set<InboundWebhookDeliveries>().Where(d => d.Id == existing.Id).ExecuteUpdateAsync(s => s.SetProperty(d => d.DuplicateCount, d => d.DuplicateCount + 1), ct);
                return new(200, new { status = "duplicate", deliveryId, result = existing.Status, outcome = existing.Outcome });
            }
            // A dead letter that the sender retries: try again (the cause may be fixed since).
            return await ApplyAndRecordAsync(ep, existing.Id, deliveryId, eventType, hash, body.Length, text, null, ct);
        }
        if (github)
        {
            // GitHub and Jira do not sign their delivery id, so the same signed body under a new delivery id would otherwise look like a new event.
            var again = await db.Set<InboundWebhookDeliveries>().AsNoTracking().AnyAsync(d => d.EndpointId == ep.Id && d.BodySha256 == hash, ct);
            if (again)
            {
                await AuditRefusalAsync(ep, "Replayed", "a body already received was sent again under another delivery id", address, ct);
                await RaiseAsync(ep, "AuthFailed", "replay", $"Inbound webhook \"{ep.Name}\" refused a replayed event (an event already received, sent again under a new delivery id)", ct);
                return Refuse(409, InboundGuards.DeliveryConflict, "This event was already received under another delivery id");
            }
        }
        return await ApplyAndRecordAsync(ep, null, deliveryId, eventType, hash, body.Length, text, null, ct);
    }

    private static string EventTypeOf(string source, Func<string, string?> header)
    {
        var raw = source == InboundSources.GitHub ? header(InboundSignature.GitHubEventHeader) : header(InboundSignature.EventHeader);
        if (string.IsNullOrWhiteSpace(raw)) return source == InboundSources.GitHub ? "unknown" : "deployment";
        raw = raw.Trim();
        return raw.Length <= 100 && raw.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or ':' or '-') ? raw : "unknown";
    }

    // ---- refusing -------------------------------------------------------------------------------------------------------------------

    private async Task<InboundResponse> RefuseSignatureAsync(EndpointRow ep, InboundSignatureResult why, string address, CancellationToken ct)
    {
        var stale = why == InboundSignatureResult.Stale;
        var reason = why.ToString();
        log.LogWarning("Inbound webhook refused: endpoint {EndpointId} ({Source}), {Reason}, from {Address}", ep.Id, ep.Source, reason, address);   // never the signature, never the body
        if (stale)
        {
            await AuditRefusalAsync(ep, "Replayed", "a correctly signed request outside the replay window", address, ct);
            await RaiseAsync(ep, "AuthFailed", "replay", $"Inbound webhook \"{ep.Name}\" refused a signed request outside the {options.ToleranceSeconds}-second replay window (an old request sent again, or a sender whose clock is wrong). Each one is counted on this alert", ct);
            return Refuse(401, InboundGuards.Replayed, $"The request's timestamp is more than {options.ToleranceSeconds} seconds from this server's clock");
        }
        await AuditRefusalAsync(ep, "Rejected", reason, address, ct);
        await RaiseAsync(ep, "AuthFailed", "signature", $"Inbound webhook \"{ep.Name}\" refused requests with a missing or wrong signature. Each refused request is counted on this alert; check the secret the sender uses, or whether someone is forging events", ct);
        return Refuse(401, InboundGuards.SignatureInvalid, "The signature is missing or does not match");
    }

    /// <summary>One audit row for a refusal, at most <c>AuditRejectionsPerMinute</c> a minute for an endpoint: the count is on the alert, so a flood cannot fill the audit log.</summary>
    private async Task AuditRefusalAsync(EndpointRow ep, string action, string reason, string address, CancellationToken ct)
    {
        if (!limiter.Within("audit:" + ep.Id, options.AuditRejectionsPerMinute)) return;
        var r = await RunAsync<bool>(async db =>
        {
            Audit(db, null, null, EndpointEntity, ep.Id, action, null, new { endpoint = ep.Name, ep.Source, reason, remoteAddress = address });
            await db.SaveChangesAsync(ct);
            return ServiceResult<bool>.Ok(true);
        }, ct);
        if (!r.IsOk) log.LogError("An inbound webhook refusal could not be audited for endpoint {EndpointId}", ep.Id);
    }

    private async Task RaiseAsync(EndpointRow ep, string kind, string key, string message, CancellationToken ct)
    {
        if (!limiter.Within("alert:" + ep.Id + ":" + key, options.AlertWritesPerMinute)) return;
        try { await alerts.RaiseAsync("Webhook", kind, $"inbound:{ep.Id}:{key}", message, ct: ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "An inbound webhook alert ({Kind}) could not be raised for endpoint {EndpointId}", kind, ep.Id); }
    }

    // ---- finding, heartbeat ---------------------------------------------------------------------------------------------------------

    private async Task<EndpointRow?> FindAsync(string id, CancellationToken ct)
    {
        using var _ = WorkspaceScope.HostWide();
        await using var db = await OpenAsync(ct);
        return await (from e in db.Set<InboundWebhookEndpoints>().AsNoTracking()
                      join w in db.Set<Workspaces>().AsNoTracking() on e.WorkspaceId equals w.Id
                      where e.Id == id && w.ArchivedAt == null
                      select new EndpointRow(e.Id, e.WorkspaceId, e.Name, e.Source, e.Status, e.LastReceivedAt)).SingleOrDefaultAsync(ct);
    }

    private async Task HeartbeatAsync(EndpointRow ep, CancellationToken ct)
    {
        var now = Now;
        if (ep.LastReceivedAt is { } l && now - l < HeartbeatEvery) return;
        await using var db = await OpenAsync(ct);
        await db.Set<InboundWebhookEndpoints>().Where(e => e.Id == ep.Id).ExecuteUpdateAsync(s => s.SetProperty(e => e.LastReceivedAt, now), ct);
    }

    // ---- applying and recording -----------------------------------------------------------------------------------------------------

    private async Task<InboundResponse> ApplyAndRecordAsync(EndpointRow ep, string? existingId, string deliveryId, string eventType, string hash, long bytes, string text, Actor? actor, CancellationToken ct)
    {
        var applied = await ApplyAsync(ep, eventType, text, ct);
        var recorded = await RecordAsync(ep, existingId, deliveryId, eventType, hash, bytes, text, applied, actor, ct);
        if (!recorded.IsOk && recorded.Failures.Any(f => f.Guard == Guards.DbRule && f.Message.Contains("UNIQUE constraint failed", StringComparison.Ordinal)))
            return new(200, new { status = "duplicate", deliveryId });   // the same delivery id arrived twice at once: the other one recorded it
        if (!recorded.IsOk)
        {
            // The event may well have been applied; the sender's retry will find it already applied (idempotent), so say 503 and let it come again.
            log.LogError("An inbound webhook outcome could not be recorded for endpoint {EndpointId}: {Message}", ep.Id, recorded.Failures.FirstOrDefault()?.Message);
            return Refuse(503, "InboundNotRecorded", "The event could not be recorded; send it again");
        }
        if (applied.Status == "DeadLetter")
        {
            await RaiseDeadLetterAsync(ep, applied, ct);
            return new(422, new { guard = applied.Guard, message = applied.Message, status = "DeadLetter", deliveryId });
        }
        if (applied.Status == "Processed" && existingId is not null) await ResolveIfClearAsync(ep, ct);   // a dead letter was just cleared
        return new(200, new { status = applied.Status == "Processed" ? "processed" : "ignored", deliveryId, outcome = applied.Outcome });
    }

    private static int Rank(string state) => state switch { DeploymentStates.Queued => 0, DeploymentStates.Running or DeploymentStates.Paused => 1, DeploymentStates.Successful or DeploymentStates.Failed => 2, _ => 3 };

    private static string Cut(string? s, int max) => s is null ? "" : s.Length <= max ? s : s[..max];

    private async Task<Applied> ApplyAsync(EndpointRow ep, string eventType, string text, CancellationToken ct)
    {
        var mapped = InboundMapper.Map(ep.Source, eventType, text);
        if (mapped is InboundIgnored ig) return new("Ignored", Cut("Ignored: " + ig.Reason, 200), null, null);
        if (mapped is InboundInvalid iv) return new("DeadLetter", null, InboundGuards.PayloadInvalid, Cut(iv.Message, 500));
        if (mapped is InboundJiraIssueStatus js)
        {
            var done = await jira.ApplyIssueStatusAsync(js.IssueKey, js.Status, ct);
            return done.Links == 0 ? new("Ignored", Cut("Ignored: " + done.Outcome, 200), null, null) : new("Processed", Cut(done.Outcome, 200), null, null);
        }
        if (mapped is InboundGitHubPull or InboundGitHubTag or InboundGitHubRelease)
        {
            var g = await github.ApplyAsync(mapped, ct);
            if (!g.IsOk) return Failure(g);
            return g.Value!.Applied ? new("Processed", Cut(g.Value.Outcome, 200), null, null) : new("Ignored", Cut("Ignored: " + g.Value.Outcome, 200), null, null);
        }
        var a = (InboundDeploymentAction)mapped;
        var key = new IngestPrincipal(null, Cut("inbound:" + ep.Name, 100), ep.WorkspaceId);
        var outcome = a.Summary;
        if (a.Deployment is { } d)
        {
            var r = await deployments.UpsertAsync(d, key, ct);
            if (!r.IsOk && r.Failures.Count > 0 && r.Failures[0] is { Guard: ReleaseModelGuards.IllegalDeploymentTransition } f && f.Items is [var current] && d.State is { } target)
            {
                if (Rank(current) >= Rank(target)) { outcome = $"Deployment {d.ExternalId}: already {current}, not changed (an older event arrived late)"; r = ServiceResult<IngestResult>.Ok(new("", d.ExternalId ?? "", current, 0, false, false)); }
                else if (current == DeploymentStates.Queued && target == DeploymentStates.Successful)
                {
                    // A deployment that finished before anyone said it started: Queued does not jump to Successful, so it passes through Running (two service calls, two audit rows).
                    r = await deployments.UpsertAsync(d with { State = DeploymentStates.Running, FinishedAt = null }, key, ct);
                    if (r.IsOk) r = await deployments.UpsertAsync(d, key, ct);
                }
            }
            if (!r.IsOk) return Failure(r);
        }
        if (a.Events.Count > 0 && a.EventsFor is not null)
        {
            var er = await deployments.AddEventsAsync(a.EventsFor, a.Events, key, ct);
            if (!er.IsOk) return Failure(er);
        }
        return new("Processed", Cut(outcome, 200), null, null);
    }

    private static Applied Failure<T>(ServiceResult<T> r) => r.Kind switch
    {
        ResultKind.NotFound => new("DeadLetter", null, "InboundUnknownDeployment", Cut($"{r.Missing} not found: events need a deployment that exists", 500)),
        ResultKind.GuardFailed when r.Failures.Count > 0 => new("DeadLetter", null, Cut(r.Failures[0].Guard, 60), Cut(r.Failures[0].Message, 500)),
        _ => new("DeadLetter", null, "InboundFailed", "The event could not be applied"),
    };

    private async Task RaiseDeadLetterAsync(EndpointRow ep, Applied a, CancellationToken ct)
    {
        var kind = a.Guard switch
        {
            InboundGuards.PayloadInvalid => "ParseError",
            ReleaseModelGuards.UnknownService or ReleaseModelGuards.UnknownEnvironment or ReleaseModelGuards.UnknownRelease or "InboundUnknownDeployment" => "NotFound",
            _ => "Mismatch",
        };
        await RaiseAsync(ep, kind, "dead-letter:" + kind, $"Inbound webhook \"{ep.Name}\" ({ep.Source}) could not apply an event: {a.Message} It is kept as a dead letter and can be replayed.", ct);
    }

    private async Task ResolveIfClearAsync(EndpointRow ep, CancellationToken ct)
    {
        try
        {
            await using var db = await OpenAsync(ct);
            if (await db.Set<InboundWebhookDeliveries>().AnyAsync(d => d.EndpointId == ep.Id && d.Status == "DeadLetter", ct)) return;
            await alerts.ResolveAsync([("Webhook", "ParseError", $"inbound:{ep.Id}:dead-letter:ParseError"), ("Webhook", "NotFound", $"inbound:{ep.Id}:dead-letter:NotFound"), ("Webhook", "Mismatch", $"inbound:{ep.Id}:dead-letter:Mismatch")], ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "The dead-letter alerts of inbound endpoint {EndpointId} could not be resolved", ep.Id); }
    }

    private Task<ServiceResult<bool>> RecordAsync(EndpointRow ep, string? existingId, string deliveryId, string eventType, string hash, long bytes, string text, Applied a, Actor? actor, CancellationToken ct) =>
        RunAsync(async db =>
        {
            var now = Now;
            var dead = a.Status == "DeadLetter";
            InboundWebhookDeliveries row;
            string action;
            if (existingId is null)
            {
                row = new InboundWebhookDeliveries
                {
                    Id = Ids.New(), EndpointId = ep.Id, WorkspaceId = ep.WorkspaceId, SenderDeliveryId = deliveryId, EventType = eventType, BodySha256 = hash, BodyBytes = bytes, ReceivedAt = now, AttemptCount = 1,
                };
                db.Set<InboundWebhookDeliveries>().Add(row);
                action = dead ? "DeadLetter" : a.Status == "Processed" ? "Process" : "Ignore";
            }
            else
            {
                row = await db.Set<InboundWebhookDeliveries>().SingleAsync(x => x.Id == existingId, ct);
                row.AttemptCount++; row.Version++;
                action = actor is null ? (dead ? "RetryFailed" : "RetryProcessed") : (dead ? "ReplayFailed" : "Replay");
            }
            row.Status = a.Status; row.Outcome = a.Outcome; row.ErrorGuard = a.Guard; row.ErrorMessage = a.Message;
            row.PayloadJson = dead ? text : null; row.ProcessedAt = dead ? null : now;
            Audit(db, actor, null, DeliveryEntity, row.Id, action, null, new { endpoint = ep.Name, ep.Source, eventType, row.SenderDeliveryId, status = a.Status, a.Outcome, a.Guard, row.AttemptCount });   // never the body, never a secret
            await db.SaveChangesAsync(ct);
            return ServiceResult<bool>.Ok(true);
        }, ct);

    // ---- replaying a dead letter (an administrator) ---------------------------------------------------------------------------------

    public async Task<ServiceResult<InboundDeliveryView>> ReplayAsync(string deliveryId, Actor actor, CancellationToken ct = default)
    {
        InboundWebhookDeliveries? d; EndpointRow? ep;
        await using (var db = await OpenAsync(ct))
        {
            d = await db.Set<InboundWebhookDeliveries>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == deliveryId, ct);
            if (d is null) return ServiceResult<InboundDeliveryView>.NotFound("Inbound webhook delivery");
            if (d.Status != "DeadLetter") return ServiceResult<InboundDeliveryView>.Fail(new GuardFailure(InboundGuards.NotReplayable, "Only a dead letter can be replayed; this delivery was handled"));
            var raw = await db.Set<InboundWebhookEndpoints>().AsNoTracking().SingleOrDefaultAsync(e => e.Id == d.EndpointId, ct);
            if (raw is null) return ServiceResult<InboundDeliveryView>.NotFound("Inbound webhook endpoint");
            ep = new EndpointRow(raw.Id, raw.WorkspaceId, raw.Name, raw.Source, raw.Status, raw.LastReceivedAt);
        }
        if (ep.Status != "Active") return ServiceResult<InboundDeliveryView>.Fail(new GuardFailure(InboundGuards.Paused, "Resume the receiver before replaying a delivery"));
        if (d.PayloadJson is null) return ServiceResult<InboundDeliveryView>.Fail(new GuardFailure(InboundGuards.NotReplayable, "The dead letter has no stored body to replay"));
        _ = await ApplyAndRecordAsync(ep, d.Id, d.SenderDeliveryId, d.EventType, d.BodySha256, d.BodyBytes, d.PayloadJson, actor, ct);
        await using var db2 = await OpenAsync(ct);
        var now = await db2.Set<InboundWebhookDeliveries>().AsNoTracking().SingleAsync(x => x.Id == d.Id, ct);
        return ServiceResult<InboundDeliveryView>.Ok(InboundWebhookService.ToView(now, ep.Name));
    }
}
