using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using ReleaseMgmt.Api.Webhooks;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Reminders;
using ReleaseMgmt.Infrastructure.Services;
using ReleaseMgmt.Infrastructure.Slack;

namespace ReleaseMgmt.Api.Slack;

/// <summary>What the receiver answers: a status, a JSON body (null: an empty 200 that closes a Slack form) and, for 429, when to come back. Never carries a secret, a signature or any of the request body.</summary>
public sealed record SlackResponse(int Status, object? Body, int? RetryAfterSeconds = null);

/// <summary>
/// REOS-173: the receiver of Slack's three request URLs, <c>POST /api/slack/v1/{connectionId}/events|commands|interactions</c>, modelled on the inbound webhook receiver (REOS-166). The order is the security argument:
/// (1) while <c>Slack:Enabled</c> is off the answer is 404; (2) an address that keeps failing is refused with no database work; (3) the connection is found (unknown or revoked: 404, counted against the address); (4) the request is verified with
/// the connection's signing secret from the per-tenant secret store: the MAC is compared in constant time and the timestamp window judged only after the MAC matches (a replayed request is 401, a forged one 401, one answer for each cause, one deduplicated
/// <c>Webhook/AuthFailed</c> alert whose count rises, and a bounded number of audit rows); (5) a signed <c>url_verification</c> is answered even while the connection is Disabled (so the address can be proven before enabling), everything else
/// is answered with "turned off" and recorded nowhere while it is Disabled; (6) the Slack id of the request (event_id, trigger_id) is the idempotency key: a retry is answered 200 and dropped, the same id with another body is 409; (7) the
/// work is done by <see cref="SlackActionRunner"/>, and (8) the outcome is recorded with an audit row. At-least-once from Slack's side, exactly-once in effect: the services refuse a second decision.
/// </summary>
public sealed class SlackReceiver(IDbContextFactory<ReleaseDbContext> dbf, TimeProvider time, SlackOptions options, ISlackCredentials credentials, ISlackWebApi api, InboundLimiter limiter, SlackConnectionService connections,
    SlackActionRunner runner, SyncAlertWriter alerts, ILogger<SlackReceiver> log, IRealtimePublisher? realtime = null) : ServiceBase(dbf, time, realtime)
{
    private const string EventEntity = "SlackEvent", ConnectionEntity = "SlackConnection";
    private readonly IDbContextFactory<ReleaseDbContext> _dbf = dbf;
    private readonly TimeProvider _time = time;

    private sealed record ConnRow(string Id, string WorkspaceId, string TenantId, string Status, string SlackTeamId, string SlackTeamName);

    private static SlackResponse Refuse(int status, string guard, string message) => new(status, new { guard, message });
    private static bool PlausibleId(string id) => id.Length is > 0 and <= 64 && id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');
    private static string Sha(byte[] body) => Convert.ToHexStringLower(SHA256.HashData(body));
    private static SlackResponse Ephemeral(string text) => new(200, new { response_type = "ephemeral", text });

    public async Task<SlackResponse> ReceiveAsync(string connectionId, string route, Func<string, string?> header, byte[] body, string address, CancellationToken ct)
    {
        if (!options.Enabled) return Refuse(404, "SlackOff", "There is nothing at this address");
        if (route is not ("events" or "commands" or "interactions")) return Refuse(404, "SlackOff", "There is nothing at this address");
        if (limiter.AddressBlocked(address)) return new(429, new { guard = "Throttled", message = "Too many refused requests from this address; try again in a minute" }, 60);

        var c = PlausibleId(connectionId) ? await FindAsync(connectionId, ct) : null;
        if (c is null || c.Status == SlackStatuses.Revoked)
        {
            limiter.NoteFailure(address);
            log.LogWarning("A Slack request for an unknown or revoked connection from {Address}", address);
            return Refuse(404, "SlackOff", "There is nothing at this address");
        }
        using var tenant = TenantScope.Enter(c.TenantId);
        using var scope = WorkspaceScope.Enter(c.WorkspaceId);

        SlackSecret? secret;
        try { secret = await credentials.GetAsync(c.Id, ct); }
        catch (InvalidOperationException ex)
        {
            await RaiseAsync(c, "secret", $"Slack connection \"{c.SlackTeamName}\" cannot verify requests: {ex.Message}", ct);
            return Refuse(503, "SlackSecretUnavailable", "The credentials of this connection cannot be read; an administrator must enter them again");
        }
        if (secret is null)
        {
            await RaiseAsync(c, "secret", $"Slack connection \"{c.SlackTeamName}\" has no credentials, so it refuses every request; enter them again", ct);
            return Refuse(503, "SlackSecretUnavailable", "This connection has no credentials; an administrator must enter them again");
        }
        var check = SlackSignature.Verify(secret.SigningSecret, header(SlackSignature.TimestampHeader), body, header(SlackSignature.SignatureHeader), _time.GetUtcNow().ToUnixTimeSeconds(), options.ToleranceSeconds);
        if (check != SlackSignatureResult.Ok)
        {
            limiter.NoteFailure(address);
            return await RefuseSignatureAsync(c, check, address, ct);   // never the signature, never the body
        }
        // From here the sender holds the secret.
        if (!limiter.TryTake("slack:" + c.Id, out var retry))
            return new(429, new { guard = "Throttled", message = "This connection is taking requests faster than it accepts them; retry after the pause" }, retry);
        string text;
        try { text = new UTF8Encoding(false, true).GetString(body); }
        catch (ArgumentException) { return Refuse(400, "SlackInvalid", "The body is not valid UTF-8"); }
        var hash = Sha(body);

        try
        {
            return route switch
            {
                "events" => await EventAsync(c, text, hash, ct),
                "commands" => await CommandAsync(c, text, hash, ct),
                _ => await InteractionAsync(c, text, hash, ct),
            };
        }
        catch (JsonException) { return Refuse(400, "SlackInvalid", "The body is not what Slack sends"); }
    }

    // ---- the three routes -------------------------------------------------------------------------------------------------------------

    private async Task<SlackResponse> EventAsync(ConnRow c, string text, string hash, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;
        var type = Str(root, "type");
        if (type == "url_verification") return Str(root, "challenge") is { Length: > 0 and <= 500 } ch ? new(200, new { challenge = ch }) : Refuse(400, "SlackInvalid", "The challenge is missing");
        if (c.Status != SlackStatuses.Active) return new(200, new { status = "ignored", reason = "disabled" });
        if (type != "event_callback" || Str(root, "event_id") is not { } eventId) return Refuse(400, "SlackInvalid", "The body is not an event");
        if (Str(root, "team_id") != c.SlackTeamId) return new(200, new { status = "ignored", reason = "team" });
        if (await DuplicateAsync(c, eventId, hash, ct) is { } dup) return dup;
        var evType = Str(root, "event", "type") ?? "unknown";
        if (evType is "app_uninstalled" or "tokens_revoked")
        {
            // Slack says the app is gone: the connection is revoked through its service (credentials removed, links revoked, queued messages failed), audited as the system.
            var r = await connections.RevokeAsync(c.Id, null, null, $"Slack reported {evType}", ct);
            var outcome = r.IsOk ? $"Revoked the connection: Slack reported {evType}" : "Slack reported the app was removed but the connection could not be revoked";
            await RecordAsync(c, eventId, "Event", evType, null, hash, r.IsOk ? "Processed" : "Refused", outcome, r.IsOk ? null : "SlackRevokeFailed", null, ct);
            if (!r.IsOk) await RaiseAsync(c, "revoke", outcome, ct);
            return new(200, new { status = r.IsOk ? "processed" : "failed", eventId });
        }
        if (limiter.Within("slack-ign:" + c.Id, 30)) await RecordAsync(c, eventId, "Event", SlackNames.Cut(evType, 100), null, hash, "Ignored", "Ignored: ReleaseOS does not act on this event", null, null, ct);
        return new(200, new { status = "ignored", eventId });
    }

    private async Task<SlackResponse> CommandAsync(ConnRow c, string text, string hash, CancellationToken ct)
    {
        var form = System.Web.HttpUtility.ParseQueryString(text);
        if (c.Status != SlackStatuses.Active) return Ephemeral("The Slack integration is turned off in ReleaseOS, so nothing was done. An administrator turns it on under Integrations, Slack.");
        var key = form["trigger_id"]; var user = form["user_id"]; var team = form["team_id"]; var command = form["command"];
        if (!ValidKey(key) || !SlackNames.IsUserId(user) || team is null || command is null) return Refuse(400, "SlackInvalid", "The body is not a slash command");
        if (await DuplicateAsync(c, key!, hash, ct) is { } dup) return Ephemeral("That request was already handled.");
        var raw = (form["text"] ?? "").Trim();
        var first = raw.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.ToLowerInvariant() ?? "status";
        var action = first is "status" ? SlackActions.StatusCommand : "help";
        var o = await runner.RunAsync(new(await LoadAsync(c, ct), "Command", user!, team, action, null, null, key, form["response_url"], first == "status" ? raw : ""), ct);
        await RecordAsync(c, key!, "Command", action, user, hash, o.Status, o.Message, o.Guard, o.RunAsUserId, ct);
        return Ephemeral(o.Message);
    }

    private async Task<SlackResponse> InteractionAsync(ConnRow c, string text, string hash, CancellationToken ct)
    {
        var form = System.Web.HttpUtility.ParseQueryString(text);
        if (form["payload"] is not { Length: > 0 } payload) return Refuse(400, "SlackInvalid", "The body is not an interaction");
        using var doc = JsonDocument.Parse(payload);
        var p = doc.RootElement;
        var type = Str(p, "type");
        if (c.Status != SlackStatuses.Active) return type == "view_submission" ? new(200, new { response_action = "errors", errors = new Dictionary<string, string> { [SlackActions.NoteBlock] = "The Slack integration is turned off in ReleaseOS." } }) : Ephemeral("The Slack integration is turned off in ReleaseOS, so nothing was done.");
        var key = Str(p, "trigger_id"); var user = Str(p, "user", "id"); var team = Str(p, "team", "id") ?? Str(p, "user", "team_id");
        if (!ValidKey(key) || !SlackNames.IsUserId(user) || team is null) return Refuse(400, "SlackInvalid", "The body is not an interaction");
        string action, value = ""; string? note = null;
        if (type == "block_actions")
        {
            var a = p.TryGetProperty("actions", out var arr) && arr.ValueKind == JsonValueKind.Array && arr.GetArrayLength() > 0 ? arr[0] : default;
            action = Str(a, "action_id") ?? ""; value = Str(a, "value") ?? "";
        }
        else if (type == "view_submission")
        {
            action = Str(p, "view", "callback_id") ?? ""; value = Str(p, "view", "private_metadata") ?? "";
            note = p.TryGetProperty("view", out var v) && v.TryGetProperty("state", out var st) && st.TryGetProperty("values", out var vals) && vals.TryGetProperty(SlackActions.NoteBlock, out var blk) && blk.TryGetProperty(SlackActions.NoteInput, out var inp) ? Str(inp, "value") : null;
        }
        else return new(200, null);   // a form closed, a shortcut: nothing to do
        if (await DuplicateAsync(c, key!, hash, ct) is { } dup) return type == "view_submission" ? new(200, null) : dup;
        var o = await runner.RunAsync(new(await LoadAsync(c, ct), "Interaction", user!, team, SlackNames.Cut(action, 100), value.Length is > 0 and <= 64 ? value : null, note, key, Str(p, "response_url"), null), ct);
        await RecordAsync(c, key!, "Interaction", SlackNames.Cut(action, 100), user, hash, o.Status, o.Message, o.Guard, o.RunAsUserId, ct);
        if (type == "view_submission")
            return o.ModalError is not null ? new(200, new { response_action = "errors", errors = new Dictionary<string, string> { [SlackActions.NoteBlock] = SlackNames.Cut(o.ModalError, 1000) } })
                 : o.Status == "Processed" ? new(200, null)
                 : new(200, new { response_action = "errors", errors = new Dictionary<string, string> { [SlackActions.NoteBlock] = SlackNames.Cut(o.Message, 1000) } });
        if (Str(p, "response_url") is { } url) await TellAsync(c, url, o.Message, ct);
        return new(200, new { status = o.Status.ToLowerInvariant() });
    }

    // ---- helpers ----------------------------------------------------------------------------------------------------------------------

    private static string? Str(JsonElement e, params string[] path)
    {
        foreach (var name in path) { if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out e)) return null; }
        return e.ValueKind == JsonValueKind.String ? e.GetString() : null;
    }

    private static bool ValidKey(string? k) => k is { Length: > 0 and <= 128 } && k.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or ':' or '-');

    private async Task<SlackConnections> LoadAsync(ConnRow c, CancellationToken ct)
    {
        await using var db = await _dbf.CreateDbContextAsync(ct);
        return await db.Set<SlackConnections>().AsNoTracking().SingleAsync(x => x.Id == c.Id, ct);
    }

    private async Task<ConnRow?> FindAsync(string id, CancellationToken ct)
    {
        using var _ = WorkspaceScope.HostWide();
        using var t = TenantScope.HostWide();
        await using var db = await OpenAsync(ct);
        return await (from s in db.Set<SlackConnections>().IgnoreQueryFilters().AsNoTracking()
                      join w in db.Set<Workspaces>().IgnoreQueryFilters().AsNoTracking() on s.WorkspaceId equals w.Id
                      where s.Id == id && w.ArchivedAt == null
                      select new ConnRow(s.Id, s.WorkspaceId, s.TenantId, s.Status, s.SlackTeamId, s.SlackTeamName)).SingleOrDefaultAsync(ct);
    }

    /// <summary>A key seen before: the same body is a repeat (counted, answered 200, not run again), another body under the same key is a conflict.</summary>
    private async Task<SlackResponse?> DuplicateAsync(ConnRow c, string key, string hash, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        var e = await db.Set<SlackEvents>().AsNoTracking().SingleOrDefaultAsync(x => x.ConnectionId == c.Id && x.EventKey == key, ct);
        if (e is null) return null;
        if (e.BodySha256 != hash)
        {
            await RaiseAsync(c, "conflict", $"Slack connection \"{c.SlackTeamName}\" received a request id twice with different bodies", ct);
            return Refuse(409, "SlackConflict", "This request id was already received with a different body");
        }
        await db.Set<SlackEvents>().Where(x => x.Id == e.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.DuplicateCount, x => x.DuplicateCount + 1), ct);
        return new(200, new { status = "duplicate", result = e.Status, outcome = e.Outcome });
    }

    private async Task RecordAsync(ConnRow c, string key, string kind, string? actionId, string? slackUser, string hash, string status, string? outcome, string? guard, string? runAs, CancellationToken ct)
    {
        var r = await RunAsync<bool>(async db =>
        {
            var row = new SlackEvents { WorkspaceId = c.WorkspaceId, TenantId = c.TenantId, ConnectionId = c.Id, EventKey = key, Kind = kind, ActionId = string.IsNullOrEmpty(actionId) ? null : actionId, SlackUserId = slackUser, BodySha256 = hash, Status = status, Outcome = SlackNames.Cut(outcome, 300), RefusalGuard = status == "Refused" ? SlackNames.Cut(guard ?? SlackGuards.Refused, 60) : null, RunAsUserId = runAs, ReceivedAt = Now };
            db.Set<SlackEvents>().Add(row);
            Audit(db, runAs is null ? null : new Actor(runAs), null, EventEntity, row.Id, status == "Processed" ? "Process" : status == "Refused" ? "Refuse" : "Ignore", null, new { kind, actionId, slackUserId = slackUser, status, outcome = row.Outcome, guard = row.RefusalGuard });   // never the body, never a secret
            await db.SaveChangesAsync(ct);
            return ServiceResult<bool>.Ok(true);
        }, ct);
        if (!r.IsOk && !r.Failures.Any(f => f.Message.Contains("UNIQUE", StringComparison.Ordinal))) log.LogError("A Slack event could not be recorded for connection {ConnectionId}: {Message}", c.Id, r.Failures.FirstOrDefault()?.Message);
    }

    /// <summary>The answer to a button, through the response address (a host on <c>Slack:ResponseHosts</c> only). A failure is logged and alerted: the decision itself is already recorded.</summary>
    private async Task TellAsync(ConnRow c, string url, string message, CancellationToken ct)
    {
        try { await api.RespondAsync(url, message, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning("The answer to a Slack button could not be delivered ({Type})", ex.GetType().Name);
            await RaiseAsync(c, "respond", $"Slack connection \"{c.SlackTeamName}\" could not answer a button press in Slack: {ex.Message}", ct);
        }
    }

    private async Task<SlackResponse> RefuseSignatureAsync(ConnRow c, SlackSignatureResult why, string address, CancellationToken ct)
    {
        log.LogWarning("Slack request refused: connection {ConnectionId}, {Reason}, from {Address}", c.Id, why, address);
        var stale = why == SlackSignatureResult.Stale;
        if (limiter.Within("slack-audit:" + c.Id, 10))
        {
            var r = await RunAsync<bool>(async db =>
            {
                Audit(db, null, null, ConnectionEntity, c.Id, stale ? "Replayed" : "Rejected", null, new { reason = stale ? "a correctly signed request outside the replay window" : why.ToString(), remoteAddress = address });
                await db.SaveChangesAsync(ct);
                return ServiceResult<bool>.Ok(true);
            }, ct);
            if (!r.IsOk) log.LogError("A Slack refusal could not be audited for connection {ConnectionId}", c.Id);
        }
        await RaiseAsync(c, stale ? "replay" : "signature", stale
            ? $"Slack connection \"{c.SlackTeamName}\" refused a signed request outside the {options.ToleranceSeconds}-second replay window (an old request sent again, or a clock that is wrong). Each one is counted on this alert"
            : $"Slack connection \"{c.SlackTeamName}\" refused requests with a missing or wrong signature. Each is counted on this alert; check the signing secret in ReleaseOS and in the Slack app, or whether someone is forging requests", ct);
        return stale ? Refuse(401, "SlackReplayed", $"The request's timestamp is more than {options.ToleranceSeconds} seconds from this server's clock") : Refuse(401, "SlackSignatureInvalid", "The signature is missing or does not match");
    }

    private async Task RaiseAsync(ConnRow c, string key, string message, CancellationToken ct)
    {
        if (!limiter.Within("slack-alert:" + c.Id + ":" + key, 20)) return;
        try { await alerts.RaiseAsync("Webhook", key is "conflict" or "respond" or "revoke" ? "Mismatch" : "AuthFailed", $"slack:{c.Id}:{key}", message, ct: ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "A Slack alert ({Key}) could not be raised for connection {ConnectionId}", key, c.Id); }
    }
}
