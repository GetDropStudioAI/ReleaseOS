using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using ReleaseMgmt.Infrastructure.JobQueue;
using ReleaseMgmt.Infrastructure.Reminders;

namespace ReleaseMgmt.PostgresSpike.Tests;

/// <summary>
/// REOS-198 (Q-201j): the durable job queue's CLAIM on Postgres. SQLite serialises claims with BEGIN IMMEDIATE; Postgres has no such lock under READ COMMITTED, so the claim decides the ceilings under a transaction-scoped
/// advisory lock and takes the row with FOR UPDATE SKIP LOCKED. These tests run the shipped <see cref="JobQueueService"/> on Npgsql, several hosts racing on real threads, and assert the same bounds the SQLite suites
/// (<c>JobQueueTests</c>, <c>JobQueueMultiWorkerTests</c>) assert: no job is taken twice, the per-type and per-tenant ceilings hold across hosts while they race, and a tenant behind a flood is served on the first claim.
/// </summary>
public sealed class JobQueueClaimTests(PgFixture fx) : IClassFixture<PgFixture>
{
    private const string Type = "t.work";

    private sealed class NoHandler : IJobHandler
    {
        public string Type => JobQueueClaimTests.Type;
        public Task RunAsync(JobContext job, CancellationToken ct) => Task.CompletedTask;
    }

    private async Task<(PgEnv Env, Func<JobQueueService> Host)> NewAsync(Func<JobOptions, JobOptions>? tune = null)
    {
        var e = await fx.NewEmptyEnvAsync();
        e.Sql("INSERT INTO \"Tenants\"(\"Id\",\"Name\",\"Slug\",\"CreatedAt\") VALUES('acme','Acme','acme','2026-10-20T14:00:00Z'),('globex','Globex','globex','2026-10-20T14:00:00Z')");
        var options = JobOptions.Default;
        options = tune is null ? options : tune(options);
        var services = new ServiceCollection().AddSingleton<IJobHandler>(new NoHandler()).BuildServiceProvider();
        // each call is a "host": its own service instance (so its own connections), as a second process would have, over the same database and the same frozen clock
        JobQueueService Host() => new(e.Db, e.Time, options, new SyncAlertWriter(e.Db, e.Time, NullLogger<SyncAlertWriter>.Instance), services, NullLogger<JobQueueService>.Instance);
        return (e, Host);
    }

    private static string[] Types => [Type];

    [PgFact]
    public async Task A_claim_leases_one_due_job_and_counts_the_try()
    {
        var (e, host) = await NewAsync();
        var q = host();
        var (job, created) = await q.EnqueueAsync("acme", Type, new { n = 1 });
        Assert.True(created);
        var claimed = await q.ClaimAsync("w1", Types);
        Assert.Equal(job.Id, claimed!.Id);
        Assert.Equal(1, claimed.Attempt);
        Assert.Equal("Running", e.Scalar("SELECT \"Status\" FROM \"Jobs\" WHERE \"Id\"=$1", job.Id));
        Assert.Equal("w1", e.Scalar("SELECT \"LeaseOwner\" FROM \"Jobs\" WHERE \"Id\"=$1", job.Id));
        Assert.Equal(2L, Convert.ToInt64(e.Scalar("SELECT \"Version\" FROM \"Jobs\" WHERE \"Id\"=$1", job.Id)));
        Assert.Null(await q.ClaimAsync("w2", Types));                                  // nothing else is due (type ceiling of one, and no other job)
    }

    [PgFact]
    public async Task Within_a_tenant_the_highest_priority_goes_first_then_the_oldest()
    {
        var (e, host) = await NewAsync(o => o with { DefaultTypeConcurrency = 10, PerTenantMax = 10 });
        var q = host();
        var (old, _) = await q.EnqueueAsync("acme", Type, null);
        e.Time.Advance(TimeSpan.FromSeconds(5));
        var (newer, _) = await q.EnqueueAsync("acme", Type, null);
        var (urgent, _) = await q.EnqueueAsync("acme", Type, null, priority: 50);
        e.Time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(urgent.Id, (await q.ClaimAsync("w", Types))!.Id);
        Assert.Equal(old.Id, (await q.ClaimAsync("w", Types))!.Id);
        Assert.Equal(newer.Id, (await q.ClaimAsync("w", Types))!.Id);
    }

