using Microsoft.EntityFrameworkCore;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Services;
using ReleaseMgmt.Infrastructure.Webhooks;

namespace ReleaseMgmt.Api.Webhooks;

/// <summary><see cref="Path"/> is the receiver's address on this host (<c>/api/inbound/v1/{id}</c>); the sender needs the host's public name as well, which the screen adds.</summary>
public sealed record InboundEndpointView(string Id, string Name, string Source, string Status, string Path, int SecretVersion, bool HasSecret, string? SecretRotatedAt, string CreatedAt, string? CreatedBy,
    string? LastReceivedAt, int DeadLetters, int Version);
/// <summary>The only time the secret exists outside the sender's own storage: it is shown once, and the database never holds it.</summary>
public sealed record CreatedInboundEndpoint(InboundEndpointView Endpoint, string Secret);
public sealed record InboundDeliveryView(string Id, string EndpointId, string EndpointName, string SenderDeliveryId, string EventType, string Status, string? Outcome, string? ErrorGuard, string? ErrorMessage,
    int AttemptCount, int DuplicateCount, string ReceivedAt, string? ProcessedAt, int Version);
public sealed record InboundDeliveryDetail(InboundDeliveryView Delivery, string? PayloadJson);

/// <summary>
/// REOS-166 (D61): the workspace's inbound webhook endpoints, the Admin screen's service (RTE and Release Manager; the endpoints enforce the policy). Mirror of the outbound subscriptions (<see cref="WebhookSubscriptionService"/>):
/// the HMAC secret is made here, written to a Data Protection file (<see cref="IInboundWebhookSecrets"/>), shown once in the answer to create or rotate and never kept in the database, an audit row or a log. Every change is one
/// transaction with one audit row (rule 3) and a Version bump (If-Match). Pause keeps the endpoint and its log and makes the receiver answer 423; delete removes the endpoint, its delivery record and its secret.
/// </summary>
public sealed class InboundWebhookService(IDbContextFactory<ReleaseDbContext> dbf, TimeProvider time, InboundWebhookOptions options, IInboundWebhookSecrets secrets, IRealtimePublisher? realtime = null) : ServiceBase(dbf, time, realtime)
{
    private const string Entity = "InboundWebhookEndpoint", DeliveryEntity = "InboundWebhookDelivery";
    public const int MaxName = 100;
    public static string PathOf(string id) => "/api/inbound/v1/" + id;

    private static string Iso(DateTime t) => t.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");
    private static string? Iso(DateTime? t) => t is { } v ? Iso(v) : null;

    // ---- endpoints ------------------------------------------------------------------------------------------------------------------

    public async Task<List<InboundEndpointView>> ListAsync(CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        var rows = await db.Set<InboundWebhookEndpoints>().AsNoTracking().OrderBy(e => e.Name).ThenBy(e => e.Id).ToListAsync(ct);
        return await ViewsAsync(db, rows, ct);
    }

    private async Task<List<InboundEndpointView>> ViewsAsync(ReleaseDbContext db, List<InboundWebhookEndpoints> rows, CancellationToken ct)
    {
        var ids = rows.Select(r => r.Id).ToList();
        var dead = await db.Set<InboundWebhookDeliveries>().AsNoTracking().Where(d => ids.Contains(d.EndpointId) && d.Status == "DeadLetter").GroupBy(d => d.EndpointId).Select(g => new { Id = g.Key, N = g.Count() }).ToDictionaryAsync(g => g.Id, g => g.N, ct);
        var userIds = rows.Select(r => r.CreatedByUserId).Distinct().ToList();
        var names = await db.Set<Users>().AsNoTracking().Where(u => userIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.DisplayName, ct);
        var views = new List<InboundEndpointView>();
        foreach (var r in rows)
            views.Add(new(r.Id, r.Name, r.Source, r.Status, PathOf(r.Id), r.SecretVersion, await secrets.ExistsAsync(r.Id, ct), Iso(r.SecretRotatedAt), Iso(r.CreatedAt), names.GetValueOrDefault(r.CreatedByUserId), Iso(r.LastReceivedAt), dead.GetValueOrDefault(r.Id), r.Version));
        return views;
    }

