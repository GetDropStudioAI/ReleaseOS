# Durable job queue (REOS-201, upgrade 031)

Background work that survives a restart and can run on more than one host. Jobs are rows (`Jobs`), claimed under a lease, retried with backoff, dead-lettered when they give up, and owned by a tenant. This is the engine; services move onto it **one at a time** behind a configuration key, and each keeps its own behaviour and tests until its key is turned on.

## What it promises

| Promise | How |
|---|---|
| A worker that dies loses nothing | A claim sets `LeaseOwner` and `LeaseExpiresAt`. A heartbeat extends the lease while the handler runs. A Running job whose lease ended is taken back by the next worker that looks (`ReclaimExpiredAsync`), counts as a used attempt, and runs again. |
| The job is **completed** once | Complete, fail and renew all compare `LeaseOwner` and status in the same statement: a worker that comes back after its lease was taken writes nothing. Execution is **at-least-once**: a worker that dies after its side effect and before marking the job done is replaced, so a handler must make its effect idempotent (the email outbox's own row state; an export's temp-file-then-move). |
| A scheduled job fires once per slot, on any number of hosts | `JobSchedules.NextRunAt` is moved from the slot a host read by a compare-and-set, and that slot's job is queued under the unique key `name@slot`, in one transaction. A second host finds the slot gone. A restart changes nothing: the slot is in the database, not in memory. |
| One tenant cannot starve another | Among the tenants with work due, the one **served longest ago** goes next (a tenant never served goes first); within a tenant, highest priority, then oldest. Each job type (`Jobs:Concurrency:<type>`, default 1) and each tenant (`Jobs:PerTenantMax`, default 2) has a ceiling on jobs running at once, counted over all hosts. |
| Nothing fails silently | A failed try is retried after `Jobs:BackoffSeconds` × 2^(attempt-1), capped at `Jobs:BackoffMaxSeconds`; a `JobRetryException` with a Retry-After can only lengthen that. Out of attempts, or a permanent failure, the job is a **dead letter**: one audit row, one `SyncAlerts` row (and its SignalR push), and it waits for a person. Requeue or discard resolves the alert. |
| Graceful shutdown | The hosted worker stops claiming, gives running jobs `Jobs:ShutdownSeconds` to finish, then cancels them; a cancelled job is given back untouched (`Queued`, the attempt not counted). |
| Every time is the injected clock | `TimeProvider` everywhere (rule 4). The tests freeze it. |

