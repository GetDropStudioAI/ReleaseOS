using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Domain.Sync;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Reminders;
using ReleaseMgmt.Infrastructure.Services;

namespace ReleaseMgmt.Infrastructure.Slack;

public sealed record SlackConnectionView(string Id, string SlackTeamId, string SlackTeamName, string? BotUserId, string Status, string? AnnouncementChannelId, string? AnnouncementChannelName,
    string? StatusChannelId, string? StatusChannelName, int CredentialVersion, DateTime? CredentialsSetAt, DateTime? LastReceivedAt, DateTime? LastSentAt, bool CredentialsStored, int Version);
public sealed record SlackLinkView(string Id, string SlackUserId, string UserId, string? UserName, string VerifiedEmail, string Status, DateTime LinkedAt, DateTime? RevokedAt, DateTime? LastUsedAt, int Version);
public sealed record SlackMessageView(string Id, string Kind, string ChannelName, string? SubjectType, string? SubjectId, string Text, string Status, string? SlackTs, int AttemptCount, string? LastError, string? CreatedByName, DateTime CreatedAt, DateTime? SentAt, int Version);
public sealed record SlackEventView(string Id, string Kind, string? ActionId, string? SlackUserId, string Status, string? Outcome, string? RefusalGuard, string? RunAsName, DateTime ReceivedAt);
public sealed record SlackStateView(bool HostEnabled, SlackConnectionView? Connection, IReadOnlyList<SlackLinkView> Links, IReadOnlyList<SlackMessageView> Messages, IReadOnlyList<SlackEventView> Events);
public sealed record SlackChannelsPatch(string? AnnouncementChannelId, string? AnnouncementChannelName, string? StatusChannelId, string? StatusChannelName);