    private async Task<ServiceResult<InboundEndpointView>> ViewResult(ReleaseDbContext db, InboundWebhookEndpoints r, CancellationToken ct) => ServiceResult<InboundEndpointView>.Ok((await ViewsAsync(db, [r], ct))[0]);

    private static object Conflict(InboundWebhookEndpoints e) => new { e.Id, e.Name, e.Source, e.Status, e.Version };
    private static object Snapshot(InboundWebhookEndpoints e) => new { e.Name, e.Source, e.Status, e.SecretVersion };   // never a secret
    private void Stamp(InboundWebhookEndpoints e, Actor actor) { e.LastChangedByUserId = actor.UserId; e.LastChangedAt = Now; e.Version++; }

    private static GuardFailure? CheckName(ref string? name)
    {
        name = (name ?? "").Trim();
        return name.Length is 0 or > MaxName ? new GuardFailure(InboundGuards.Invalid, $"A name is 1 to {MaxName} characters (say what sends to it, e.g. \"GitHub payments\")") : null;
    }

    public Task<ServiceResult<CreatedInboundEndpoint>> CreateAsync(string? name, string? source, Actor actor, CancellationToken ct = default) =>
        RunAsync(async db =>
        {
            if (CheckName(ref name) is { } bad) return ServiceResult<CreatedInboundEndpoint>.Fail(bad);
            if (!InboundSources.IsValid(source)) return ServiceResult<CreatedInboundEndpoint>.Fail(new GuardFailure(InboundGuards.Invalid, $"The source is one of {string.Join(", ", InboundSources.All)}", InboundSources.All));
            if (await db.Set<InboundWebhookEndpoints>().CountAsync(ct) >= options.MaxPerWorkspace)
                return ServiceResult<CreatedInboundEndpoint>.Fail(new GuardFailure(InboundGuards.TooMany, $"A workspace has at most {options.MaxPerWorkspace} inbound webhook endpoints; delete one first"));
            if (await db.Set<InboundWebhookEndpoints>().AnyAsync(e => e.Name == name, ct))
                return ServiceResult<CreatedInboundEndpoint>.Fail(new GuardFailure(InboundGuards.DuplicateName, "An endpoint with this name already exists in this workspace"));
            var now = Now;
            var row = new InboundWebhookEndpoints
            {
                Id = Ids.New(), Name = name!, Source = source!, CreatedByUserId = actor.UserId, CreatedAt = now, LastChangedByUserId = actor.UserId, LastChangedAt = now, WorkspaceId = Memberships.WorkspaceOf(db),
            };
            db.Set<InboundWebhookEndpoints>().Add(row);
            Audit(db, actor, null, Entity, row.Id, "Create", null, Snapshot(row));
            var secret = await secrets.RotateAsync(row.Id, ct);
            try { await db.SaveChangesAsync(ct); }
            catch { await secrets.ClearAsync(row.Id, CancellationToken.None); throw; }   // no row, so no secret to keep
            return ServiceResult<CreatedInboundEndpoint>.Ok(new((await ViewsAsync(db, [row], ct))[0], secret));
        }, ct);

    public Task<ServiceResult<InboundEndpointView>> RenameAsync(string id, string? name, Actor actor, int? expectedVersion, CancellationToken ct = default) =>
        RunAsync(async db =>
        {
            var e = await db.Set<InboundWebhookEndpoints>().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (e is null) return ServiceResult<InboundEndpointView>.NotFound("Inbound webhook endpoint");
            if (VersionMismatch(expectedVersion, e.Version)) return ServiceResult<InboundEndpointView>.Conflict(Conflict(e));
            if (CheckName(ref name) is { } bad) return ServiceResult<InboundEndpointView>.Fail(bad);
            if (e.Name == name) return await ViewResult(db, e, ct);
            if (await db.Set<InboundWebhookEndpoints>().AnyAsync(x => x.Name == name && x.Id != id, ct))
                return ServiceResult<InboundEndpointView>.Fail(new GuardFailure(InboundGuards.DuplicateName, "An endpoint with this name already exists in this workspace"));
            var before = Snapshot(e);
            e.Name = name!;
            Stamp(e, actor);
            Audit(db, actor, null, Entity, e.Id, "Update", before, Snapshot(e));
            await db.SaveChangesAsync(ct);
            return await ViewResult(db, e, ct);
        }, ct);

