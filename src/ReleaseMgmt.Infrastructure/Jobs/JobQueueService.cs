using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ReleaseMgmt.Domain.Common;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Persistence;
using ReleaseMgmt.Infrastructure.Reminders;
using ReleaseMgmt.Infrastructure.Services;

namespace ReleaseMgmt.Infrastructure.JobQueue;

public static class JobGuards
{
    public const string Role = "JobRole", State = "JobState";
}

/// <summary>A job as the operations screen shows it. No payload: it is for the handler, and a screen has no use for it.</summary>
public sealed record JobView(string Id, string Type, string Status, int Priority, DateTime RunAt, int AttemptCount, int MaxAttempts, string? LeaseOwner, DateTime? LeaseExpiresAt, DateTime? StartedAt, DateTime? FinishedAt,
    string? LastError, DateTime CreatedAt, int Version, string TenantId, string? IdempotencyKey);

public sealed record JobTypeCount(string Type, int Queued, int Running, int Retrying, int DeadLetter);

/// <summary>Queue depth for the operations screen: counts by state, the age of the oldest job still waiting (seconds, from the injected clock), and a row per type.</summary>
public sealed record JobSummary(int Queued, int Running, int Retrying, int DeadLetter, int DoneLast24Hours, long? OldestWaitingSeconds, IReadOnlyList<JobTypeCount> Types, DateTime AsOf);

public sealed record ClaimedJob(string Id, string TenantId, string Type, string Payload, int Attempt, int MaxAttempts, DateTime LeaseExpiresAt)
{
    public JobContext Context() => new(Id, TenantId, Type, JsonDocument.Parse(Payload).RootElement.Clone(), Attempt, MaxAttempts);
}

public enum FailOutcome { Lost, Retrying, DeadLetter }

public sealed record ReclaimResult(int Retrying, IReadOnlyList<string> DeadLettered);