**Stated fairness bound (load test, REOS-201 finish D).** A tenant's job that is due is claimed by the **first claim after it is queued** (zero claims of another tenant's wait in front of it) whenever the other tenants are at their ceilings or have been served more recently, however deep another tenant's backlog is, including a backlog far past `Jobs:ClaimWindow`. With `N` tenants having work due, a tenant's next job is claimed within `N - 1` claims of any other tenant's. A tenant's own jobs still wait behind its own earlier ones. Tests (`JobQueueTests`, deterministic on the fake clock, no `Category=Load` needed because nothing in them depends on real time): `A_flood_from_one_tenant_does_not_delay_another_tenants_job_beyond_one_turn` (200 jobs), `A_tenant_beyond_the_claim_window_and_behind_a_flooding_tenant_at_its_ceiling_is_claimed_on_the_first_claim` (30 jobs with a window of 10; 600 jobs with the default window of 500; Acme at its per-tenant ceiling, Globex's job queued last, claimed by the first claim), `A_type_at_its_ceiling_does_not_hide_the_work_of_another_type_beyond_the_window`.

**Measurement (2026-12-16, 4-core shared container, SQLite file, one host).** With Acme's 600 jobs queued and 2 running, Globex's claim took **27 ms** (35 ms with 30 queued): it is one write transaction, so it does not grow with the backlog (the per-tenant look reads at most `ClaimWindow` rows of one tenant, ordered by the claim index). Before this change the same scenarios **failed**: the claim read the oldest `ClaimWindow` rows of everybody, so when one tenant filled the window and sat at its ceiling the window held no eligible row and another tenant's job beyond it was never claimed (starvation, not just delay). The fix is in the claim query only (no schema change): the type and tenant ceilings are applied in the query, tenants with eligible work are ordered by who was served longest ago, and each tenant's own jobs are looked at separately.

**On Postgres (REOS-198, Q-201j).** The claim query and its order are the same; the transaction differs. SQLite's `BEGIN IMMEDIATE` serialises claims, Postgres does not under READ COMMITTED, so the claim takes a transaction-scoped advisory lock (`pg_advisory_xact_lock`) before it counts what is Running (the ceilings stay exact across hosts), then locks the chosen row with `FOR UPDATE SKIP LOCKED` (a row another transaction holds is skipped, not waited for) and re-reads it. Tests: `JobQueueClaimTests` in `tests/ReleaseMgmt.PostgresSpike.Tests` (eight hosts racing: no job twice, ceilings of 3 and 2 hold; a locked row is skipped at once; the 30/10 and 600/500 fairness cases pass on Postgres).

**Per-installation quota (Q-201i).** A handler type that talks to an external installation (a Jira site, a GitHub organisation, a ServiceNow instance) can register an `IJobInstallationKey` that maps its job's payload to an installation key. The claim counts Running jobs per key **across all tenants and hosts** and does not take a job whose key is already at `Jobs:InstallationMax` (default **2**); the job waits and the tenant's other jobs, and other tenants' jobs, are still considered. A type with no registered key, or a payload that names no installation, is not limited by this rule. REOS-228 registers the keys of the four integration types (`jira.writeback`, `servicenow.writeback`, `github.protection`, `webhook.out.send`, payload `{"installation":"<id>"}`) and fans their passes out: the scheduled job (empty payload) queues one job per installation and runs the workspaces that name none itself, see `InstallationFanOut` and `docs/QUESTIONS.md` Q-228a. A provider's own Retry-After (`JobRetryException`) still lengthens that one job's backoff as before.

## States

`Queued` → `Running` (claim) → `Done`, or → `Retrying` (failed, `RunAt` = next try) → `Running` …, or → `DeadLetter` (out of attempts). `DeadLetter` → `Queued` (requeue, attempts reset) or `Discarded`. `Queued` and `Retrying` can be discarded. `Done` and `Discarded` are final (a trigger refuses to reopen them). A job's `Type`, `Payload` and `IdempotencyKey` never change after it is queued (a trigger).

## The schema (upgrade 031)

`Jobs` (the queue and its history) and `JobSchedules`; both carry `TenantId` and no `WorkspaceId` (a payload that concerns a workspace names it and the handler enters it). Host-wide work belongs to the default tenant. 5 triggers (a row never changes tenant, a job never changes what it is, a finished job is never reopened, a dead letter is only requeued or discarded), 5 indexes (one job per tenant, type and key; the claim, lease and tenant paths). Rows carry no secret and no ticket or customer text (rule 11, D12): a payload is ids.

## Configuration

| Key | Default | Meaning |
|---|---|---|
| `Jobs:Queue:Email` | `false` | The email sender runs as `email.pass` jobs (one per `Notifications:Email:PollSeconds` slot); the in-process loop does not start. |
| `Jobs:Queue:Exports` | `false` | A new export also queues an `export.render` job in the same transaction; the queue renders it and runs the retention purge hourly (`export.maintenance`); the in-process loop does not start. |
| `Jobs:Queue:Microsoft365` | `false` | The Microsoft 365 write-back pass (Outlook calendar events and Teams posts, REOS-172) runs as `m365.pass` jobs (one per `Connectors:Microsoft365:Writeback:IntervalSeconds` slot, default tenant, ceiling one); the in-process loop does not start. The pass is idempotent (the ledger, the UID, a post marked Sending first), so at-least-once is harmless. |
| `Jobs:Queue:Telemetry` | `false` | Telemetry housekeeping runs as `telemetry.sweep` jobs (stale Pending control calls closed as Failed, every `Control:SweepSeconds`, 60) and `telemetry.retention` jobs (samples past `Telemetry:RetentionDays` summarised, every `Telemetry:MaintenanceMinutes`, 60), default tenant, ceiling one each; the in-process loop does not start. Both are idempotent. A failing pass raises the same alert as the loop and is also retried by the queue. |
| `Jobs:Queue:WebhooksOut` / `WebhooksIn` / `Jira` / `ServiceNow` / `GitHub` / `Backup` / `AuditSeal` | `false` | Group B delivery and write-back workers: see "Delivery and write-back workers" below. Each key stops that service's in-process loop and schedules its jobs. |
| `Jobs:Queue:SyncPoller` / `SyncWatchdog` / `Notifications` / `ExecDigest` / `ScheduledReports` | `false` | Schedulers and pollers, below ("Schedulers and pollers"). |
| `Realtime:Backplane` | `InProcess` | The SignalR backplane seam (below). Only `InProcess` is built; any other value stops the start naming the key. |
| `Realtime:Backplane` | `InProcess` | The SignalR backplane (below): `InProcess` (one host, as before) or `Redis`. Anything else stops the start naming the key. |
| `Realtime:Redis:ConnectionString` | – | Required with `Redis`. A secret (it may carry a password): set it by environment variable or the OS secret store, never in a committed appsettings (rule 11). Unreachable at start stops the start. |
| `Realtime:Redis:Channel` / `ConnectTimeoutSeconds` | `releaseos:realtime` / 5 | The pub/sub channel (give each installation its own when they share a Redis) and the first-connect timeout. |
| `Jobs:LoadProbe:LogPath` | unset | Registers the `loadtest.probe` job type for the multi-process load run (`docs/LOAD_TEST.md` section 7). Never set in production. |
| `Slack:Enabled` | `false` | REOS-173: turns the worker on by default, because `slack.send` is new with the queue and has no in-process loop. One job per Slack message (idempotent on the message id): posts it once, waits at least Slack's `Retry-After` on a rate limit, treats a bad token or an unreachable channel as permanent, and marks the message Failed on a dead letter (`docs/SLACK.md`). |
| `Jobs:Worker:Enabled` | on only when a `Jobs:Queue:*` key is on | Whether this host runs the worker. A host that serves the API only can set it `false`. |
| `Jobs:PollSeconds` / `LeaseSeconds` / `MaxAttempts` / `BackoffSeconds` / `BackoffMaxSeconds` | 2 / 60 / 5 / 10 / 3600 | Poll, lease length (the heartbeat is a third of it), attempts, backoff. |
| `Jobs:MaxConcurrentPerHost` / `PerTenantMax` / `DefaultTypeConcurrency` / `Concurrency:<type>` | 4 / 2 / 1 / – | Concurrency (per host; the last three are counted over all hosts). |
| `Jobs:InstallationMax` | 2 (1 to 64) | Most jobs running at once, over all tenants and hosts, for one installation key named by an `IJobInstallationKey` (Q-201i). Only types with a registered key are limited. |
| `Jobs:RetentionDays` / `ShutdownSeconds` / `ClaimWindow` | 14 / 30 / 500 | Finished jobs are pruned hourly (dead letters stay); shutdown grace; how many due rows a claim looks at **per tenant**. |

A bad value stops the start naming the key.

## Offboarding jobs (REOS-205)

`tenant.export` (one per export, a job of the exporting tenant, key `tenant-export:<id>`), `tenant.delete` (owned by the default tenant, queued at the recorded request for the earliest date, key `tenant-delete:<id>`, and hourly while due) and `offboarding.maintenance` (hourly, default tenant). They always run on the queue (new with it); the worker starts when `Offboarding:Enabled` is on. `docs/OFFBOARDING.md`.

## Operating it

Integrations > **Background jobs** (RTE and Release Manager): queue depth by state, the oldest wait, every job with its state in words and its last problem, and **Requeue** / **Discard** behind a confirmation. Endpoints: `GET /api/v1/jobs/summary`, `GET /api/v1/jobs`, `POST /api/v1/jobs/{id}:requeue|:discard` (If-Match = the job's `Version`); a job of another tenant answers 404. A dead letter's alert is `SyncEngine/Stalled` (or `Export/ExportFailed`, `Notifications/DeliveryFailed` for those types) keyed `job:<id>`.

Switching a service on: set its key, restart. Switching it off: unset it and restart; jobs already queued stay (a handler-less host leaves them alone), and the in-process loop resumes. The email outbox and the export rows are the work's own record in both modes, so nothing is lost either way.

## Adding a service

1. Move the body of its loop into a method that does one pass or one unit (as `EmailPass` did), keep the loop calling it.
2. Add an `IJobHandler` (and an `IJobScheduleSource` if it repeats); register both as singletons under the interfaces.
3. Add a `Jobs:Queue:<Service>` key, default off; with it on the legacy loop returns at once and the handler's schedule exists.
4. Prove it: the same scenario through the queue ends in the same state (see `ExportOnQueueTests`, `EmailOnQueueTests`), and a crash costs nothing.

## SignalR backplane (REOS-201)

With one host a push reaches every connected client. With several, a push made on host A would reach only A's connections. Every live push now goes through `RealtimeFanout`: it is delivered to this host's own connections first (as before), then handed to `IRealtimeBackplane` as a `RealtimeEnvelope` (origin, SignalR group, method, JSON args) for the other hosts, whose `RealtimeBackplaneRelay` delivers it to the same group. `SignalRPublisher` and the hub's CAB presence both use it.

- **`InProcess` (default):** publish does nothing, subscribe never fires: single-process mode, exactly the earlier behaviour. `InProcessRealtimeBackplane.Linked()` is a shared bus for tests.
- **`Redis` (`Realtime:Backplane=Redis`):** one pub/sub channel (`Realtime:Redis:Channel`). Each host subscribes and drops envelopes whose `Origin` is its own. The client (StackExchange.Redis) reconnects by itself after the first connection; the first connection must work or the start fails. **Delivery is at-most-once**: a host that is cut off from Redis misses the pushes made meanwhile, which is acceptable because every push is only a hint (D7: clients refetch through the API, and a reconnecting client refetches). A failed publish never fails the change that caused it: it is logged and raised once per outage as `Realtime/BackplaneFailed` (cleared in memory by the next success).
- **Tenant safety:** a group is `ws:<workspaceId>` or `ws:<workspaceId>:u:<userId>` (workspace ids are `default` or a UUIDv7 and user ids UUIDv7, none contains `:`, so one group name cannot be spelled as another), and a receiving host sends **only** to the group the envelope names, never to a group it computes. The channel is a trust boundary, so the receiver also checks each envelope (`RealtimeEnvelopeGuard`): a group outside the `ws:` namespace, a method that is not a plain identifier, arguments that are not a JSON list, or a push to everyone (no group) that is anything but a host-wide `SyncAlertRaised` is dropped, logged and raised as `Realtime/EnvelopeRejected`. Anyone who can write to the Redis channel can still address a real workspace's group, so Redis itself must be private to the installation (network and password); the tests prove the guard, not that.
- **Not carried across hosts:** the 10 s `ServerTime` tick (every host sends its own to its own clients) and group membership (a connection belongs to the host it connected to).
- **Postgres (documented, not built):** `NOTIFY releaseos_realtime, '<envelope json>'` and `LISTEN` on a dedicated connection; the payload limit is 8000 bytes, which an envelope (ids only) stays under. Fits the Postgres edition (Q-199f) with no new dependency.

## Delivery and write-back workers (REOS-201, group B)

Seven keys, all default `false`; with one on, the in-process loop of that service returns at once and its schedule exists. All jobs are default-tenant host-wide work (the pass visits every workspace itself), ceiling one across hosts, **payload empty**: the rows (deliveries, write-back ledger, audit rows) are the work and every secret stays in the per-tenant store. Any one key turns the worker on by default. A failing pass raises the **same alert the loop raised** (same source, kind and key), is rethrown so the queue retries with backoff and, out of attempts, dead-letters with the generic `SyncEngine/Stalled` alert as well; a clean pass resolves the loop's alert.

| Key | Job type(s) and cadence | What moved | Idempotency that makes at-least-once safe |
|---|---|---|---|
| `Jobs:Queue:WebhooksOut` | `webhook.out.send` every `Webhooks:Out:PollSeconds`; `webhook.out.prune` hourly | send what is due; prune finished deliveries | a delivery is `Pending` until recorded `Delivered`; a re-run finds it `Delivered` and sends nothing. The only window is a host dying between the HTTP call and the record: that delivery is sent once more with the same delivery id, which receivers drop (unchanged from the loop). |
| `Jobs:Queue:WebhooksIn` | `webhook.in.prune` hourly | the inbound retention prune only | it deletes what is past the cut-off |
| `Jobs:Queue:Jira` | `jira.writeback` every `Connectors:Jira:Writeback:IntervalSeconds` | the write-back pass over every workspace | the ledger row is marked `Sending`/`Applied` with the hash it applied; a replay changes nothing |
| `Jobs:Queue:ServiceNow` | `servicenow.writeback` every `Connectors:ServiceNow:Writeback:IntervalSeconds` | same, plus the CAB read-back | the change-request ledger |
| `Jobs:Queue:GitHub` | `github.protection` every `GitHubProtection:IntervalSeconds` | the deployment-protection pass | a held deployment is judged again from its gate; an answered decision is recorded and not sent twice |
| `Jobs:Queue:Backup` | `backup.run` every backup interval (15 min) | a backup, a nightly if none today, prune | a file per clock second, integrity-checked; one nightly per UTC day. A failed backup is also a host-wide `Backup/BackupFailed` **SyncAlerts row** on the queue (the loop only logged it). |
| `Jobs:Queue:AuditSeal` | `audit.seal` every `Audit:Seal:IntervalSeconds` (5); `audit.verify` every `Audit:Verify:IntervalMinutes` (60) | the audit-chain sealer and verifier | see below |

**Provable single writer for the audit chain.** `audit.seal` is the only thing that writes chain hashes. Three layers: (1) its type ceiling is one across all hosts, and a host **fails to start naming `Jobs:Concurrency:audit.seal`** if that is set above one while the key is on; (2) the handler refuses a second concurrent run on its own host; (3) the seal itself takes `BEGIN IMMEDIATE` and reads the chain head and writes the next rows in one transaction, so even a lease taken back from a slow sealer cannot interleave two writers. The test runs three hosts (each with its own chain service) racing over five slots with a probe that records the maximum in flight: 1; every row sealed; the chain verifies. What changes from the loop: a commit's in-process signal (`AuditSealSignal`) does not wake a sealer on another host, so a row is sealed at most one interval after it is written (5 s by default, not "right after the commit").

**What is not a queue job, and why.** Inbound webhook *receiving* and the GitHub event sync (`GitHubEventSync`, pull requests, tags, releases) run inside the request: the sender is answered with the outcome and the delivery row records `Processed`/`Ignored`/`DeadLetter`, and the delivery table has no "queued" state to record "accepted, not yet applied" (no schema change in this story). They have no loop to move. `Jobs:Queue:GitHub` therefore moves the GitHub **background** work, the protection pass. See `docs/reviews/REOS-201-finish-B.md`.

**Differences from the loops** (all documented, none silent): a send-now wake-up (`WebhookSignal` after a test event or replay) does not cut the wait on the queue: the delivery goes at the next slot (poll interval, default a few seconds). The `/healthz` backup age (`BackupService.LastSuccessUtc`) is per process, so it is only fresh on the host that took the last backup. A new schedule's first slot is due at once, so each host start that registers one runs it immediately (as every other queued service).
## Schedulers and pollers (REOS-201, group A)

Five more services can run on the queue, each behind its own key, **default `false`** (the in-process loop keeps running unchanged until the key is on; with it on the loop returns at once). Any one of the keys also turns `Jobs:Worker:Enabled` on by default; an explicit `Jobs:Worker:Enabled` always wins. All five are host-wide work: their schedules belong to the default tenant and each job type has a ceiling of one, so two hosts never run the same pass at the same time. Every slot is one job (`name@slot`, a compare-and-set on the schedule row), so two hosts never run a firing twice and a restart repeats nothing (`SyncOnQueueTests`, `SchedulersOnQueueTests`).

| Key | Job type and schedule | What the pass is |
|---|---|---|
| `Jobs:Queue:SyncPoller` | `sync.poll`: schedule `sync.poll` every `Sync:PollSeconds` (300) and `sync.poll.window` every `Sync:WindowPollSeconds` (60) | `SyncPollerService.RunPassAsync`. The loop's "every 60 s while a deployment window is open" becomes two schedules, so the pass is split **by workspace**: the window pass visits only workspaces with an open window, the regular pass only the others. Never both for one workspace. Nothing is scheduled while `Sync:Enabled` is false. |
| `Jobs:Queue:SyncWatchdog` | `sync.watchdog` every `Sync:WatchdogSeconds` (60) | `SyncWatchdogService.CheckOnceAsync`, which raises or resolves `SyncEngine/Stalled` by fingerprint. A failed check is thrown to the queue (the loop could only log it). |
| `Jobs:Queue:Notifications` | `notifications.scan` every `Notifications:ScanSeconds` (30) | `NotificationScheduler.ScanAsync`. A notice is the `Notifications` row, so a repeat scan writes nothing twice. A failing rule raises its own alert and the other rules still run, as in the loop. |
| `Jobs:Queue:ExecDigest` | `digest.exec` every `Notifications:ExecDigest:PollSeconds` (30) | `ExecDigestPass`: `RunDueAsync` in each workspace. The digest's own claim row (unique key, lease) still decides who builds one. Not scheduled while email is off or `Notifications:ExecDigest:Worker:Enabled` is false. |
| `Jobs:Queue:ScheduledReports` | `reports.scheduled` every `Notifications:ScheduledReports:PollSeconds` (30) | `ScheduledReportPass`, as the digest. |

**Failures (rule 8).** A pass that fails in one workspace raises the loop's own alert for it (`Notifications/DeliveryFailed` keyed to the workspace, or the notification rule's, or the poller's `SyncEngine/Stalled cycle:<source>`), carries on with the other workspaces, then throws the first failure to the queue: retried with backoff, and out of attempts a dead letter with the queue's own alert (`SyncEngine/Stalled` keyed `job:<id>`), both pushed over SignalR. Because the retry may run on another host, the digest and report passes resolve their alert against the table on every clean pass; the loop's in-memory "failing" set is only used by the loop.

**`/healthz`.** The poller's and the watchdog's heartbeat are read by `/healthz`. With a service on the queue its loop does not run and any host may run the pass, so each host mirrors the queue instead (`QueueLiveness`): it reads the newest finished try of the job type (Done, or failed and waiting for its retry, as a failed loop pass still counts) and beats at that time. A finish older than one stall window before this host started is ignored (a finish just before the mirror started still counts: the worker can run the first job first), so a restart is not read as a stall by yesterday's rows.

**Differences from the loops** (each is a *Built to ..., say if wrong* in `docs/reviews/REOS-201-finish-A.md`): the first slot of a new schedule is due at once (no `Sync:StartDelaySeconds` wait, and the scan and the digest/report clocks run at start); the poller's 429 back-off memory is per host; a mail or digest is never woken early by a signal.

## Not done

See `docs/QUESTIONS.md`, Q-201: the services not yet on the queue, the SignalR backplane and tenant groups, the load test at scale, Postgres claim semantics.
