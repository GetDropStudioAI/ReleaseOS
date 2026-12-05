using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Domain.Sync;
using ReleaseMgmt.Infrastructure.JobQueue;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Reminders;
using ReleaseMgmt.Infrastructure.Services;

namespace ReleaseMgmt.Infrastructure.Slack;

/// <summary>What a person asks to be posted. <see cref="ConfirmChannelId"/> is the channel they were shown and confirmed: without it nothing is queued (the server asks first, whatever client calls).</summary>
public sealed record NewSlackMessage(string? Kind, string? Text, string? SubjectType, string? SubjectId, string? ConfirmChannelId);

/// <summary>
/// REOS-173: posting to Slack. Announcements, status posts and approval prompts <b>ask first</b>: the call needs the id of the channel the person confirmed, and answers 422 <c>SlackConfirmationRequired</c> naming the channel until it has it.
/// A message is a <c>SlackMessages</c> row written with its audit row in one transaction and sent by the durable job queue (<c>slack.send</c>, one job per message, idempotent on the message id): a restart, a retry or a second host never
/// posts it twice, a rate limit waits as long as Slack's <c>Retry-After</c>, and a failure that cannot recover is a dead letter with an alert and a live push (rule 8). A Disabled or Revoked connection queues nothing (here and by a database rule).
/// A status post's text is built here from the release (not typed), an approval prompt carries buttons whose action ids are the only ones the receiver honours, and a person's text is made safe for Slack's control sequences.
/// </summary>
public sealed class SlackMessageService(IDbContextFactory<ReleaseDbContext> dbf, TimeProvider time, SlackOptions options, JobQueueService queue, SyncAlertWriter alerts, ILogger<SlackMessageService> log, IRealtimePublisher? realtime = null)
    : ServiceBase(dbf, time, realtime)
{
    public const string Entity = "SlackMessage", JobType = "slack.send";
    private static string Ws => WorkspaceScope.Current ?? WorkspaceIds.Default;
    private static GuardFailure Bad(string guard, string message, IReadOnlyList<string>? items = null) => new(guard, message, items);

    public async Task<ServiceResult<SlackMessageView>> QueueAsync(NewSlackMessage n, Actor actor, CancellationToken ct = default)
    {
        if (!options.Enabled) return ServiceResult<SlackMessageView>.Fail(Bad(SlackGuards.Disabled, "Slack is not switched on for this host (Slack:Enabled)"));
        var kind = n.Kind ?? "";
        if (!SlackKinds.All.Contains(kind)) return ServiceResult<SlackMessageView>.Fail(Bad(SlackGuards.MessageInvalid, "A message is an Announcement, a Status post or an ApprovalPrompt"));
        string tenant = TenantIds.Default;
        var r = await RunAsync<SlackMessageView>(async db =>
        {
            var c = await SlackConnectionService.LiveAsync(db, ct);
            if (c is null || c.Status != SlackStatuses.Active)
                return ServiceResult<SlackMessageView>.Fail(Bad(SlackGuards.Disabled, "Slack is not enabled for this workspace: an administrator connects and enables it under Integrations, Slack. Nothing was queued."));
            var (channelId, channelName) = kind == SlackKinds.Status ? (c.StatusChannelId, c.StatusChannelName) : (c.AnnouncementChannelId, c.AnnouncementChannelName);
            if (channelId is null || channelName is null)
                return ServiceResult<SlackMessageView>.Fail(Bad(SlackGuards.ChannelNotSet, $"No {(kind == SlackKinds.Status ? "status" : "announcement")} channel is set; an administrator chooses it under Integrations, Slack."));
            if (n.ConfirmChannelId != channelId)
                return ServiceResult<SlackMessageView>.Fail(Bad(SlackGuards.ConfirmationRequired, $"This will post to #{channelName} in the Slack workspace {c.SlackTeamName}. Confirm the channel to send it.", [channelId, channelName]));

            string text; string? subjectType = null, subjectId = null;
            switch (kind)
            {
                case SlackKinds.Announcement:
                    if (string.IsNullOrWhiteSpace(n.Text)) return ServiceResult<SlackMessageView>.Fail(Bad(SlackGuards.MessageInvalid, "Write the announcement"));
                    if (n.Text.Trim().Length > 2800) return ServiceResult<SlackMessageView>.Fail(Bad(SlackGuards.MessageInvalid, "An announcement is at most 2,800 characters"));
                    text = SlackNames.Safe(n.Text.Trim());
                    break;
                case SlackKinds.Status:
                    if (n.SubjectType != "Release" || string.IsNullOrWhiteSpace(n.SubjectId)) return ServiceResult<SlackMessageView>.Fail(Bad(SlackGuards.UnknownSubject, "A status post is about one release"));
                    text = await SlackStatusReader.ReleaseAsync(db, n.SubjectId, ct) ?? "";
                    if (text.Length == 0) return ServiceResult<SlackMessageView>.NotFound("release");
                    (subjectType, subjectId) = ("Release", n.SubjectId);
                    break;
                default:
                    var prompt = await PromptTextAsync(db, n.SubjectType, n.SubjectId, ct);
                    if (prompt.Failure is not null) return ServiceResult<SlackMessageView>.Fail(prompt.Failure);
                    text = prompt.Text!; (subjectType, subjectId) = (n.SubjectType, n.SubjectId);
                    break;
            }
            var now = Now;
            tenant = c.TenantId;
            var m = new SlackMessages { WorkspaceId = c.WorkspaceId, TenantId = c.TenantId, ConnectionId = c.Id, Kind = kind, ChannelId = channelId, ChannelName = channelName, SubjectType = subjectType, SubjectId = subjectId, Text = text, CreatedByUserId = actor.UserId, CreatedAt = now };
            db.Set<SlackMessages>().Add(m);
            Audit(db, actor, subjectType == "Release" ? subjectId : null, Entity, m.Id, "Queue", null, new { kind, channel = channelName, channelId, subjectType, subjectId, characters = text.Length, confirmed = true });
            await db.SaveChangesAsync(ct);
            return ServiceResult<SlackMessageView>.Ok(View(m, actor.UserId));
        }, ct);
        if (!r.IsOk) return r;
        try { await queue.EnqueueAsync(tenant, JobType, new { messageId = r.Value!.Id }, key: r.Value.Id, ct: ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The row says Queued but nothing will send it: say so on the row, raise it (rule 8) and tell the caller.
            log.LogError(ex, "The Slack message {MessageId} could not be queued as a job", r.Value!.Id);
            await FailAsync(r.Value.Id, "It could not be queued for sending: " + ex.GetType().Name, ct);
            await RaiseAsync("DeliveryFailed", $"slack:queue:{r.Value.Id}", "A Slack message was saved but could not be queued for sending; it is marked Failed.", ct);
            return ServiceResult<SlackMessageView>.Fail(Bad(SlackGuards.Refused, "The message could not be queued for sending. It is marked Failed; try again."));
        }
        return r;
    }

    private static SlackMessageView View(SlackMessages m, string? createdBy) => new(m.Id, m.Kind, m.ChannelName, m.SubjectType, m.SubjectId, SlackNames.Cut(m.Text, 300), m.Status, m.SlackTs, m.AttemptCount, m.LastError, createdBy, m.CreatedAt, m.SentAt, m.Version);

    private async Task FailAsync(string messageId, string reason, CancellationToken ct) =>
        await RunAsync<bool>(async db =>
        {
            var m = await db.Set<SlackMessages>().SingleOrDefaultAsync(x => x.Id == messageId, ct);
            if (m is null || m.Status != "Queued") return ServiceResult<bool>.Ok(false);
            m.Status = "Failed"; m.LastError = SlackNames.Cut(reason, 500); m.LastChangedAt = Now; m.Version++;
            Audit(db, null, null, Entity, m.Id, "Failed", new { status = "Queued" }, new { status = "Failed", reason = m.LastError });
            await db.SaveChangesAsync(ct);
            return ServiceResult<bool>.Ok(true);
        }, ct);

    private async Task RaiseAsync(string kind, string key, string message, CancellationToken ct)
    {
        try { await alerts.RaiseAsync("Notifications", kind, key, message, null, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "The Slack alert {Key} could not be raised", key); }
    }

    /// <summary>The text of an approval prompt, from the approval or change as it is now. Only something still waiting for a decision gets one.</summary>
    private static async Task<(string? Text, GuardFailure? Failure)> PromptTextAsync(ReleaseDbContext db, string? type, string? id, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(id)) return (null, Bad(SlackGuards.UnknownSubject, "An approval prompt is about one approval or one change"));
        if (type == "Approval")
        {
            var a = await db.Set<Approvals>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (a is null) return (null, Bad(SlackGuards.UnknownSubject, "That approval does not exist in this workspace"));
            if (a.Status != "Pending") return (null, Bad(SlackGuards.UnknownSubject, $"That approval is {a.Status}; only one waiting for a decision gets a prompt"));
            var t = await db.Set<ReleaseTrains>().AsNoTracking().SingleAsync(x => x.Id == a.ReleaseTrainId, ct);
            var e = await db.Set<Environments>().AsNoTracking().SingleAsync(x => x.Id == a.EnvironmentId, ct);
            var seats = await db.Set<ApprovalDecisions>().AsNoTracking().Where(s => s.ApprovalId == a.Id && s.Decision == null).OrderBy(s => s.DueAt).Select(s => s.Label).ToListAsync(ct);
            return ($"Approval needed: {SlackNames.Safe(t.Title)} to {SlackNames.Safe(e.Name)}. Waiting on: {SlackNames.Safe(string.Join(", ", seats))}. Due {a.DueAt:yyyy-MM-dd HH:mm} UTC.", null);
        }
        if (type == "ChangeRequest")
        {
            var c = await db.Set<ChangeRequests>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (c is null) return (null, Bad(SlackGuards.UnknownSubject, "That change does not exist in this workspace"));
            if (c.Status != "Submitted") return (null, Bad(SlackGuards.UnknownSubject, $"That change is {c.Status}; only one waiting for the CAB gets a prompt"));
            return ($"CAB decision needed: {SlackNames.Safe(c.ChangeKey)} {SlackNames.Safe(c.Title)} ({c.ChangeType}, {c.RiskLevel} risk).", null);
        }
        return (null, Bad(SlackGuards.UnknownSubject, "An approval prompt is about an Approval or a ChangeRequest"));
    }

    /// <summary>The Block Kit of a prompt: the text, and buttons whose action ids and values are the only ones the receiver honours. Buttons are labelled; nothing depends on colour.</summary>
    public static JsonArray? BlocksFor(SlackMessages m)
    {
        if (m.Kind != SlackKinds.ApprovalPrompt || m.SubjectId is null) return null;
        static JsonObject Button(string label, string actionId, string value, bool primary) =>
            new() { ["type"] = "button", ["text"] = new JsonObject { ["type"] = "plain_text", ["text"] = label }, ["action_id"] = actionId, ["value"] = value, ["style"] = primary ? "primary" : null };
        var buttons = m.SubjectType == "Approval"
            ? new JsonArray(Button("Approve", SlackActions.ApprovalApprove, m.SubjectId, true), Button("Request changes", SlackActions.ApprovalChanges, m.SubjectId, false))
            : new JsonArray(Button("Approve", SlackActions.ChangeApprove, m.SubjectId, true), Button("Reject", SlackActions.ChangeReject, m.SubjectId, false));
        foreach (var b in buttons.OfType<JsonObject>()) if (b["style"] is null) b.Remove("style");
        return new JsonArray(
            new JsonObject { ["type"] = "section", ["text"] = new JsonObject { ["type"] = "mrkdwn", ["text"] = m.Text } },
            new JsonObject { ["type"] = "actions", ["elements"] = buttons },
            new JsonObject { ["type"] = "context", ["elements"] = new JsonArray(new JsonObject { ["type"] = "mrkdwn", ["text"] = "A button runs the same checks as ReleaseOS, as the person you are in ReleaseOS. This message is not the record: ReleaseOS is." }) });
    }
}

