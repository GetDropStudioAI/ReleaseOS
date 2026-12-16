# REOS-201 finish, group B: delivery and write-back workers (2026-12-16)

Branch `reos-finish-201b`. No schema change (`db/schema.sql`, `db/upgrades` untouched). The story stays **In Review**. Every item below is **Built to ..., say if wrong**.

## What was built

Seven new keys, default off, each stopping that service's in-process loop and scheduling queue jobs (`docs/JOB_QUEUE.md`, "Delivery and write-back workers"):
`Jobs:Queue:WebhooksOut` (`webhook.out.send`, `webhook.out.prune`), `WebhooksIn` (`webhook.in.prune`), `Jira` (`jira.writeback`), `ServiceNow` (`servicenow.writeback`), `GitHub` (`github.protection`), `Backup` (`backup.run`), `AuditSeal` (`audit.seal`, `audit.verify`).

- Code: `Infrastructure/Jobs/DeliveryQueue.cs` (keys, helper), `Infrastructure/Sync/WritebackJobs.cs`, `Infrastructure/GitHub/Protection/GitHubProtectionJobs.cs`, `Infrastructure/Backup/BackupService.cs` (handler appended), `Api/Webhooks/WebhookJobs.cs`, `Api/Control/Workers.cs` (audit handlers appended). One registration block per service; one appended line in `Program.cs`; the `Jobs:Worker:Enabled` default gets one new `|| DeliveryQueue.AnyOn(c)` term on its own line in `JobOptions.cs` (the one line group A is likely to touch too: resolve by keeping both terms).
- Each legacy worker got one early-return line (and, where it had no `IConfiguration`, a trailing **optional** `IConfiguration? config = null` constructor parameter, so every existing construction compiles and behaves as before).
- Tests: `Api.Tests/DeliveryOnQueueTests` (11), `Infrastructure.Tests/WritebackOnQueueTests` (6).

## Judgement calls

- **"GitHub event sync" has no loop.** `GitHubEventSync` is called by the inbound receiver inside the request, and the delivery table (no schema change) has no "accepted, not yet applied" state, so moving it would change the contract (a 200 with the outcome becomes a 202). I did **not** move it. `Jobs:Queue:GitHub` moves the GitHub *background* worker, the deployment-protection pass (`GitHubProtectionWorker`). Say if you meant the receiver path (then it needs a Queued state: a schema story).
- **"Inbound webhook delivery"**: only its retention loop is a background service; that is `webhook.in.prune`. The receiver stays a request handler for the same reason.
- **Two audit job types, not one**, because the loop did two things on two cadences (seal every 5 s, verify hourly). Only `audit.seal` writes the chain; verify only reads and records its result on the head. The ceiling of one on seal is **enforced at start** (a bad `Jobs:Concurrency:audit.seal` stops the host naming the key), not assumed.
- **Sealing latency**: on the queue a row is sealed at most one interval (default 5 s) after the commit, because the in-process commit signal cannot reach another host. A cross-host signal needs the backplane's notification channel (Q-201 backplane work).
- **Outbound send wake-up**: `WebhookSignal` (send now after a test event or replay) is in-process, so on the queue the delivery goes at the next slot (`Webhooks:Out:PollSeconds`).
- **Passes rethrow after raising the loop's alert**, so a persistent failure shows two alerts (the loop's own, keyed as before, and the queue's dead-letter `SyncEngine/Stalled`), as the Telemetry pass does. Say if the second is too noisy.
- **Write-back passes continue past a failing workspace** (as the Microsoft 365 pass does) and rethrow the first failure afterwards; the in-process loop stops at the first failing workspace. Behaviour is the same when nothing fails.
- **Backup alerts**: the in-process loop's `BackupFailed` goes to `IAlertSink`, which in the host is `LoggingAlertSink`: **a log line, not a `SyncAlerts` row** (an existing gap against rule 8). On the queue the handler raises a real host-wide `Backup/BackupFailed` SyncAlerts row (resolved by the next good backup), and the dead letter adds another. I did not change the loop's behaviour.
- **`/healthz` backup age** reads `BackupService.LastSuccessUtc`, which is per process, so with the queue on it is only fresh on the host that ran the last backup. Not changed (a shared "last backup" needs a table or a file-system read).
- **Payloads are empty** (`null`), not `{}`: the work is the rows and the secrets stay in the per-tenant stores.
- **First slot is due at once** (as for every queued service): each host start runs a backup and a write-back pass immediately.
- **Test host vs process**: "two hosts" are separate `JobRunner`s with their own worker ids (and, for the sealer, their own `AuditChainService`) racing on real threads over one SQLite file, as in the multi-worker test; not separate OS processes.

## Findings

- The outbound processor reads Pending rows, sends, then records. Two *concurrent* runs of the pass would both send the same row; the queue prevents that (ceiling one, compare-and-set claim, heartbeat cancellation on a lost lease), and the two-host race test sends once. A lease lost to a slow handler (not a dead one) is the one remaining at-least-once window; it is the processor's documented behaviour (stable delivery id, receivers drop repeats). A per-delivery claim would close it but changes the processor for the loop too: not done.
- `JobOptions.From` computes the worker default from raw keys. Seven more `||` terms would make that line unreadable, so the keys are listed once in `DeliveryQueue.Keys`.
- `dotnet build` still prints the four `NU1903` `Microsoft.Bcl.Cryptography` advisories (see REOS-201.md); no compiler warnings.
- The environment had no .NET SDK at `/root/.dotnet`; I installed 10.0.405 with `dotnet-install` to verify.

## Not done

- The GitHub receiver path and inbound receiving as queue work (above).
- A per-delivery send claim; a cross-host sealer wake-up; a shared backup-age for `/healthz`.
- A real multi-process run; the load run (Q-201k); sign-off (stays In Review).