    public Task<ServiceResult<InboundEndpointView>> PauseAsync(string id, Actor actor, int? expectedVersion, CancellationToken ct = default) => SetStatusAsync(id, "Paused", actor, expectedVersion, ct);
    public Task<ServiceResult<InboundEndpointView>> ResumeAsync(string id, Actor actor, int? expectedVersion, CancellationToken ct = default) => SetStatusAsync(id, "Active", actor, expectedVersion, ct);

    private Task<ServiceResult<InboundEndpointView>> SetStatusAsync(string id, string status, Actor actor, int? expectedVersion, CancellationToken ct) =>
        RunAsync(async db =>
        {
            var e = await db.Set<InboundWebhookEndpoints>().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (e is null) return ServiceResult<InboundEndpointView>.NotFound("Inbound webhook endpoint");
            if (VersionMismatch(expectedVersion, e.Version)) return ServiceResult<InboundEndpointView>.Conflict(Conflict(e));
            if (e.Status == status) return await ViewResult(db, e, ct);
            var before = Snapshot(e);
            e.Status = status;
            Stamp(e, actor);
            Audit(db, actor, null, Entity, e.Id, status == "Paused" ? "Pause" : "Resume", before, Snapshot(e));
            await db.SaveChangesAsync(ct);
            return await ViewResult(db, e, ct);
        }, ct);

    /// <summary>A new secret: the old one stops verifying at once. Shown once.</summary>
    public Task<ServiceResult<CreatedInboundEndpoint>> RotateSecretAsync(string id, Actor actor, int? expectedVersion, CancellationToken ct = default) =>
        RunAsync(async db =>
        {
            var e = await db.Set<InboundWebhookEndpoints>().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (e is null) return ServiceResult<CreatedInboundEndpoint>.NotFound("Inbound webhook endpoint");
            if (VersionMismatch(expectedVersion, e.Version)) return ServiceResult<CreatedInboundEndpoint>.Conflict(Conflict(e));
            var before = Snapshot(e);
            string? previous = null;
            try { previous = await secrets.GetAsync(e.Id, ct); } catch (InvalidOperationException) { /* unreadable: that is why it is being rotated */ }
            var secret = await secrets.RotateAsync(e.Id, ct);
            e.SecretVersion++; e.SecretRotatedAt = Now;
            Stamp(e, actor);
            Audit(db, actor, null, Entity, e.Id, "RotateSecret", before, Snapshot(e));   // the version, never the secret
            try { await db.SaveChangesAsync(ct); }
            catch { if (previous is not null) await secrets.SetAsync(e.Id, previous, CancellationToken.None); throw; }
            return ServiceResult<CreatedInboundEndpoint>.Ok(new((await ViewsAsync(db, [e], ct))[0], secret));
        }, ct);

    public async Task<ServiceResult<InboundEndpointView>> DeleteAsync(string id, Actor actor, int? expectedVersion, CancellationToken ct = default)
    {
        var r = await RunAsync(async db =>
        {
            var e = await db.Set<InboundWebhookEndpoints>().SingleOrDefaultAsync(x => x.Id == id, ct);
            if (e is null) return ServiceResult<InboundEndpointView>.NotFound("Inbound webhook endpoint");
            if (VersionMismatch(expectedVersion, e.Version)) return ServiceResult<InboundEndpointView>.Conflict(Conflict(e));
            var view = (await ViewsAsync(db, [e], ct))[0];
            var deliveries = await db.Set<InboundWebhookDeliveries>().CountAsync(d => d.EndpointId == id, ct);
            Audit(db, actor, null, Entity, e.Id, "Delete", Snapshot(e), new { deleted = true, deliveriesRemoved = deliveries });
            db.Set<InboundWebhookEndpoints>().Remove(e);   // the schema cascades to its deliveries
            await db.SaveChangesAsync(ct);
            return ServiceResult<InboundEndpointView>.Ok(view);
        }, ct);
        if (r.IsOk) await secrets.ClearAsync(id, ct);
        return r;
    }

