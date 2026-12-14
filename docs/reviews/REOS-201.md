# REOS-201 review notes: durable job queue, gap-building pass (2026-12-14)

Branch `reos-review-201`. **The story is not done.** No schema change (no `db/schema.sql` or `db/upgrades` edit). Every item below is **Built to ..., say if wrong**.

## What was built

1. **Multi-worker test** (`tests/ReleaseMgmt.Infrastructure.Tests/JobQueueMultiWorkerTests.cs`): up to six hosts, each its own `JobQueueService` + `JobRunner` + worker id + connections, racing on real threads over one SQLite file, frozen clock.
   - 150 jobs, 6 hosts: every job runs exactly once, `AttemptCount` 1, no leftover lease.
   - Type ceiling 4 and tenant ceiling 2 are never exceeded while 6 hosts race (observed maximum in flight, across hosts).
   - Retries and dead letters across 5 hosts: fail-once jobs end Done on attempt 2, always-failing jobs end DeadLetter on attempt 3 with one audit row, one alert and one `OnDeadLetter` call each; no hidden extra runs.
   - A crashed host's three leased jobs are left alone until the lease ends, then four hosts reclaim at the same instant: one `LeaseExpired` audit row each, each job completes once, the dead worker's late `Complete` writes nothing.
   - A schedule slot fired by six hosts at once queues one job, over three slots.
   Run three times back to back, green each time.
2. **Telemetry maintenance on the queue** behind `Jobs:Queue:Telemetry` (default `false`): `telemetry.sweep` and `telemetry.retention`. The loop body was extracted into `TelemetryMaintenancePass`, which the in-process loop still calls (unchanged behaviour, same alerts); with the key on the loop returns at once. Tests: `TelemetryOnQueueTests` (key off schedules nothing; key on closes a stale call by queued job, once per slot; a failing sweep is retried and raises the same alert, a clean one resolves it).
3. **SignalR backplane seam**: `IRealtimeBackplane`, `RealtimeEnvelope`, `InProcessRealtimeBackplane` (default no-op, `Linked()` for tests), `Realtime:Backplane` (anything but `InProcess` stops the start). Redis and Postgres LISTEN/NOTIFY are documented in `docs/JOB_QUEUE.md`, not built. Tests: `RealtimeBackplaneTests`.

## Judgement calls

- **Telemetry, why this service.** It is per-workspace, periodic, idempotent (a closed call is no longer Pending; retention only touches what is past the cut-off) and has no in-memory state that matters across ticks except `nextRetention`, which a schedule replaces. The audit sealer (`AuditChainWorker`) is also signal-driven (`AuditSealSignal`, seals right after commits) and a cross-host signal needs the backplane's notification channel, so it stays in-process. Backup, sync poller, watchdog, notification scheduler and the webhook workers carry more state or external side effects and each needs its own once-only analysis.
- **Two job types, not one.** Sweep (every 60 s) and retention (hourly) have different cadences; one type would run retention every minute or sweep hourly. The loop's start delay (`Telemetry:Maintenance:StartDelaySeconds`, 30 s before the first retention) has no queue equivalent: a new schedule's first slot is due at once, so retention runs at the first poll after start.
- **A failed pass is rethrown to the queue** (as the Microsoft 365 pass does), after the alert is raised. The job is retried with backoff; out of attempts it also raises the generic `SyncEngine/Stalled` dead-letter alert. The in-process loop does not rethrow (its next tick is the retry). Say if the second alert is too noisy for a minutely sweep.
- **`Telemetry:Maintenance:Enabled=false` schedules nothing** on the queue as well, as it stops the loop.
- **Worker default.** `Jobs:Worker:Enabled` now also defaults on when `Jobs:Queue:Telemetry` is on, as for the other keys.
- **Backplane not wired into `SignalRPublisher`.** A seam with no second implementation cannot be proved end to end, and wiring changes every push. The envelope carries the group name so tenant scoping is preserved when it is wired. The registration is eager (`From(config)` at start) so a bad `Realtime:Backplane` fails at start, not on first push.
- **Test host vs process.** The multi-worker test uses several hosts in one test process (separate connections, `Pooling=False`, `BEGIN IMMEDIATE` claims), not several OS processes. SQLite file locking is the same, but a real multi-process run was not done.

## Findings

- Nothing in the queue misbehaved under the race tests; the claim, reclaim and schedule compare-and-set held. A second reclaim of the same expired lease by a racing host wrote no second audit row.
- **A new schedule's first slot is due immediately**, so every host start-up that registers a schedule runs its job at once (here: telemetry retention). Harmless for idempotent jobs; worth knowing for a job that is expensive.
- `dotnet build` prints four `NU1903` warnings (`Microsoft.Bcl.Cryptography` 10.0.2, known advisory GHSA-jhxf-6qff-p2jg) from the existing package references, not from this change. "0 warnings" holds for compiler warnings; the advisory needs a package bump, which is outside this story's files.

## What remains for REOS-201 (not done)

- Services still in-process: sync poller and watchdog, notification scheduler, exec digest and scheduled report workers, webhook delivery (outbound and inbound), Jira and ServiceNow write-back, backup, audit-chain sealer, session janitor (stays in-process), GitHub event sync.
- The backplane implementations (Redis or Postgres) and wiring `SignalRPublisher` to the seam; tenant-scoped group naming review.
- Per-installation quotas (Q-201i); the Postgres claim (`FOR UPDATE SKIP LOCKED`, Q-201j).
- A multi-process load run at scale (Q-201k, `docs/LOAD_TEST.md`).
- Sign-off: the story stays In Review.