    [PgFact]
    public async Task Hosts_racing_on_real_threads_never_take_the_same_job_twice()
    {
        const int Jobs = 60, Hosts = 8;
        var (e, host) = await NewAsync(o => o with { DefaultTypeConcurrency = 100, PerTenantMax = 100, ClaimWindow = 500 });
        var seed = host();
        for (var i = 0; i < Jobs; i++) await seed.EnqueueAsync(i % 2 == 0 ? "acme" : "globex", Type, new { i }, key: $"k{i}");
        e.Time.Advance(TimeSpan.FromSeconds(1));
        var taken = new ConcurrentBag<string>();
        var start = new TaskCompletionSource();
        var workers = Enumerable.Range(0, Hosts).Select(h => Task.Run(async () =>
        {
            var q = host();
            await start.Task;
            while (await q.ClaimAsync($"w{h}", Types) is { } c) taken.Add(c.Id);
        })).ToArray();
        start.SetResult();
        await Task.WhenAll(workers).WaitAsync(TimeSpan.FromSeconds(90));
        Assert.Equal(Jobs, taken.Count);
        Assert.Equal(Jobs, taken.Distinct().Count());                                   // each job claimed exactly once
        Assert.Equal(Jobs, e.Count("SELECT count(*) FROM \"Jobs\" WHERE \"Status\"='Running' AND \"AttemptCount\"=1"));
    }

    [PgFact]
    public async Task The_type_and_tenant_ceilings_hold_across_hosts_while_they_race()
    {
        const int Hosts = 8;
        // type ceiling 3 over one tenant; then tenant ceiling 2 over a type that allows 50: in both, the number Running can never pass the ceiling however many hosts claim at the same instant
        foreach (var (typeLimit, tenantMax, expected) in new[] { (3, 50, 3), (50, 2, 2) })
        {
            var (e, host) = await NewAsync(o => o with { TypeConcurrency = new Dictionary<string, int> { [Type] = typeLimit }, PerTenantMax = tenantMax, InstallationMax = 64 });
            var seed = host();
            for (var i = 0; i < 40; i++) await seed.EnqueueAsync("acme", Type, new { i }, key: $"k{i}");
            e.Time.Advance(TimeSpan.FromSeconds(1));
            var taken = new ConcurrentBag<string>();
            var start = new TaskCompletionSource();
            var workers = Enumerable.Range(0, Hosts).Select(h => Task.Run(async () =>
            {
                var q = host();
                await start.Task;
                for (var round = 0; round < 3; round++) if (await q.ClaimAsync($"w{h}", Types) is { } c) taken.Add(c.Id);   // none completes: every claim that succeeds stays Running
            })).ToArray();
            start.SetResult();
            await Task.WhenAll(workers).WaitAsync(TimeSpan.FromSeconds(90));
            Assert.Equal(expected, taken.Count);
            Assert.Equal(expected, e.Count("SELECT count(*) FROM \"Jobs\" WHERE \"Status\"='Running'"));
        }
    }

    [PgFact]
    public async Task A_row_another_transaction_has_locked_is_skipped_not_waited_for()
    {
        var (e, host) = await NewAsync(o => o with { DefaultTypeConcurrency = 10, PerTenantMax = 10 });
        var q = host();
        var (first, _) = await q.EnqueueAsync("acme", Type, null);
        e.Time.Advance(TimeSpan.FromSeconds(1));
        var (second, _) = await q.EnqueueAsync("acme", Type, null);
        e.Time.Advance(TimeSpan.FromSeconds(1));
        await using var other = new NpgsqlConnection(e.ConnectionString);
        await other.OpenAsync();
        await using (var tx = await other.BeginTransactionAsync())
        {
            await using (var lockIt = new NpgsqlCommand("SELECT \"Id\" FROM \"Jobs\" WHERE \"Id\" = @id FOR UPDATE", other, tx)) { lockIt.Parameters.AddWithValue("id", first.Id); await lockIt.ExecuteScalarAsync(); }
            // the oldest job is locked by someone else (a requeue, a discard): the claim takes the next one, and it does so at once (a wait would hit the timeout)
            var claimed = await q.ClaimAsync("w1", Types).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(second.Id, claimed!.Id);
            await tx.RollbackAsync();
        }
        await q.CompleteAsync(second.Id, "w1");
        Assert.Equal(first.Id, (await q.ClaimAsync("w2", Types))!.Id);                  // released: it is claimable again
    }

