# REOS-201 finish, group D: fairness load test and per-installation quotas (2026-12-16)

Branch `reos-finish-201d`. No schema change (`db/schema.sql`, `db/upgrades` untouched). Everything is **Built to ..., say if wrong** (Q-201n).

## What changed
1. **Claim query fixed (starvation).** The fairness load test found a real failure: the claim read the oldest `Jobs:ClaimWindow` due rows of all tenants and filtered by ceilings afterwards, so a tenant at its per-tenant (or per-type) ceiling could fill the window and hide every other tenant's job beyond it. New tests failed on the old query (3 of 3). Now: ceilings applied in the query, tenants with eligible work ordered served-longest-ago first, each tenant's own jobs read separately (up to `ClaimWindow` each, priority then oldest).
2. **Stated bound** (`docs/JOB_QUEUE.md`): a due job of a tenant is claimed by the first claim after it is queued when the others are at their ceilings or served more recently, however deep another tenant's backlog is; `N - 1` claims with `N` tenants. Measured: 27 ms for that claim behind 600 queued jobs (35 ms behind 30), 4-core shared container. The tests are deterministic on the fake clock, so none is marked `Category=Load`.
3. **Per-installation quota** (`IJobInstallationKey`, `Jobs:InstallationMax`, default 2), three tests: shared across tenants, per installation, no key means no limit; plus the config test.

## Not done
- Postgres claim (REOS-198). No handler registers an installation key yet. No claim-rate benchmark beyond the one measurement. The existing multi-process run (`MultiProcessJobQueueTests`) was not re-run here (needs its own harness and time).
