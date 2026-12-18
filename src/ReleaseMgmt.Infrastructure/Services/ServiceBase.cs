using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using ReleaseMgmt.Domain.Entities;
using ReleaseMgmt.Domain.Services;
using ReleaseMgmt.Infrastructure.Persistence;

namespace ReleaseMgmt.Infrastructure.Services;

/// <summary>
/// Shared plumbing for domain services (CLAUDE.md rules 2-4): one transaction per call, guards checked first,
/// optimistic concurrency (If-Match -> Conflict with the current row), one service audit row in the same
/// transaction, clock from TimeProvider, trigger failures mapped to a DbRule guard failure.
/// </summary>
public abstract class ServiceBase(IDbContextFactory<ReleaseDbContext> dbf, TimeProvider time, IRealtimePublisher? realtime = null)
{
    protected static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    /// <summary>Service clock truncated to whole seconds: the contract stores 'YYYY-MM-DDTHH:MM:SSZ'.</summary>
    protected DateTime Now
    {
        get { var t = time.GetUtcNow().UtcDateTime; return new DateTime(t.Ticks - t.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc); }
    }

    // Trains audited during the current call; published to live clients after the commit (never before: clients refetch and must see the change).
    private static readonly AsyncLocal<HashSet<string>?> Touched = new();

    protected async Task<ServiceResult<T>> RunAsync<T>(Func<ReleaseDbContext, Task<ServiceResult<T>>> body, CancellationToken ct)
    {
        var touched = new HashSet<string>();
        Touched.Value = touched;
        await using var db = await dbf.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        try
        {
            var result = await body(db);
            if (result.IsOk)
            {
                await tx.CommitAsync(ct);
                AuditSealSignal.Notify();   // REOS-114: the sealer chains the rows this commit wrote; the writer does not wait for it
                await PublishAsync(touched, ct);
            }
            return result;
        }
        catch (DbUpdateException ex) when (DbRules.TryGetMessage(ex, out _))
        {
            DbRules.TryGetMessage(ex, out var message);
            return ServiceResult<T>.Fail(new GuardFailure(Guards.DbRule, message)); // transaction disposed -> rolled back
        }
    }

    /// <summary>
    /// REOS-224: SQLite runs every service write as <c>BEGIN IMMEDIATE</c>, so a read-check-write sequence (a cap, a counter, "reclaim once") is serialised for free. Postgres runs READ COMMITTED and does not: two
    /// transactions read the same row and both write a value computed from it. A sequence that depends on being alone takes this first, as its first statement: a transaction-scoped advisory lock on a named key,
    /// released by the commit or rollback, held for the few milliseconds of the sequence. A no-op on SQLite, whose own write lock already is this.
    /// </summary>
    protected static async Task SerializeAsync(ReleaseDbContext db, string key, CancellationToken ct)
    {
        if (!db.Database.IsNpgsql()) return;
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))", ct);
    }

    private async Task PublishAsync(HashSet<string> trainIds, CancellationToken ct)
    {
        if (realtime is null || trainIds.Count == 0) return;
        await using var db = await dbf.CreateDbContextAsync(ct);
        foreach (var id in trainIds)
        {
            var t = await db.Set<ReleaseTrains>().Where(t => t.Id == id).Select(t => new { t.Version, t.WorkspaceId }).SingleOrDefaultAsync(ct);
            if (t is not null) await realtime.TrainChangedAsync(t.WorkspaceId, id, t.Version, ct);
        }
    }

    /// <summary>Marks a train whose screen shows something this call changed without changing the train's own row (RT2: a release's date moves a later release's chain warning).
    /// Live clients get the usual TrainChanged hint after the commit, and refetch.</summary>
    protected static void Touch(string trainId) => Touched.Value?.Add(trainId);

    /// <summary>A fresh context for read-only queries outside a write transaction.</summary>
    protected async Task<ReleaseDbContext> OpenAsync(CancellationToken ct) => await dbf.CreateDbContextAsync(ct);

    protected static bool VersionMismatch(int? expected, int current) => expected is int v && v != current;

    /// <summary>One AuditEvents row per service write (D27). A null actor is the system (scheduler, notifier, sync). The row is filed under the context's
    /// workspace (REOS-105); a caller recording a host-wide event (user accounts, backups) sets the returned row's WorkspaceId to null.</summary>
    protected AuditEvents Audit(ReleaseDbContext db, Actor? actor, string? trainId, string entityType, string entityId, string action, object? before = null, object? after = null)
    {
        if (trainId is not null) Touched.Value?.Add(trainId);
        return db.Set<AuditEvents>().Add(new AuditEvents
        {
            OccurredAt = Now, ActorUserId = actor?.UserId ?? ApiCallContext.Current?.OwnerUserId, ReleaseTrainId = trainId, EntityType = entityType, EntityId = entityId, Action = action,
            BeforeJson = before is null ? null : JsonSerializer.Serialize(before, Json),
            AfterJson = ApiCallContext.WithVia(after is null ? null : JsonSerializer.Serialize(after, Json)),   // REOS-162: names the API token when the call came in with one
        }).Entity;
    }

    /// <summary>The role the person holds in the context's workspace (D45, REOS-105); null when they are not a member of it. Users.Role is not consulted:
    /// it is the role from sign-in, kept equal to the default workspace's membership.</summary>
    protected static Task<string?> RoleOf(ReleaseDbContext db, string? userId) => Memberships.RoleOf(db, userId);
}