    [PgFact]
    public async Task A_row_changed_after_it_was_read_is_not_claimed_from_a_stale_copy()
    {
        var (e, host) = await NewAsync();
        var q = host();
        var (job, _) = await q.EnqueueAsync("acme", Type, null);
        e.Sql("UPDATE \"Jobs\" SET \"Status\"='Discarded', \"FinishedAt\"='2026-10-20T14:00:00Z' WHERE \"Id\"=$1", job.Id);   // discarded between a worker's look and its claim: nothing to take
        Assert.Null(await q.ClaimAsync("w1", Types));
    }

    /// <summary>The bound of <c>JobQueueTests</c>, on Postgres: Globex's one job, queued behind a flood from Acme that sits at its ceiling, is claimed by the FIRST claim after it is queued.</summary>
    [PgTheory]
    [InlineData(30, 10)]
    [InlineData(600, 500)]
    public async Task A_tenant_behind_a_flooding_tenant_at_its_ceiling_is_claimed_on_the_first_claim(int flood, int window)
    {
        var (e, host) = await NewAsync(o => o with { ClaimWindow = window, PerTenantMax = 2, TypeConcurrency = new Dictionary<string, int> { [Type] = 10 } });
        var q = host();
        for (var i = 0; i < flood; i++) await q.EnqueueAsync("acme", Type, new { i }, key: $"a{i}");
        e.Time.Advance(TimeSpan.FromSeconds(1));
        var a1 = await q.ClaimAsync("w1", Types); var a2 = await q.ClaimAsync("w2", Types);
        Assert.Equal("acme", a1!.TenantId); Assert.Equal("acme", a2!.TenantId);
        Assert.Null(await q.ClaimAsync("w3", Types));                                   // Acme is at its ceiling
        e.Time.Advance(TimeSpan.FromSeconds(1));
        var (globex, _) = await q.EnqueueAsync("globex", Type, new { who = "globex" });
        var next = await q.ClaimAsync("w3", Types);
        Assert.Equal(globex.Id, next!.Id);
        await q.CompleteAsync(a1.Id, "w1"); await q.CompleteAsync(next.Id, "w3");
        e.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal("acme", (await q.ClaimAsync("w4", Types))!.TenantId);              // Globex was served last, so Acme goes next
    }

    [PgFact]
    public async Task A_failed_try_is_retried_and_a_dead_lease_is_taken_back_on_Postgres()
    {
        var (e, host) = await NewAsync(o => o with { DefaultTypeConcurrency = 10, PerTenantMax = 10 });
        var q = host();
        var (job, _) = await q.EnqueueAsync("acme", Type, null, maxAttempts: 3);
        e.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(job.Id, (await q.ClaimAsync("w1", Types))!.Id);
        Assert.Equal(FailOutcome.Retrying, await q.FailAsync(job.Id, "w1", "boom"));
        Assert.Null(await q.ClaimAsync("w2", Types));                                   // backing off: not due yet
        e.Time.Advance(options(q).BackoffMax);
        Assert.Equal(job.Id, (await q.ClaimAsync("w2", Types))!.Id);                    // second try
        e.Time.Advance(options(q).Lease + TimeSpan.FromSeconds(1));
        var reclaimed = await q.ReclaimExpiredAsync();                                  // w2 died: the lease runs out
        Assert.Equal(1, reclaimed.Retrying);
        Assert.Equal("Retrying", e.Scalar("SELECT \"Status\" FROM \"Jobs\" WHERE \"Id\"=$1", job.Id));
        Assert.Equal(1, e.Count("SELECT count(*) FROM \"AuditEvents\" WHERE \"Action\"='LeaseExpired'"));
    }

    private static JobOptions options(JobQueueService q) => q.Options;
}
