# REOS-201 finish, group C: realtime backplane, quotas, multi-process run (2026-12-16)

Branch `reos-finish-201c`. No schema change (`db/schema.sql`, `db/upgrades` untouched). Every item is **Built to ..., say if wrong**. Scheduler and delivery services were not touched; config keys and registrations are separate blocks (`Realtime:Redis:*`, `Jobs:LoadProbe:LogPath`, one line each in `Program.cs`).

## What was built

1. **Redis realtime backplane** (`Realtime:Backplane=Redis`, in-process default unchanged), against a **real Redis 7.0.15** in this session (`redis-server` from the container, started by the tests on a free port; `REOS_TEST_REDIS` points at another). `SignalRPublisher` and the hub's CAB presence now go through `RealtimeFanout` (local delivery first, then the backplane); `RealtimeBackplaneRelay` delivers other hosts' pushes to local groups and resolves the backplane at start, so a bad value or an unreachable Redis stops the start. Tests (`RedisBackplaneTests`): two real hosts on one Redis channel, a push on one reaches the other host's clients exactly once (no echo) and only in its own workspace; a notification reaches only its user; foreign messages put on the channel (wrong namespace, bare name, "everyone", junk) reach nobody; a publish failure neither fails the change nor floods alerts; start fails naming the key. Skips with the reason when no Redis can be reached.
2. **Multi-process run** (`MultiProcessJobQueueTests`, `docs/LOAD_TEST.md` section 7): 3 to 4 real API processes on one SQLite file. 2 000 jobs each ran once (88 jobs/s, 4 processes, 4-core shared box); a SIGKILLed process's leases were recovered (second attempt, one `LeaseExpired` audit row each, completed once); 50 426 API requests, 0 5xx, no BUSY/locked anywhere. `loadtest.probe` is a job type that exists only with `Jobs:LoadProbe:LogPath`, so the run can observe starts and ends from the jobs themselves.
3. Docs: `docs/JOB_QUEUE.md` (backplane, config keys), `docs/LOAD_TEST.md` section 7.

## Judgement calls

- **Seam, not SignalR's own Redis scale-out.** `AddStackExchangeRedis` would also carry every hub send automatically, but the seam already carries the group name explicitly (tenant scoping is visible in the envelope and checked), and it is also what a Postgres LISTEN/NOTIFY edition would plug into. I reference StackExchange.Redis 2.8.58 directly (the SignalR package adds only its own hub lifetime manager). Say if you prefer the package.
- **At-most-once on the channel.** Redis pub/sub drops messages while a host is disconnected. Pushes are hints that clients refetch (D7), so no replay was built.
- **Connection string is a secret**, read from `Realtime:Redis:ConnectionString` by environment variable or the OS secret store, never committed (rule 11).
- **A publish failure raises one `Realtime/BackplaneFailed` alert per outage** and logs each failure; the flag resets on the next success. The alert's own live push goes through the same fan-out, hence the once-per-outage guard (otherwise it would recurse).
- **The relay does not re-check the module gate** (`ModuleEventAsync`): the sending host already did, against the same database.
- **`loadtest.probe` ships in the product assembly**, behind a key that is unset by default (a host without it leaves such a job untouched). The run needs the real built DLL, so the type cannot live only in a test project.
- **Lease 20 s in the multi-process test**, not 5 (see findings).

## Findings

- **The guard test found a real hole in my first version:** I let any hub method go to "everyone", so a forged `TrainChanged` with no group would have reached every tenant. Now only `SyncAlertRaised` may. (Fixed before commit; it is why the guard has its own test.)
- **A 5 s lease is unsafe under load.** In a 2 000-job, 4-process run one job ran twice with nobody killed: the handler finished but the worker's `Complete` reached SQLite after the lease (5 s) had been reclaimed by another process. The queue behaved as documented (logged warning, late `Complete` wrote nothing, second run completed once) but a lease must exceed the worst stall of a worker's own write. Cause of the stall not isolated (single writer, CPU, thread pool). Default 60 s is fine; `Jobs:LeaseSeconds` accepts down to 5, which this finding says is risky. Say if you want the floor raised (it is a `JobOptions` change, outside this group).
- .NET's `FileMode.Append` is not `O_APPEND` on Linux: two threads or processes appending to one file overwrite each other's lines (found as missing run-log lines, not a queue defect). The probe writes one file per process under a lock.
- Starting several processes against an **empty** database at once was not tried (the test starts the first alone, so it applies the schema). Not a case this run promises.
- Redis ids in groups: workspace ids are `default` or UUIDv7 and user ids UUIDv7, none contains `:`, so group names cannot be spelled as each other.
- `dotnet build` still prints the four `NU1903` advisories for `Microsoft.Bcl.Cryptography` 10.0.2 (existing, unrelated).

## Not done

- **Per-installation quotas (Q-201i).** Not small: a quota needs the claim query to count running jobs per installation across tenants, so the installation key must be on the job row or derived from its payload per type, and the claim is the queue core that the two other sessions' services depend on. A schema-free design would be a `IJobInstallationKey` per handler type (payload to key) and a per-key ceiling in the claim's in-memory pass over the `ClaimWindow` rows (using the running rows' payloads). Left for a decision, not built.
- Postgres claim (Q-201j), and a run with Redis across **OS processes** (the Redis tests use two hosts in one process, each with its own database; the multi-process job run does not use Redis). The two have not been combined.
- Sign-off: REOS-201 stays In Review.