/// <summary>The queue's <c>slack.send</c>: posts one message, once. A rate limit is retried after Slack's Retry-After, a bad token or a channel the bot cannot see is permanent (alert), anything else backs off. Idempotent: a message already Sent is left alone.</summary>
public sealed class SlackSendHandler(IDbContextFactory<ReleaseDbContext> dbf, TimeProvider time, ISlackWebApi api, ISlackCredentials credentials, SlackConnectionService connections, SyncAlertWriter alerts, ILogger<SlackSendHandler> log, IRealtimePublisher? realtime = null)
    : ServiceBase(dbf, time, realtime), IJobHandler
{
    private readonly IDbContextFactory<ReleaseDbContext> _dbf = dbf;
    public string Type => SlackMessageService.JobType;
    private static readonly string[] AlertKinds = ["AuthFailed", "NotFound"];

    public async Task RunAsync(JobContext job, CancellationToken ct)
    {
        var id = job.String("messageId") ?? throw new JobRetryException("The job names no message", permanent: true);
        SlackMessages? m;
        using (TenantScope.HostWide())
        using (WorkspaceScope.HostWide())
        {
            await using var db = await _dbf.CreateDbContextAsync(ct);
            m = await db.Set<SlackMessages>().IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
        }
        if (m is null) throw new JobRetryException("The Slack message no longer exists", permanent: true);
        using var t = TenantScope.Enter(m.TenantId);
        using var w = WorkspaceScope.Enter(m.WorkspaceId);
        if (m.Status == "Sent") return;   // a worker that died after posting and before the job was marked done: the post is not repeated

        SlackConnections? c;
        await using (var db = await _dbf.CreateDbContextAsync(ct)) c = await db.Set<SlackConnections>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == m.ConnectionId, ct);
        if (c is null || c.Status != SlackStatuses.Active)
        {
            await MarkAsync(id, "Failed", "The Slack connection is not active: nothing was sent", null, ct);
            return;   // a disabled connector sends nothing, and it is not a failure to retry
        }
        SlackSecret? secret;
        try { secret = await credentials.GetAsync(c.Id, ct); }
        catch (InvalidOperationException ex) { await AuthFailedAsync(c, id, ex.Message, ct); throw new JobRetryException(ex.Message, permanent: true); }
        if (secret is null) { await AuthFailedAsync(c, id, "No Slack credentials are stored", ct); throw new JobRetryException("No Slack credentials are stored", permanent: true); }

        try
        {
            var ts = await api.PostMessageAsync(secret.BotToken, m.ChannelId, m.Text, SlackMessageService.BlocksFor(m), ct);
            await MarkAsync(id, "Sent", null, ts, ct);
            await connections.TouchAsync(c.Id, null, sent: true, ct);
            await ResolveAsync(c, m, ct);
        }
        catch (ConnectorException ex)
        {
            await MarkAsync(id, "Queued", ex.Message, null, ct);   // one more attempt counted, the reason kept; the queue decides whether and when to try again
            if (ex.Kind == ConnectorErrorKind.Auth) await RaiseAsync("AuthFailed", $"slack:{c.Id}:auth", $"Slack refused the bot token of {c.SlackTeamName}: {ex.Message}", ct);
            else if (ex.Kind == ConnectorErrorKind.NotFound) await RaiseAsync("NotFound", $"slack:{c.Id}:channel:{m.ChannelId}", $"Slack cannot reach #{m.ChannelName}: {ex.Message}", ct);
            throw new JobRetryException(ex.Message, ex.RetryAfter, permanent: ex.Kind is ConnectorErrorKind.Auth or ConnectorErrorKind.NotFound, inner: ex);
        }
    }

    public async Task OnDeadLetterAsync(JobContext job, string reason, CancellationToken ct)
    {
        if (job.String("messageId") is not { } id) return;
        using var _ = TenantScope.Enter(job.TenantId);
        SlackMessages? m;
        using (WorkspaceScope.HostWide())
        {
            await using var db = await _dbf.CreateDbContextAsync(ct);
            m = await db.Set<SlackMessages>().IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
        }
        if (m is null) return;
        using var w = WorkspaceScope.Enter(m.WorkspaceId);
        await MarkAsync(id, "Failed", "Gave up: " + reason, null, ct);
    }

    private async Task AuthFailedAsync(SlackConnections c, string messageId, string why, CancellationToken ct)
    {
        await MarkAsync(messageId, "Queued", why, null, ct);
        await RaiseAsync("AuthFailed", $"slack:{c.Id}:auth", $"Slack credentials of {c.SlackTeamName} cannot be used: {why}", ct);
    }

    private async Task RaiseAsync(string kind, string key, string message, CancellationToken ct)
    {
        try { await alerts.RaiseAsync("Notifications", kind, key, message, null, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "The Slack alert {Key} could not be raised", key); }
    }

    private async Task ResolveAsync(SlackConnections c, SlackMessages m, CancellationToken ct)
    {
        try { await alerts.ResolveAsync([("Notifications", "AuthFailed", $"slack:{c.Id}:auth"), ("Notifications", "NotFound", $"slack:{c.Id}:channel:{m.ChannelId}")], ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "The Slack alerts of {ConnectionId} could not be resolved", c.Id); }
    }

    /// <summary>One service write: the new state of the message, its attempt count, and its audit row, in one transaction. "Queued" with a reason records a failed try.</summary>
    private async Task MarkAsync(string id, string status, string? error, string? ts, CancellationToken ct)
    {
        var r = await RunAsync<bool>(async db =>
        {
            var m = await db.Set<SlackMessages>().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (m is null || m.Status == "Sent") return ServiceResult<bool>.Ok(false);
            var before = new { status = m.Status, m.AttemptCount };
            var now = Now;
            if (status == "Sent") { m.Status = "Sent"; m.SlackTs = ts; m.SentAt = now; m.AttemptCount++; m.LastError = null; }
            else if (status == "Failed") { m.Status = "Failed"; m.LastError = SlackNames.Cut(error ?? "Failed", 500); }
            else { m.Status = "Queued"; m.AttemptCount++; m.LastError = SlackNames.Cut(error, 500); }
            m.LastChangedAt = now; m.Version++;
            Audit(db, null, m.SubjectType == "Release" ? m.SubjectId : null, SlackMessageService.Entity, m.Id, status == "Sent" ? "Sent" : status == "Failed" ? "Failed" : "Attempt", before, new { status = m.Status, m.AttemptCount, slackTs = ts, error = status == "Sent" ? null : m.LastError });
            await db.SaveChangesAsync(ct);
            return ServiceResult<bool>.Ok(true);
        }, ct);
        if (!r.IsOk) log.LogError("The Slack message {MessageId} could not be recorded as {Status}", id, status);
    }
}