    // ---- the delivery record --------------------------------------------------------------------------------------------------------

    public static InboundDeliveryView ToView(InboundWebhookDeliveries d, string endpointName) =>
        new(d.Id, d.EndpointId, endpointName, d.SenderDeliveryId, d.EventType, d.Status, d.Outcome, d.ErrorGuard, d.ErrorMessage, d.AttemptCount, d.DuplicateCount, Iso(d.ReceivedAt), Iso(d.ProcessedAt), d.Version);

    public async Task<List<InboundDeliveryView>> ListDeliveriesAsync(string? endpointId, string? status, int take = 100, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        var q = db.Set<InboundWebhookDeliveries>().AsNoTracking().AsQueryable();
        if (!string.IsNullOrEmpty(endpointId)) q = q.Where(d => d.EndpointId == endpointId);
        if (!string.IsNullOrEmpty(status)) q = q.Where(d => d.Status == status);
        var rows = await q.OrderByDescending(d => d.ReceivedAt).ThenByDescending(d => d.Id).Take(Math.Clamp(take, 1, 500)).ToListAsync(ct);
        var ids = rows.Select(r => r.EndpointId).Distinct().ToList();
        var names = await db.Set<InboundWebhookEndpoints>().AsNoTracking().Where(e => ids.Contains(e.Id)).ToDictionaryAsync(e => e.Id, e => e.Name, ct);
        return [.. rows.Select(d => ToView(d, names.GetValueOrDefault(d.EndpointId) ?? "(deleted)"))];
    }

    public async Task<InboundDeliveryDetail?> GetDeliveryAsync(string id, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        var d = await db.Set<InboundWebhookDeliveries>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
        if (d is null) return null;
        var name = await db.Set<InboundWebhookEndpoints>().AsNoTracking().Where(e => e.Id == d.EndpointId).Select(e => e.Name).SingleOrDefaultAsync(ct) ?? "(deleted)";
        return new(ToView(d, name), d.PayloadJson);
    }

    /// <summary>Deletes handled deliveries older than the retention, and dead letters older than the dead-letter retention, in the current workspace. One audit row says how many. Returns the count.</summary>
    public async Task<int> PruneAsync(CancellationToken ct = default)
    {
        var removed = 0;
        var r = await RunAsync(async db =>
        {
            var handled = Now.AddDays(-options.RetentionDays); var dead = Now.AddDays(-options.DeadLetterRetentionDays);
            var a = await db.Set<InboundWebhookDeliveries>().Where(d => d.Status != "DeadLetter" && d.ReceivedAt < handled).ExecuteDeleteAsync(ct);
            var b = await db.Set<InboundWebhookDeliveries>().Where(d => d.Status == "DeadLetter" && d.ReceivedAt < dead).ExecuteDeleteAsync(ct);
            removed = a + b;
            if (removed > 0)
            {
                Audit(db, null, null, DeliveryEntity, "retention", "Pruned", null, new { handled = a, deadLetters = b, handledOlderThanDays = options.RetentionDays, deadLettersOlderThanDays = options.DeadLetterRetentionDays });
                await db.SaveChangesAsync(ct);
            }
            return ServiceResult<int>.Ok(removed);
        }, ct);
        if (!r.IsOk) throw new InvalidOperationException("Could not prune the inbound webhook record: " + (r.Failures.Count > 0 ? r.Failures[0].Message : r.Missing));
        return removed;
    }
}