/// <summary>
/// REOS-201: the durable job queue (docs/JOB_QUEUE.md). Jobs are rows of <c>Jobs</c>, owned by a tenant. A worker CLAIMS the next job under a lease (one write transaction: BEGIN IMMEDIATE on SQLite; on Postgres an advisory lock plus FOR UPDATE SKIP LOCKED, so two hosts cannot take the same
/// row); a job whose lease runs out (the worker died) is taken back by the next worker that looks (<see cref="ReclaimExpiredAsync"/>) and counts as a used attempt; a failed try is retried with exponential backoff
/// (<see cref="FailAsync"/>, a Retry-After only lengthens it); a job out of attempts becomes a DEAD LETTER that raises a SyncAlerts row and its live push (rule 8), and waits for a person to requeue or discard it.
/// Fairness: among the tenants that have work due, the one served longest ago goes next (a flood from one tenant waits its turn behind everybody else's first job), and each tenant and each job type has a ceiling on
/// jobs running at once, counted across all hosts. Every time comes from the injected <see cref="TimeProvider"/> (rule 4). Dead letters, requeues, discards and lease reclaims write an audit row in the same transaction
/// (rule 3); the high-volume transitions (enqueue, claim, retry, done) are the job row's own history. The worker's outer loop is host-wide (<see cref="TenantScope.HostWide"/>); the person-facing calls run in the request's tenant.
/// </summary>
public sealed class JobQueueService(IDbContextFactory<ReleaseDbContext> dbf, TimeProvider time, JobOptions options, SyncAlertWriter alerts, IServiceProvider services, ILogger<JobQueueService> log,
    IRealtimePublisher? realtime = null) : ServiceBase(dbf, time, realtime)
{
    // Resolved on first use, not at construction: a handler (the queue's own housekeeping) may itself depend on this service.
    private readonly Lazy<Dictionary<string, IJobHandler>> _lazyHandlers = new(() => services.GetServices<IJobHandler>().ToDictionary(h => h.Type, StringComparer.Ordinal));
    private Dictionary<string, IJobHandler> _handlers => _lazyHandlers.Value;
    public JobOptions Options => options;
    private readonly Lazy<Dictionary<string, IJobInstallationKey>> _lazyKeys = new(() => services.GetServices<IJobInstallationKey>().ToDictionary(k => k.Type, StringComparer.Ordinal));
    private Dictionary<string, IJobInstallationKey> InstallationKeys => _lazyKeys.Value;

    /// <summary>The installation a job of this type belongs to, or null (no key registered for the type, or the payload names none). A malformed payload is no installation: the job is not slowed by a quota it cannot be matched to.</summary>
    private static string? InstallationKeyOf(Dictionary<string, IJobInstallationKey> keys, string type, string tenantId, string payload)
    {
        if (!keys.TryGetValue(type, out var k)) return null;
        try { return k.KeyFor(tenantId, JsonDocument.Parse(payload).RootElement); }
        catch (JsonException) { return null; }
    }

    /// <summary>Adds a job in the caller's transaction (it never saves, so the job exists exactly when the change that caused it does). The tenant is left as the context stamps it unless one is given.</summary>
    public static Jobs Add(ReleaseDbContext db, DateTime now, string type, object? payload, string? tenantId = null, string? key = null, DateTime? runAt = null, int maxAttempts = 5, int priority = 0)
    {
        var job = new Jobs
        {
            Type = type, Payload = payload is null ? "{}" : JsonSerializer.Serialize(payload), IdempotencyKey = key, RunAt = runAt ?? now, CreatedAt = now, MaxAttempts = maxAttempts, Priority = priority,
        };
        if (tenantId is not null) job.TenantId = tenantId;
        db.Set<Jobs>().Add(job);
        return job;
    }

    /// <summary>The tenant a workspace belongs to: what a job queued on behalf of a workspace (an export, a mail pass) is owned by.</summary>
    public static async Task<string> TenantOfWorkspaceAsync(ReleaseDbContext db, string workspaceId, CancellationToken ct) =>
        await db.Set<Workspaces>().IgnoreQueryFilters().AsNoTracking().Where(w => w.Id == workspaceId).Select(w => w.TenantId).SingleOrDefaultAsync(ct) ?? TenantIds.Default;

    private static Task<T> HostWide<T>(Func<Task<T>> body) { using (TenantScope.HostWide()) using (WorkspaceScope.HostWide()) return body(); }

    // ---- enqueue ---------------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Queues a job for a tenant. With an idempotency key, a job of that tenant and type with the same key is returned instead of a second one (a schedule's slot, an export's id). Returns the job and whether it is new.
    /// </summary>
    public Task<(JobView Job, bool Created)> EnqueueAsync(string tenantId, string type, object? payload, string? key = null, DateTime? runAt = null, int? maxAttempts = null, int priority = 0, CancellationToken ct = default) =>
        HostWide(async () =>
        {
            var r = await RunAsync(async db => ServiceResult<(JobView, bool)>.Ok(await EnqueueInAsync(db, tenantId, type, payload, key, runAt, maxAttempts, priority, ct)), ct);
            return r.IsOk ? r.Value : throw new InvalidOperationException("Could not queue the job: " + Describe(r));
        });

    private async Task<(JobView, bool)> EnqueueInAsync(ReleaseDbContext db, string tenantId, string type, object? payload, string? key, DateTime? runAt, int? maxAttempts, int priority, CancellationToken ct)
    {
        if (key is not null && await db.Set<Jobs>().SingleOrDefaultAsync(j => j.TenantId == tenantId && j.Type == type && j.IdempotencyKey == key, ct) is { } existing) return (View(existing), false);
        var job = Add(db, Now, type, payload, tenantId, key, runAt?.ToUniversalTime(), maxAttempts ?? options.DefaultMaxAttempts, priority);
        await db.SaveChangesAsync(ct);
        return (View(job), true);
    }

    /// <summary>
    /// REOS-228: queues the pass of ONE installation (payload <c>{"installation":"&lt;id&gt;"}</c>, default tenant, host-wide work) for the fan-out job <paramref name="fanOutJobId"/>. Not queued again while a job for that installation is
    /// still waiting, running or retrying (a slow installation skips a slot instead of piling up), and a retried fan-out never queues the same installation twice (key <c>inst:&lt;id&gt;@&lt;fan-out job&gt;</c>; it does not start with the
    /// schedule's name, so it never counts as the schedule's own overrun). Returns whether a job was queued.
    /// </summary>
    public Task<bool> EnqueueInstallationAsync(string type, string installation, string fanOutJobId, CancellationToken ct = default) => HostWide(async () =>
    {
        var payload = new Dictionary<string, string> { [PayloadInstallationKey.Property] = installation };
        var json = JsonSerializer.Serialize(payload);
        var key = $"inst:{installation}@{fanOutJobId}";
        var r = await RunAsync(async db =>
        {
            if (await db.Set<Jobs>().AnyAsync(j => j.TenantId == TenantIds.Default && j.Type == type && (j.IdempotencyKey == key || (j.Payload == json && (j.Status == "Queued" || j.Status == "Retrying" || j.Status == "Running"))), ct))
                return ServiceResult<bool>.Ok(false);
            Add(db, Now, type, payload, TenantIds.Default, key, null, options.DefaultMaxAttempts);
            await db.SaveChangesAsync(ct);
            return ServiceResult<bool>.Ok(true);
        }, ct);
        return r.IsOk ? r.Value : throw new InvalidOperationException("Could not queue the installation's job: " + Describe(r));
    });

    // ---- schedules -------------------------------------------------------------------------------------------------------------------------

    /// <summary>Makes sure the schedule exists with this interval and payload (a changed interval or payload is written; its next slot is kept). Called at start by whatever owns the work.</summary>
    public Task EnsureScheduleAsync(string tenantId, string name, string type, TimeSpan interval, object? payload = null, CancellationToken ct = default) =>
        HostWide(async () =>
        {
            var json = payload is null ? "{}" : JsonSerializer.Serialize(payload);
            var seconds = (int)Math.Max(1, Math.Round(interval.TotalSeconds));
            var r = await RunAsync(async db =>
            {
                var s = await db.Set<JobSchedules>().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Name == name, ct);
                if (s is null) db.Set<JobSchedules>().Add(new JobSchedules { TenantId = tenantId, Name = name, Type = type, Payload = json, IntervalSeconds = seconds, NextRunAt = Now, CreatedAt = Now });
                else if (s.Type != type || s.Payload != json || s.IntervalSeconds != seconds) { s.Type = type; s.Payload = json; s.IntervalSeconds = seconds; s.Version++; }
                await db.SaveChangesAsync(ct);
                return ServiceResult<bool>.Ok(true);
            }, ct);
            if (!r.IsOk) throw new InvalidOperationException("Could not save the schedule: " + Describe(r));
            return true;
        });

    /// <summary>
    /// Turns every due schedule's slot into ONE job, however many hosts are running. In one transaction per schedule the slot is taken by a compare-and-set on <c>NextRunAt</c> (only the host that moves it from the slot it read
    /// proceeds) and the job is queued under the key <c>name@slot</c> (a unique index backs it). A schedule is not queued again while its previous job is still waiting, running or retrying (an overrun skips the slot instead of piling
    /// up), and a schedule that was missed for a long time fires once for the slot it reached, then moves to the next future one. Returns how many jobs this call queued.
    /// </summary>
    public Task<int> FireDueSchedulesAsync(CancellationToken ct = default) => HostWide(async () =>
    {
        List<(string Id, DateTime Slot)> due;
        await using (var look = await OpenAsync(ct))
        {
            var now = Now;
            due = (await look.Set<JobSchedules>().AsNoTracking().Where(s => s.Enabled && s.NextRunAt <= now).OrderBy(s => s.NextRunAt).Select(s => new { s.Id, s.NextRunAt }).ToListAsync(ct)).Select(s => (s.Id, s.NextRunAt)).ToList();
        }
        var queued = 0;
        foreach (var (id, slot) in due)
        {
            var r = await RunAsync(async db =>
            {
                var s = await db.Set<JobSchedules>().SingleOrDefaultAsync(x => x.Id == id && x.NextRunAt == slot && x.Enabled, ct);
                if (s is null) return ServiceResult<bool>.Ok(false);   // another host took this slot first
                var now = Now;
                var step = TimeSpan.FromSeconds(s.IntervalSeconds);
                var next = slot + step;
                if (next <= now) next = slot + step * Math.Ceiling((now - slot).TotalSeconds / step.TotalSeconds + (now - slot == TimeSpan.Zero ? 1 : 0));
                if (next <= now) next = now + step;
                var moved = await db.Set<JobSchedules>().Where(x => x.Id == id && x.NextRunAt == slot).ExecuteUpdateAsync(u => u.SetProperty(x => x.NextRunAt, next).SetProperty(x => x.LastEnqueuedAt, now).SetProperty(x => x.Version, x => x.Version + 1), ct);
                if (moved == 0) return ServiceResult<bool>.Ok(false);
                var prefix = s.Name + "@";
                var overrun = await db.Set<Jobs>().AnyAsync(j => j.TenantId == s.TenantId && j.Type == s.Type && j.IdempotencyKey!.StartsWith(prefix) && (j.Status == "Queued" || j.Status == "Retrying" || j.Status == "Running"), ct);
                if (overrun) return ServiceResult<bool>.Ok(false);
                Add(db, now, s.Type, JsonSerializer.Deserialize<JsonElement>(s.Payload), s.TenantId, $"{s.Name}@{slot:yyyy-MM-ddTHH:mm:ssZ}", slot, options.DefaultMaxAttempts);
                await db.SaveChangesAsync(ct);
                return ServiceResult<bool>.Ok(true);
            }, ct);
            if (!r.IsOk) throw new InvalidOperationException("Could not fire a schedule: " + Describe(r));
            if (r.Value) queued++;
        }
        return queued;
    });

    // ---- claim, finish, fail ---------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Takes the next job this worker can run and leases it. Eligible: due, of a type in <paramref name="types"/>, under its type's ceiling and its tenant's ceiling of running jobs (both counted over every host). Choice:
    /// the tenant served longest ago (one never served first), then within it the highest priority, then the oldest. Null when nothing is eligible.
    /// </summary>
    /// <summary>The advisory-lock key of every sequence that must not interleave across hosts on Postgres: a claim (the ceilings are counted over every host) and a reclaim of expired leases (once per job).</summary>
    private const string ClaimLockKey = "releaseos:job-claim";

    public Task<ClaimedJob?> ClaimAsync(string workerId, IReadOnlyCollection<string> types, CancellationToken ct = default) => HostWide(async () =>
    {
        // A read first: the write lock (BEGIN IMMEDIATE) is taken only when something is due, so an idle poll never blocks anybody's write.
        await using (var peek = await OpenAsync(ct))
        {
            var at = Now;
            if (!await peek.Set<Jobs>().AsNoTracking().AnyAsync(j => (j.Status == "Queued" || j.Status == "Retrying") && j.RunAt <= at && types.Contains(j.Type), ct)) return null;
        }
        var r = await RunAsync<ClaimedJob?>(async db =>
        {
            var postgres = db.Database.IsNpgsql();
            // Postgres (REOS-198, Q-201j): READ COMMITTED has no write lock to serialise claims, so the ceilings (counted over every host) are decided under a transaction-scoped advisory lock: two hosts cannot both see
            // "one slot left". The lock is held for the few milliseconds of the claim and released by the commit; it is the Postgres counterpart of SQLite's BEGIN IMMEDIATE. The row itself is then taken with FOR UPDATE SKIP LOCKED.
            await SerializeAsync(db, ClaimLockKey, ct);
            var now = Now;
            var running = await db.Set<Jobs>().AsNoTracking().Where(j => j.Status == "Running").Select(j => new { j.TenantId, j.Type, j.Payload }).ToListAsync(ct);
            var perType = running.GroupBy(x => x.Type).ToDictionary(g => g.Key, g => g.Count());
            var perTenant = running.GroupBy(x => x.TenantId).ToDictionary(g => g.Key, g => g.Count());
            // The ceilings are applied in the query, not to a window of rows afterwards: a tenant at its ceiling (or a type at its own) must not fill the window and hide everybody else's due work (Q-201k).
            var openTypes = types.Where(t => perType.GetValueOrDefault(t) < options.LimitFor(t)).ToList();
            var fullTenants = perTenant.Where(kv => kv.Value >= options.PerTenantMax).Select(kv => kv.Key).ToList();
            if (openTypes.Count == 0) return ServiceResult<ClaimedJob?>.Ok(null);
            var tenants = await db.Set<Jobs>().AsNoTracking().Where(j => (j.Status == "Queued" || j.Status == "Retrying") && j.RunAt <= now && openTypes.Contains(j.Type) && !fullTenants.Contains(j.TenantId))
                .Select(j => j.TenantId).Distinct().ToListAsync(ct);
            if (tenants.Count == 0) return ServiceResult<ClaimedJob?>.Ok(null);
            var served = new Dictionary<string, DateTime?>();
            foreach (var t in tenants)
                served[t] = await db.Set<Jobs>().AsNoTracking().Where(j => j.TenantId == t && j.StartedAt != null).OrderByDescending(j => j.StartedAt).Select(j => j.StartedAt).FirstOrDefaultAsync(ct);
            // Per-installation ceiling (Q-201i): running jobs counted per installation key, across tenants. Only types with a registered key take part.
            var keyed = InstallationKeys;
            var perInstallation = new Dictionary<string, int>(StringComparer.Ordinal);
            if (keyed.Count > 0)
                foreach (var r0 in running)
                    if (InstallationKeyOf(keyed, r0.Type, r0.TenantId, r0.Payload) is { } k0) perInstallation[k0] = perInstallation.GetValueOrDefault(k0) + 1;
            Jobs? job = null;
            // Tenants in fairness order (served longest ago first, never served first); the first with a job the installation ceiling lets through wins. Each tenant's own look is bounded by ClaimWindow, ordered as it will be served.
            foreach (var tenant in served.OrderBy(kv => kv.Value is null ? 0 : 1).ThenBy(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => kv.Key))
            {
                var mine = await db.Set<Jobs>().Where(j => j.TenantId == tenant && (j.Status == "Queued" || j.Status == "Retrying") && j.RunAt <= now && openTypes.Contains(j.Type))
                    .OrderByDescending(j => j.Priority).ThenBy(j => j.RunAt).ThenBy(j => j.Id).Take(options.ClaimWindow).ToListAsync(ct);
                foreach (var candidate in mine.Where(j => keyed.Count == 0 || InstallationKeyOf(keyed, j.Type, j.TenantId, j.Payload) is not { } k || perInstallation.GetValueOrDefault(k) < options.InstallationMax))
                {
                    if (postgres && !await TryLockPostgresAsync(db, candidate, ct)) continue;   // locked by another writer or no longer waiting: the next candidate, never a wait
                    job = candidate;
                    break;
                }
                if (job is not null) break;
            }
            if (job is null) return ServiceResult<ClaimedJob?>.Ok(null);
            job.Status = "Running"; job.AttemptCount++; job.LeaseOwner = workerId; job.LeaseExpiresAt = now + options.Lease; job.StartedAt = now; job.LastChangedAt = now; job.Version++;
            await db.SaveChangesAsync(ct);
            return ServiceResult<ClaimedJob?>.Ok(new ClaimedJob(job.Id, job.TenantId, job.Type, job.Payload, job.AttemptCount, job.MaxAttempts, job.LeaseExpiresAt.Value));
        }, ct);
        return r.IsOk ? r.Value : throw new InvalidOperationException("Could not claim a job: " + Describe(r));
    });

    /// <summary>
    /// Postgres only: takes the row lock on a candidate with <c>FOR UPDATE SKIP LOCKED</c> (a row another transaction is changing is skipped, not waited for) and re-reads the row, because the copy read a moment ago may be stale
    /// under READ COMMITTED. False when the row is locked elsewhere or is no longer waiting (requeued, discarded, claimed): the caller tries the next candidate.
    /// </summary>
    private static async Task<bool> TryLockPostgresAsync(ReleaseDbContext db, Jobs candidate, CancellationToken ct)
    {
        var id = candidate.Id;
        var locked = await db.Database.SqlQuery<string>($"SELECT \"Id\" AS \"Value\" FROM \"Jobs\" WHERE \"Id\" = {id} AND \"Status\" IN ('Queued', 'Retrying') FOR UPDATE SKIP LOCKED").ToListAsync(ct);
        if (locked.Count == 0) return false;
        await db.Entry(candidate).ReloadAsync(ct);
        return candidate.Status is "Queued" or "Retrying";
    }

    /// <summary>Extends the lease of a job this worker still holds. False when it no longer does (the lease ran out and another worker has it): the caller stops.</summary>
    public Task<bool> RenewAsync(string jobId, string workerId, CancellationToken ct = default) => HostWide(async () =>
    {
        await using var db = await OpenAsync(ct);
        var now = Now;
        var n = await db.Set<Jobs>().Where(j => j.Id == jobId && j.Status == "Running" && j.LeaseOwner == workerId).ExecuteUpdateAsync(u => u.SetProperty(j => j.LeaseExpiresAt, now + options.Lease), ct);
        return n == 1;
    });

    /// <summary>Marks a job this worker holds Done. False when the lease was lost meanwhile (nothing is written: the job belongs to whoever has it now).</summary>
    public Task<bool> CompleteAsync(string jobId, string workerId, CancellationToken ct = default) => HostWide(async () =>
    {
        var r = await RunAsync(async db =>
        {
            var now = Now;
            var n = await db.Set<Jobs>().Where(j => j.Id == jobId && j.Status == "Running" && j.LeaseOwner == workerId)
                .ExecuteUpdateAsync(u => u.SetProperty(j => j.Status, "Done").SetProperty(j => j.LeaseOwner, (string?)null).SetProperty(j => j.LeaseExpiresAt, (DateTime?)null).SetProperty(j => j.FinishedAt, now)
                    .SetProperty(j => j.LastError, (string?)null).SetProperty(j => j.NextRetryAfterSeconds, (int?)null).SetProperty(j => j.LastChangedAt, now).SetProperty(j => j.Version, j => j.Version + 1), ct);
            return ServiceResult<bool>.Ok(n == 1);
        }, ct);
        return r.IsOk ? r.Value : throw new InvalidOperationException("Could not mark the job done: " + Describe(r));
    });

    /// <summary>
    /// A try failed. Out of attempts, or <paramref name="permanent"/>: the job becomes a dead letter (audited; its alert and push follow the commit). Otherwise it is retried after the backoff for this attempt, or the
    /// provider's Retry-After if that is longer. Lost when the lease is no longer this worker's.
    /// </summary>
    public Task<FailOutcome> FailAsync(string jobId, string workerId, string error, TimeSpan? retryAfter = null, bool permanent = false, CancellationToken ct = default) => HostWide(async () =>
    {
        error = Truncate(error);
        Jobs? snapshot = null;
        var r = await RunAsync(async db =>
        {
            var job = await db.Set<Jobs>().SingleOrDefaultAsync(j => j.Id == jobId && j.Status == "Running" && j.LeaseOwner == workerId, ct);
            if (job is null) return ServiceResult<FailOutcome>.Ok(FailOutcome.Lost);
            var now = Now;
            job.LeaseOwner = null; job.LeaseExpiresAt = null; job.LastError = error; job.LastChangedAt = now; job.Version++;
            if (permanent || job.AttemptCount >= job.MaxAttempts)
            {
                job.Status = "DeadLetter"; job.FinishedAt = now;
                AuditJob(db, job, "DeadLetter", new { job.Type, attempts = job.AttemptCount, error, permanent });
                snapshot = job;
                await db.SaveChangesAsync(ct);
                return ServiceResult<FailOutcome>.Ok(FailOutcome.DeadLetter);
            }
            var wait = options.Backoff(job.AttemptCount);
            if (retryAfter is { } ra && ra > wait) wait = ra;
            job.Status = "Retrying"; job.RunAt = now + TimeSpan.FromSeconds(Math.Ceiling(wait.TotalSeconds)); job.NextRetryAfterSeconds = retryAfter is null ? null : (int)Math.Min(86400, Math.Ceiling(retryAfter.Value.TotalSeconds));
            await db.SaveChangesAsync(ct);
            return ServiceResult<FailOutcome>.Ok(FailOutcome.Retrying);
        }, ct);
        if (!r.IsOk) throw new InvalidOperationException("Could not record the failed try: " + Describe(r));
        if (r.Value == FailOutcome.DeadLetter && snapshot is not null) await AfterDeadLetterAsync(snapshot, error, ct);
        return r.Value;
    });

    /// <summary>Gives a job back untouched (a worker shutting down): it is Queued again at once and the try it had started is not counted.</summary>
    public Task<bool> ReleaseAsync(string jobId, string workerId, string reason, CancellationToken ct = default) => HostWide(async () =>
    {
        var r = await RunAsync(async db =>
        {
            var now = Now;
            var n = await db.Set<Jobs>().Where(j => j.Id == jobId && j.Status == "Running" && j.LeaseOwner == workerId)
                .ExecuteUpdateAsync(u => u.SetProperty(j => j.Status, "Queued").SetProperty(j => j.AttemptCount, j => j.AttemptCount - 1).SetProperty(j => j.LeaseOwner, (string?)null).SetProperty(j => j.LeaseExpiresAt, (DateTime?)null)
                    .SetProperty(j => j.RunAt, now).SetProperty(j => j.LastError, Truncate(reason)).SetProperty(j => j.LastChangedAt, now).SetProperty(j => j.Version, j => j.Version + 1), ct);
            return ServiceResult<bool>.Ok(n == 1);
        }, CancellationToken.None);
        return r.IsOk && r.Value;
    });

    /// <summary>
    /// Takes back every Running job whose lease has run out (its worker died or stalled). The try it was on counts. With attempts left it is Retrying at once; with none it is a dead letter (alerted, audited). Safe to call
    /// from every host: the compare on <c>LeaseOwner</c> and status in the same transaction means a job is reclaimed once.
    /// </summary>
    public Task<ReclaimResult> ReclaimExpiredAsync(CancellationToken ct = default) => HostWide(async () =>
    {
        var dead = new List<(Jobs Job, string Reason)>();
        var retrying = 0;
        var r = await RunAsync(async db =>
        {
            await SerializeAsync(db, ClaimLockKey, ct);   // REOS-224: on Postgres two hosts reading the same expired lease would each requeue and audit it; the second waits, then finds it already taken back
            var now = Now;
            var stale = await db.Set<Jobs>().Where(j => j.Status == "Running" && j.LeaseExpiresAt <= now).OrderBy(j => j.LeaseExpiresAt).ToListAsync(ct);
            foreach (var job in stale)
            {
                var holder = job.LeaseOwner;
                var reason = $"The worker holding this job stopped before finishing it (its lease ended {job.LeaseExpiresAt:yyyy-MM-ddTHH:mm:ssZ})";
                job.LeaseOwner = null; job.LeaseExpiresAt = null; job.LastError = reason; job.LastChangedAt = now; job.Version++;
                if (job.AttemptCount >= job.MaxAttempts)
                {
                    job.Status = "DeadLetter"; job.FinishedAt = now;
                    AuditJob(db, job, "DeadLetter", new { job.Type, attempts = job.AttemptCount, error = reason, lostLease = holder });
                    dead.Add((job, reason));
                }
                else
                {
                    job.Status = "Retrying"; job.RunAt = now;
                    AuditJob(db, job, "LeaseExpired", new { job.Type, attempts = job.AttemptCount, lostLease = holder });
                    retrying++;
                }
            }
            if (stale.Count > 0) await db.SaveChangesAsync(ct);
            return ServiceResult<bool>.Ok(true);
        }, ct);
        if (!r.IsOk) throw new InvalidOperationException("Could not reclaim expired leases: " + Describe(r));
        foreach (var (job, reason) in dead) await AfterDeadLetterAsync(job, reason, ct);
        return new ReclaimResult(retrying, dead.Select(d => d.Job.Id).ToList());
    });

    // ---- dead letters ----------------------------------------------------------------------------------------------------------------------

    private static (string Source, string Kind) AlertKindOf(string type) =>
        type.StartsWith("export.", StringComparison.Ordinal) ? ("Export", "ExportFailed") : type.StartsWith("email.", StringComparison.Ordinal) ? ("Notifications", "DeliveryFailed") : ("SyncEngine", "Stalled");

    /// <summary>The alert key of a job's dead letter: one open alert per job, resolved when the job is requeued or discarded.</summary>
    public static string AlertKey(string jobId) => "job:" + jobId;

    private async Task AfterDeadLetterAsync(Jobs job, string reason, CancellationToken ct)
    {
        var (source, kind) = AlertKindOf(job.Type);
        var message = $"The background job {job.Type} ({job.Id[^8..]}) was given up on after {job.AttemptCount} attempt(s): {reason}. Requeue or discard it under Integrations > Background jobs.";
        string? workspace = null;
        try { using var doc = JsonDocument.Parse(job.Payload); if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("workspaceId", out var w) && w.ValueKind == JsonValueKind.String) workspace = w.GetString(); }
        catch (JsonException) { /* the payload is the table's own json_valid; nothing to read */ }
        try
        {
            using (workspace is null ? WorkspaceScope.HostWide() : WorkspaceScope.Enter(workspace))
            using (workspace is null ? TenantScope.HostWide() : TenantScope.Enter(job.TenantId))
                await alerts.RaiseAsync(source, kind, AlertKey(job.Id), message, ct: ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The dead letter is recorded and visible on the operations screen and in the audit log; only its alert failed. Nothing further can carry this, so it is logged loudly (rule 8).
            log.LogError(ex, "Job {Job} ({Type}) was dead-lettered but its alert could not be raised", job.Id, job.Type);
        }
        if (_handlers.TryGetValue(job.Type, out var handler))
        {
            try { await handler.OnDeadLetterAsync(new ClaimedJob(job.Id, job.TenantId, job.Type, job.Payload, job.AttemptCount, job.MaxAttempts, job.LastChangedAt ?? job.CreatedAt).Context(), reason, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "Job {Job} ({Type}) was dead-lettered but its owner could not record that", job.Id, job.Type); }
        }
    }

    private static readonly string[] Planners = [Roles.RTE, Roles.ReleaseManager];

    /// <summary>Puts a dead letter back in the queue with a fresh set of attempts. RTE and Release Manager only; the job is the signed-in tenant's. If-Match is the job's Version.</summary>
    public async Task<ServiceResult<JobView>> RequeueAsync(string jobId, Actor actor, int? ifMatch, CancellationToken ct = default)
    {
        var r = await RunAsync(async db =>
        {
            var role = await RoleOf(db, actor.UserId) ?? "";
            if (!Planners.Contains(role)) return ServiceResult<JobView>.Fail(new GuardFailure(JobGuards.Role, "Requeueing a job is for Release Train Engineers and Release Managers"));
            var job = await db.Set<Jobs>().SingleOrDefaultAsync(j => j.Id == jobId, ct);
            if (job is null) return ServiceResult<JobView>.NotFound("job");
            if (VersionMismatch(ifMatch, job.Version)) return ServiceResult<JobView>.Conflict(View(job));
            if (job.Status != "DeadLetter") return ServiceResult<JobView>.Fail(new GuardFailure(JobGuards.State, $"Only a dead letter can be requeued; this job is {job.Status}"));
            var now = Now;
            job.Status = "Queued"; job.AttemptCount = 0; job.RunAt = now; job.FinishedAt = null; job.LastChangedByUserId = actor.UserId; job.LastChangedAt = now; job.Version++;
            AuditJob(db, job, "Requeue", new { job.Type }, actor);
            await db.SaveChangesAsync(ct);
            return ServiceResult<JobView>.Ok(View(job));
        }, ct);
        if (r.IsOk) await ResolveAlertAsync(jobId, ct);
        return r;
    }

    /// <summary>Gives up on a job that has not started or is a dead letter: it will never run. Not for a Running job (its worker would finish it anyway). RTE and Release Manager only.</summary>
    public async Task<ServiceResult<JobView>> DiscardAsync(string jobId, Actor actor, int? ifMatch, CancellationToken ct = default)
    {
        var r = await RunAsync(async db =>
        {
            var role = await RoleOf(db, actor.UserId) ?? "";
            if (!Planners.Contains(role)) return ServiceResult<JobView>.Fail(new GuardFailure(JobGuards.Role, "Discarding a job is for Release Train Engineers and Release Managers"));
            var job = await db.Set<Jobs>().SingleOrDefaultAsync(j => j.Id == jobId, ct);
            if (job is null) return ServiceResult<JobView>.NotFound("job");
            if (VersionMismatch(ifMatch, job.Version)) return ServiceResult<JobView>.Conflict(View(job));
            if (job.Status is not ("DeadLetter" or "Queued" or "Retrying")) return ServiceResult<JobView>.Fail(new GuardFailure(JobGuards.State, $"A {job.Status} job cannot be discarded"));
            var now = Now;
            job.Status = "Discarded"; job.FinishedAt = now; job.LastChangedByUserId = actor.UserId; job.LastChangedAt = now; job.Version++;
            AuditJob(db, job, "Discard", new { job.Type }, actor);
            await db.SaveChangesAsync(ct);
            return ServiceResult<JobView>.Ok(View(job));
        }, ct);
        if (r.IsOk) await ResolveAlertAsync(jobId, ct);
        return r;
    }

    private async Task ResolveAlertAsync(string jobId, CancellationToken ct)
    {
        try
        {
            var type = await ((Func<Task<string?>>)(async () => { await using var db = await OpenAsync(ct); return await db.Set<Jobs>().AsNoTracking().Where(j => j.Id == jobId).Select(j => j.Type).SingleOrDefaultAsync(ct); }))();
            if (type is null) return;
            var (source, kind) = AlertKindOf(type);
            using (WorkspaceScope.HostWide()) using (TenantScope.HostWide()) await alerts.ResolveAsync(source, kind, AlertKey(jobId), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "Job {Job} was handled but its alert could not be resolved", jobId); }
    }

    // ---- reads (the signed-in tenant's) ----------------------------------------------------------------------------------------------------

    public async Task<JobSummary> SummaryAsync(CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        var now = Now;
        var rows = await db.Set<Jobs>().AsNoTracking().Where(j => j.Status != "Done" && j.Status != "Discarded").Select(j => new { j.Type, j.Status, j.RunAt }).ToListAsync(ct);
        var since = now.AddHours(-24);
        var done = await db.Set<Jobs>().AsNoTracking().CountAsync(j => j.Status == "Done" && j.FinishedAt >= since, ct);
        var waiting = rows.Where(r => r.Status is "Queued" or "Retrying" && r.RunAt <= now).Select(r => (DateTime?)r.RunAt).Min();
        var types = rows.GroupBy(r => r.Type).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => new JobTypeCount(g.Key, g.Count(r => r.Status == "Queued"), g.Count(r => r.Status == "Running"), g.Count(r => r.Status == "Retrying"), g.Count(r => r.Status == "DeadLetter"))).ToList();
        return new JobSummary(rows.Count(r => r.Status == "Queued"), rows.Count(r => r.Status == "Running"), rows.Count(r => r.Status == "Retrying"), rows.Count(r => r.Status == "DeadLetter"), done,
            waiting is { } w ? (long)Math.Max(0, (now - w).TotalSeconds) : null, types, now);
    }

    public async Task<List<JobView>> ListAsync(string? status, string? type, int? limit, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        var q = db.Set<Jobs>().AsNoTracking().AsQueryable();
        if (status is not null) q = q.Where(j => j.Status == status);
        if (type is not null) q = q.Where(j => j.Type == type);
        var rows = await q.OrderByDescending(j => j.CreatedAt).ThenByDescending(j => j.Id).Take(Math.Clamp(limit ?? 100, 1, 200)).ToListAsync(ct);
        return rows.Select(View).ToList();
    }

    public async Task<JobView?> GetAsync(string id, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        var j = await db.Set<Jobs>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
        return j is null ? null : View(j);
    }

    // ---- housekeeping ----------------------------------------------------------------------------------------------------------------------

    /// <summary>Removes Done and Discarded jobs older than the retention (dead letters stay until a person deals with them). One host-wide audit row says how many.</summary>
    public Task<int> PruneAsync(CancellationToken ct = default) => HostWide(async () =>
    {
        var r = await RunAsync(async db =>
        {
            var cutoff = Now.AddDays(-options.RetentionDays);
            var n = await db.Set<Jobs>().Where(j => (j.Status == "Done" || j.Status == "Discarded") && j.FinishedAt < cutoff).ExecuteDeleteAsync(ct);
            if (n > 0)
            {
                var a = Audit(db, null, null, "Job", "retention", "Pruned", null, new { removed = n, olderThanDays = options.RetentionDays });
                a.WorkspaceId = null;
                await db.SaveChangesAsync(ct);
            }
            return ServiceResult<int>.Ok(n);
        }, ct);
        return r.IsOk ? r.Value : throw new InvalidOperationException("Could not prune the job history: " + Describe(r));
    });

    // ---- helpers ---------------------------------------------------------------------------------------------------------------------------

    private void AuditJob(ReleaseDbContext db, Jobs job, string action, object after, Actor? actor = null)
    {
        var a = Audit(db, actor, null, "Job", job.Id, action, null, after);
        if (actor is not null) return;   // a person's action is filed under their workspace and tenant (the context stamps both)
        a.WorkspaceId = null; a.TenantId = job.TenantId;   // the system's own event: host-wide in the audit log, owned by the job's tenant
    }

    private static JobView View(Jobs j) => new(j.Id, j.Type, j.Status, j.Priority, j.RunAt, j.AttemptCount, j.MaxAttempts, j.LeaseOwner, j.LeaseExpiresAt, j.StartedAt, j.FinishedAt, j.LastError, j.CreatedAt, j.Version, j.TenantId, j.IdempotencyKey);
    private static string Truncate(string s) => s.Length > 500 ? s[..499] + "…" : s;
    private static string Describe<T>(ServiceResult<T> r) => r.Failures.Count > 0 ? r.Failures[0].Message : r.Missing ?? r.Kind.ToString();
}