/// <summary>
/// REOS-173: a workspace's Slack connection. An administrator stores the bot token and signing secret of the workspace's own Slack app (write-only: the audit rows name the Slack workspace and the credential version, never a value; the values
/// live in the per-tenant secret store), ReleaseOS asks Slack who the token belongs to (<c>auth.test</c>) and records the Slack workspace, and the connection stays <b>Disabled</b> until an administrator enables it: a Disabled or Revoked
/// connection sends nothing and answers nothing. Every change writes one AuditEvents row in the transaction that makes it, stamps Version (If-Match gives 409 with the current row), and takes time from the injected clock.
/// </summary>
public sealed class SlackConnectionService(IDbContextFactory<ReleaseDbContext> dbf, TimeProvider time, ISlackWebApi api, ISlackCredentials credentials, SlackOptions options, ILogger<SlackConnectionService> log, IRealtimePublisher? realtime = null)
    : ServiceBase(dbf, time, realtime)
{
    public const string ConnectionEntity = "SlackConnection", LinkEntity = "SlackUserLink";
    private readonly IDbContextFactory<ReleaseDbContext> _dbf = dbf;
    private static string Ws => WorkspaceScope.Current ?? WorkspaceIds.Default;
    private static GuardFailure Bad(string guard, string message) => new(guard, message);

    // ---- views ----------------------------------------------------------------------------------------------------------------------

    private async Task<SlackConnectionView> ViewAsync(SlackConnections c, CancellationToken ct) =>
        new(c.Id, c.SlackTeamId, c.SlackTeamName, c.BotUserId, c.Status, c.AnnouncementChannelId, c.AnnouncementChannelName, c.StatusChannelId, c.StatusChannelName, c.CredentialVersion, c.CredentialsSetAt, c.LastReceivedAt, c.LastSentAt,
            c.Status != SlackStatuses.Revoked && await credentials.ExistsAsync(c.Id, ct), c.Version);

    /// <summary>The workspace's live connection (not Revoked), if any.</summary>
    public static Task<SlackConnections?> LiveAsync(ReleaseDbContext db, CancellationToken ct) =>
        db.Set<SlackConnections>().Where(c => c.Status != SlackStatuses.Revoked).SingleOrDefaultAsync(ct);

    public async Task<SlackStateView> GetStateAsync(CancellationToken ct = default)
    {
        await using var db = await _dbf.CreateDbContextAsync(ct);
        var c = await db.Set<SlackConnections>().AsNoTracking().Where(x => x.Status != SlackStatuses.Revoked).SingleOrDefaultAsync(ct);
        if (c is null) return new(options.Enabled, null, [], [], []);
        var names = await db.Set<Users>().AsNoTracking().ToDictionaryAsync(u => u.Id, u => u.DisplayName, ct);
        var links = await db.Set<SlackUserLinks>().AsNoTracking().Where(l => l.ConnectionId == c.Id).OrderBy(l => l.Status).ThenBy(l => l.LinkedAt).ToListAsync(ct);
        var msgs = await db.Set<SlackMessages>().AsNoTracking().Where(m => m.ConnectionId == c.Id).OrderByDescending(m => m.CreatedAt).ThenByDescending(m => m.Id).Take(25).ToListAsync(ct);
        var evs = await db.Set<SlackEvents>().AsNoTracking().Where(e => e.ConnectionId == c.Id).OrderByDescending(e => e.ReceivedAt).ThenByDescending(e => e.Id).Take(25).ToListAsync(ct);
        return new(options.Enabled, await ViewAsync(c, ct),
            [.. links.Select(l => new SlackLinkView(l.Id, l.SlackUserId, l.UserId, names.GetValueOrDefault(l.UserId), l.VerifiedEmail, l.Status, l.LinkedAt, l.RevokedAt, l.LastUsedAt, l.Version))],
            [.. msgs.Select(m => new SlackMessageView(m.Id, m.Kind, m.ChannelName, m.SubjectType, m.SubjectId, SlackNames.Cut(m.Text, 300), m.Status, m.SlackTs, m.AttemptCount, m.LastError, names.GetValueOrDefault(m.CreatedByUserId), m.CreatedAt, m.SentAt, m.Version))],
            [.. evs.Select(e => new SlackEventView(e.Id, e.Kind, e.ActionId, e.SlackUserId, e.Status, e.Outcome, e.RefusalGuard, e.RunAsUserId is { } r ? names.GetValueOrDefault(r) : null, e.ReceivedAt))]);
    }

    // ---- connecting (write-only credentials) ------------------------------------------------------------------------------------------

    public async Task<ServiceResult<SlackConnectionView>> ConnectAsync(string? botToken, string? signingSecret, Actor actor, CancellationToken ct = default)
    {
        botToken = botToken?.Trim(); signingSecret = signingSecret?.Trim();
        if (string.IsNullOrEmpty(botToken) || !botToken.StartsWith("xoxb-", StringComparison.Ordinal) || botToken.Length is < 20 or > 300 || botToken.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '-')))
            return ServiceResult<SlackConnectionView>.Fail(Bad(SlackGuards.CredentialsInvalid, "Paste the bot token of the Slack app (it starts with xoxb-; Slack shows it under OAuth & Permissions after the app is installed)"));
        if (string.IsNullOrEmpty(signingSecret) || signingSecret.Length is < 16 or > 128 || signingSecret.Any(c => !char.IsAsciiLetterOrDigit(c)))
            return ServiceResult<SlackConnectionView>.Fail(Bad(SlackGuards.CredentialsInvalid, "Paste the signing secret of the Slack app (Basic Information > App Credentials: letters and digits only)"));
        SlackAuthInfo info;
        try { info = await api.AuthTestAsync(botToken, ct); }
        catch (ConnectorException ex) { return ServiceResult<SlackConnectionView>.Fail(Bad(SlackGuards.CredentialsInvalid, "Slack did not accept the bot token: " + ex.Message)); }

        // The secret store writes its own rows (the tenant's key, the access log), so the credentials are stored BEFORE the transaction below, never inside it (SQLite has one writer).
        SlackConnections? live;
        await using (var db = await _dbf.CreateDbContextAsync(ct))
        {
            if (await db.Set<SlackConnections>().IgnoreQueryFilters().AnyAsync(x => x.SlackTeamId == info.TeamId && x.Status != SlackStatuses.Revoked && x.WorkspaceId != Ws, ct))
                return ServiceResult<SlackConnectionView>.Fail(Bad(SlackGuards.AlreadyConnected, "That Slack workspace is already connected to another ReleaseOS workspace"));
            live = await LiveAsync(db, ct);
        }
        if (live is not null && live.SlackTeamId != info.TeamId)
            return ServiceResult<SlackConnectionView>.Fail(Bad(SlackGuards.AlreadyConnected, $"This workspace is connected to the Slack workspace \"{live.SlackTeamName}\"; revoke that connection first to connect another"));
        var id = live?.Id ?? Ids.New();
        await credentials.SetAsync(id, new SlackSecret(botToken, signingSecret), ct);

        var result = await RunAsync<SlackConnectionView>(async db =>
        {
            var now = Now;
            var c = await LiveAsync(db, ct);
            string action; object? before = null;
            if (c is null)
            {
                c = new SlackConnections { Id = id, WorkspaceId = Ws, SlackTeamId = info.TeamId, SlackTeamName = info.TeamName, BotUserId = info.BotUserId, CredentialsSetAt = now, CreatedByUserId = actor.UserId, CreatedAt = now };
                db.Set<SlackConnections>().Add(c); action = "Connect";
            }
            else
            {
                before = new { c.Status, c.CredentialVersion };
                c.SlackTeamName = info.TeamName; c.BotUserId = info.BotUserId; c.CredentialsSetAt = now; c.CredentialVersion++; c.LastChangedByUserId = actor.UserId; c.LastChangedAt = now; c.Version++; action = "Reconnect";
            }
            Audit(db, actor, null, ConnectionEntity, c.Id, action, before, new { slackTeamId = c.SlackTeamId, slackTeam = c.SlackTeamName, botUserId = c.BotUserId, c.Status, c.CredentialVersion });   // never the token or the secret
            await db.SaveChangesAsync(ct);
            return ServiceResult<SlackConnectionView>.Ok(await ViewAsync(c, ct));
        }, ct);
        if (!result.IsOk && live is null) await credentials.ClearAsync(id, ct);   // a connection that was not made keeps no credentials
        return result;
    }

    // ---- enable, disable, revoke ------------------------------------------------------------------------------------------------------

    public async Task<ServiceResult<SlackConnectionView>> EnableAsync(string id, Actor actor, int? expectedVersion, CancellationToken ct = default)
    {
        SlackSecret? secret;
        try { secret = await credentials.GetAsync(id, ct); }
        catch (InvalidOperationException ex) { return ServiceResult<SlackConnectionView>.Fail(Bad(SlackGuards.CredentialsInvalid, ex.Message)); }
        if (secret is null) return ServiceResult<SlackConnectionView>.Fail(Bad(SlackGuards.NotConfigured, "Store the bot token and signing secret first"));
        try { await api.AuthTestAsync(secret.BotToken, ct); }   // enabling is the moment it starts to matter: make sure the token still works
        catch (ConnectorException ex) { return ServiceResult<SlackConnectionView>.Fail(Bad(SlackGuards.CredentialsInvalid, "Slack did not accept the stored bot token: " + ex.Message)); }
        return await MoveAsync(id, SlackStatuses.Active, "Enable", actor, expectedVersion, ct);
    }

    public Task<ServiceResult<SlackConnectionView>> DisableAsync(string id, Actor actor, int? expectedVersion, CancellationToken ct = default) => MoveAsync(id, SlackStatuses.Disabled, "Disable", actor, expectedVersion, ct);

    private Task<ServiceResult<SlackConnectionView>> MoveAsync(string id, string to, string action, Actor actor, int? expectedVersion, CancellationToken ct) =>
        RunAsync<SlackConnectionView>(async db =>
        {
            var c = await db.Set<SlackConnections>().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (c is null) return ServiceResult<SlackConnectionView>.NotFound("Slack connection");
            if (VersionMismatch(expectedVersion, c.Version)) return ServiceResult<SlackConnectionView>.Conflict(await ViewAsync(c, ct));
            if (c.Status == SlackStatuses.Revoked) return ServiceResult<SlackConnectionView>.Fail(Bad(SlackGuards.Disabled, "This connection was revoked; connect again"));
            if (c.Status == to) return ServiceResult<SlackConnectionView>.Ok(await ViewAsync(c, ct));
            var before = new { c.Status };
            var now = Now;
            c.Status = to; c.LastChangedByUserId = actor.UserId; c.LastChangedAt = now; c.Version++;
            Audit(db, actor, null, ConnectionEntity, c.Id, action, before, new { c.Status });
            await db.SaveChangesAsync(ct);
            return ServiceResult<SlackConnectionView>.Ok(await ViewAsync(c, ct));
        }, ct);

    /// <summary>Final: the credentials are removed, the person links are revoked and what was still queued is marked failed (it will never be sent). Also what an <c>app_uninstalled</c> event from Slack does (<paramref name="actor"/> null: the system).</summary>
    public async Task<ServiceResult<SlackConnectionView>> RevokeAsync(string id, Actor? actor, int? expectedVersion, string reason, CancellationToken ct = default)
    {
        var r = await RunAsync<SlackConnectionView>(async db =>
        {
            var c = await db.Set<SlackConnections>().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (c is null) return ServiceResult<SlackConnectionView>.NotFound("Slack connection");
            if (VersionMismatch(expectedVersion, c.Version)) return ServiceResult<SlackConnectionView>.Conflict(await ViewAsync(c, ct));
            if (c.Status == SlackStatuses.Revoked) return ServiceResult<SlackConnectionView>.Ok(await ViewAsync(c, ct));
            var now = Now;
            var before = new { c.Status };
            c.Status = SlackStatuses.Revoked; c.LastChangedByUserId = actor?.UserId; c.LastChangedAt = now; c.Version++;
            await db.SaveChangesAsync(ct);
            var links = await db.Set<SlackUserLinks>().Where(l => l.ConnectionId == c.Id && l.Status == "Active").ToListAsync(ct);
            foreach (var l in links) { l.Status = "Revoked"; l.RevokedAt = now; l.RevokedByUserId = actor?.UserId; l.LastChangedByUserId = actor?.UserId; l.LastChangedAt = now; l.Version++; }
            var queued = await db.Set<SlackMessages>().Where(m => m.ConnectionId == c.Id && m.Status == "Queued").ToListAsync(ct);
            foreach (var m in queued) { m.Status = "Failed"; m.LastError = "The Slack connection was revoked before this was sent"; m.LastChangedByUserId = actor?.UserId; m.LastChangedAt = now; m.Version++; }
            Audit(db, actor, null, ConnectionEntity, c.Id, "Revoke", before, new { c.Status, reason = SlackNames.Cut(reason, 200), linksRevoked = links.Count, messagesFailed = queued.Count });
            await db.SaveChangesAsync(ct);
            return ServiceResult<SlackConnectionView>.Ok(await ViewAsync(c, ct));
        }, ct);
        if (r.IsOk) await credentials.ClearAsync(id, ct);
        return r;
    }

    public Task<ServiceResult<SlackConnectionView>> SetChannelsAsync(string id, SlackChannelsPatch p, Actor actor, int? expectedVersion, CancellationToken ct = default) =>
        RunAsync<SlackConnectionView>(async db =>
        {
            var c = await db.Set<SlackConnections>().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (c is null) return ServiceResult<SlackConnectionView>.NotFound("Slack connection");
            if (VersionMismatch(expectedVersion, c.Version)) return ServiceResult<SlackConnectionView>.Conflict(await ViewAsync(c, ct));
            if (c.Status == SlackStatuses.Revoked) return ServiceResult<SlackConnectionView>.Fail(Bad(SlackGuards.Disabled, "This connection was revoked; connect again"));
            static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim().TrimStart('#');
            var (aId, aName, sId, sName) = (Clean(p.AnnouncementChannelId), Clean(p.AnnouncementChannelName), Clean(p.StatusChannelId), Clean(p.StatusChannelName));
            var f = new List<GuardFailure>();
            if (aId is not null && !SlackNames.IsChannelId(aId)) f.Add(Bad(SlackGuards.ChannelInvalid, "The announcement channel id is Slack's id of the channel (it starts with C or G, for example C0123ABCD), not its name"));
            if (sId is not null && !SlackNames.IsChannelId(sId)) f.Add(Bad(SlackGuards.ChannelInvalid, "The status channel id is Slack's id of the channel (it starts with C or G, for example C0123ABCD), not its name"));
            if ((aId is null) != (aName is null)) f.Add(Bad(SlackGuards.ChannelInvalid, "Give the announcement channel's id and its name, or neither"));
            if ((sId is null) != (sName is null)) f.Add(Bad(SlackGuards.ChannelInvalid, "Give the status channel's id and its name, or neither"));
            if ((aName?.Length ?? 0) > 100 || (sName?.Length ?? 0) > 100) f.Add(Bad(SlackGuards.ChannelInvalid, "A channel name is at most 100 characters"));
            if (f.Count > 0) return ServiceResult<SlackConnectionView>.Fail(f);
            var before = new { c.AnnouncementChannelId, c.AnnouncementChannelName, c.StatusChannelId, c.StatusChannelName };
            c.AnnouncementChannelId = aId; c.AnnouncementChannelName = aName; c.StatusChannelId = sId; c.StatusChannelName = sName;
            c.LastChangedByUserId = actor.UserId; c.LastChangedAt = Now; c.Version++;
            Audit(db, actor, null, ConnectionEntity, c.Id, "SetChannels", before, new { c.AnnouncementChannelId, c.AnnouncementChannelName, c.StatusChannelId, c.StatusChannelName });
            await db.SaveChangesAsync(ct);
            return ServiceResult<SlackConnectionView>.Ok(await ViewAsync(c, ct));
        }, ct);

    // ---- who is who -------------------------------------------------------------------------------------------------------------------

    /// <summary>An administrator vouches for a Slack user: a new Active link to an active member of this workspace (the way back after a link was revoked).</summary>
    public Task<ServiceResult<SlackLinkView>> LinkAsync(string connectionId, string? slackUserId, string? userId, Actor actor, CancellationToken ct = default) =>
        RunAsync<SlackLinkView>(async db =>
        {
            if (!SlackNames.IsUserId(slackUserId)) return ServiceResult<SlackLinkView>.Fail(Bad(SlackGuards.UserNotMapped, "Enter the Slack member id (it starts with U or W, for example U0123ABCD: Slack's profile menu, Copy member ID)"));
            var c = await db.Set<SlackConnections>().SingleOrDefaultAsync(x => x.Id == connectionId, ct);
            if (c is null) return ServiceResult<SlackLinkView>.NotFound("Slack connection");
            if (c.Status == SlackStatuses.Revoked) return ServiceResult<SlackLinkView>.Fail(Bad(SlackGuards.Disabled, "This connection was revoked; connect again"));
            var user = string.IsNullOrWhiteSpace(userId) ? null : await Memberships.Members(db).AsNoTracking().SingleOrDefaultAsync(u => u.Id == userId && u.IsActive && u.TenantId == c.TenantId, ct);
            if (user is null) return ServiceResult<SlackLinkView>.Fail(Bad(SlackGuards.UserNotMapped, "Choose an active member of this workspace"));
            if (await db.Set<SlackUserLinks>().AnyAsync(l => l.ConnectionId == c.Id && l.SlackUserId == slackUserId && l.Status == "Active", ct))
                return ServiceResult<SlackLinkView>.Fail(Bad(SlackGuards.UserNotMapped, "That Slack user is already linked; revoke the link first to change it"));
            var l2 = NewLink(c, slackUserId!, user, Now);
            db.Set<SlackUserLinks>().Add(l2);
            Audit(db, actor, null, LinkEntity, l2.Id, "Link", null, new { slackUserId, userId = user.Id, by = "administrator" });
            await db.SaveChangesAsync(ct);
            return ServiceResult<SlackLinkView>.Ok(new(l2.Id, l2.SlackUserId, l2.UserId, user.DisplayName, l2.VerifiedEmail, l2.Status, l2.LinkedAt, null, null, l2.Version));
        }, ct);

    private static SlackUserLinks NewLink(SlackConnections c, string slackUserId, Users user, DateTime now) =>
        new() { WorkspaceId = c.WorkspaceId, TenantId = c.TenantId, ConnectionId = c.Id, SlackUserId = slackUserId, UserId = user.Id, VerifiedEmail = user.Email.Trim().ToLowerInvariant(), LinkedAt = now };

    /// <summary>The first button or command of a Slack user whose Slack email is a ReleaseOS member's email: the link is made, audited as the person's own (the person is who the verified email says).</summary>
    public Task<ServiceResult<SlackLinkView>> AutoLinkAsync(string connectionId, string slackUserId, Users user, string email, CancellationToken ct = default) =>
        RunAsync<SlackLinkView>(async db =>
        {
            var c = await db.Set<SlackConnections>().SingleOrDefaultAsync(x => x.Id == connectionId, ct);
            if (c is null) return ServiceResult<SlackLinkView>.NotFound("Slack connection");
            var existing = await db.Set<SlackUserLinks>().AsNoTracking().FirstOrDefaultAsync(l => l.ConnectionId == c.Id && l.SlackUserId == slackUserId && l.Status == "Active", ct);
            if (existing is not null) return ServiceResult<SlackLinkView>.Ok(new(existing.Id, existing.SlackUserId, existing.UserId, user.DisplayName, existing.VerifiedEmail, existing.Status, existing.LinkedAt, null, existing.LastUsedAt, existing.Version));
            var l2 = NewLink(c, slackUserId, user, Now);
            l2.VerifiedEmail = email.Trim().ToLowerInvariant();
            db.Set<SlackUserLinks>().Add(l2);
            Audit(db, new Actor(user.Id), null, LinkEntity, l2.Id, "AutoLink", null, new { slackUserId, userId = user.Id, matchedBy = "verified email" });
            await db.SaveChangesAsync(ct);
            return ServiceResult<SlackLinkView>.Ok(new(l2.Id, l2.SlackUserId, l2.UserId, user.DisplayName, l2.VerifiedEmail, l2.Status, l2.LinkedAt, null, null, l2.Version));
        }, ct);

    public Task<ServiceResult<SlackLinkView>> RevokeLinkAsync(string linkId, Actor actor, int? expectedVersion, CancellationToken ct = default) =>
        RunAsync<SlackLinkView>(async db =>
        {
            var l = await db.Set<SlackUserLinks>().SingleOrDefaultAsync(x => x.Id == linkId, ct);
            if (l is null) return ServiceResult<SlackLinkView>.NotFound("Slack link");
            var name = await db.Set<Users>().AsNoTracking().Where(u => u.Id == l.UserId).Select(u => u.DisplayName).SingleOrDefaultAsync(ct);
            SlackLinkView V() => new(l.Id, l.SlackUserId, l.UserId, name, l.VerifiedEmail, l.Status, l.LinkedAt, l.RevokedAt, l.LastUsedAt, l.Version);
            if (VersionMismatch(expectedVersion, l.Version)) return ServiceResult<SlackLinkView>.Conflict(V());
            if (l.Status == "Revoked") return ServiceResult<SlackLinkView>.Ok(V());
            var now = Now;
            l.Status = "Revoked"; l.RevokedAt = now; l.RevokedByUserId = actor.UserId; l.LastChangedByUserId = actor.UserId; l.LastChangedAt = now; l.Version++;
            Audit(db, actor, null, LinkEntity, l.Id, "Revoke", new { status = "Active" }, new { status = "Revoked", l.SlackUserId, l.UserId });
            await db.SaveChangesAsync(ct);
            return ServiceResult<SlackLinkView>.Ok(V());
        }, ct);

    /// <summary>Stamps a link and the connection as used. A heartbeat, not a change: no Version bump and no audit row (the event row is the record).</summary>
    public async Task TouchAsync(string connectionId, string? linkId, bool sent, CancellationToken ct = default)
    {
        try
        {
            await using var db = await _dbf.CreateDbContextAsync(ct);
            var now = Now;
            if (sent) await db.Set<SlackConnections>().Where(c => c.Id == connectionId).ExecuteUpdateAsync(s => s.SetProperty(c => c.LastSentAt, now), ct);
            else await db.Set<SlackConnections>().Where(c => c.Id == connectionId && (c.LastReceivedAt == null || c.LastReceivedAt < now.AddMinutes(-1))).ExecuteUpdateAsync(s => s.SetProperty(c => c.LastReceivedAt, now), ct);
            if (linkId is not null) await db.Set<SlackUserLinks>().Where(l => l.Id == linkId).ExecuteUpdateAsync(s => s.SetProperty(l => l.LastUsedAt, now), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { log.LogWarning(ex, "The Slack heartbeat for {ConnectionId} could not be written", connectionId); }
    }
}
