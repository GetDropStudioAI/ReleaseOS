# REOS-204 review: regional stacks and data residency (US and EU), backups and restore per region

> **Superseded in part by `docs/reviews/REOS-204-finish.md`** (terraform validate now runs and passes, F2 and F3 and F4 are fixed, the owner list is in its section 5). The text below is the state before that pass.

Mode: review, then close the gaps that need no cloud account, no Postgres and no money. **The story is not done and this review does not say it is.** No schema change (`db/schema.sql` and `db/upgrades/` untouched). Judgement calls are written "Built to ..., say if wrong".

## 1. Acceptance, line by line

| Line | Verdict | Evidence and gap |
|---|---|---|
| IaC for two regions (US primary, EU) with managed Postgres (HA, automated backups), stateless containers, cache and queue, object storage, key service, WAF, CDN | **Code exists, never type-checked or applied** | `infra/modules/region` + `envs/us|eu`. `tools/infra_audit.py` is a structural lint and rule audit, not `terraform validate` (no Terraform binary could be installed). Expect fixes at the first plan (Q-204h). |
| Blue/green deploys with online schema migrations | **Designed and partly proven offline; not done** | `docs/BLUE_GREEN.md`; `tools/upgrade_audit.py` proves scripts 028 to 035 are additive and chain in order. `migrate --expand-only` does not exist; the old build cannot *restart* after an expand step (section 3, F2). Nothing ran against a database under load. |
| Residency scope documented and enforced: primary data, backups, logs, support tooling; sub-processor list | **Enforced for configuration and file locations; support tooling and EU sub-processor paths open** | Policy, start-up guard, `residency-audit`, drill checks, and now the stronger infra audit (section 2). No support tool exists (Q-204d); SendGrid and AI have no EU path (Q-204e); no contracts or DPAs. |
| Restore drills per region with measured recovery time and data loss | **Met on SQLite, 2.3 MB, one machine** | `RegionalRecoveryDrill`: RTO about 7.8 s, loss 900 s (one backup interval), 30 rows lost, both regions pass. Postgres point-in-time restore, Multi-AZ failover and production-size data are unmeasured. |
| Acceptance: "a new tenant is created in a chosen region and its data never leaves it (a test and a configuration audit)" | **Not met as worded** | Nothing creates a tenant (Q-204f). Proven at policy level only: every path for a tenant pinned to a region resolves inside it, and a stack refuses a tenant pinned elsewhere. The region is a configuration pin, not a column (Q-204a). |
| Acceptance: "a restore drill meets the stated recovery objectives" | **Met against provisional objectives** | RPO 1 200 s, RTO 1 800 s (Q-204c) are a judgement; nobody has decided what a customer is promised. |

## 2. What was added in this pass

- **Stronger residency audit** (`tools/infra_audit.py`, tested in `tests/tools/test_infra.py`, each rule has an injected-defect test):
  - *Logs*: retention present and at most 400 days, containers log to the stack's own region, the database exports its logs, no log destination, subscription filter, metric stream or multi-region trail, lifecycle on the log bucket.
  - *Backups*: retention 7 to 35 days, a backup window and a final snapshot, no snapshot copy, lifecycle on the backup bucket.
  - *Support paths*: no SSH/RDP ingress, no internet-facing rule except HTTPS on the load balancer, no bastion host or key, the task role's explicit deny for every other region.
  - *Host configuration* (`infra/stack-config/*.json`): every data, key, secret, attachment, backup and log path under the stack's own matching root; no value pointing into the other region; identical region tables and objectives in both stacks.
  - *Sub-processors*: every outbound host the source names is mapped to a listed sub-processor (a new host fails until it is on the list and in `SUBPROCESSOR_HOSTS`); the hosting row names the EU stack's region; the CDN row agrees with `enable_cdn`; every open row cites a question that exists in `docs/QUESTIONS.md`.
- **Online migration**: `docs/BLUE_GREEN.md` (procedure, rules, trap, what is not proven) and `tools/upgrade_audit.py` (static, dynamic, chain, references; run by `infra_audit.py` and by `tests/tools/test_infra.py`).
- **Restore drill report**: headroom against each objective, step share of the RTO, the RTO split into data-proportional and fixed parts, a labelled extrapolation to 100 MB, 1 GB, 10 GB, objectives printed as provisional, a list of what is not measured, and a new check that the measured loss never exceeds the by-design worst case. JSON carries the same (`DR_REGION_REPORT`).
- **One infrastructure fix** found by the new audit: the backups bucket was versioned with no lifecycle rule, so nothing would ever expire. Added `aws_s3_bucket_lifecycle_configuration.backups` (35 days, 7 for noncurrent versions).
- **One pinned fact** as a test: `OnlineMigrationGuardTests` (section 3, F2).

## 3. Findings

| # | Finding | Severity | State |
|---|---|---|---|
| F1 | The backups bucket had no lifecycle rule (versioned, kept forever). | Medium | Fixed in `infra/modules/region/main.tf`. |
| F2 | **Blue/green restart trap.** An expand step re-chains the EF migration ids; `UpgradeGuard` refuses to start any build that does not know a recorded migration ("created by an older build"). Running old tasks survive, but an old-colour task that restarts after the expand step cannot start, so a rollback that needs a fresh task fails. | High for the procedure | Not fixed (touches `UpgradeGuard`, outside this story). Pinned by a test; the procedure says keep old tasks running and roll back by switching the listener only. |
| F3 | The migrate task definition calls `migrate --expand-only`, a verb that does not exist. | High for the story | Open (Q-204g). |
| F4 | No access logs on the load balancer, so the edge has no request log in the region at all. | Low (no residency risk; an observability and security gap) | Open. Enabling needs a bucket policy for the regional ELB principal, which is account- and region-specific. |
| F5 | `ProviderRegions` for `eu` lists `eu-central-1,eu-west-1` and the zone guard allows any `eu-` region, while the documents say Frankfurt only. | Low | Not changed; the audit now requires the hosting row to name the EU stack's actual default region. Decide whether a second EU region is allowed. |
| F6 | The app tier's egress is HTTPS to anywhere (connectors are customer-directed). That is by design, but it is the one hole in "data never leaves the region": a tenant's connector data goes where the customer points it. | Informational | Documented in sections 3 and 5 of `docs/RESIDENCY.md` (customer-directed connectors). |
| F7 | The sub-processor list says payments are "not built"; REOS-203 added a billing provider adapter (`sandbox` only). The row must change the day a real provider is chosen. | Low | The audit will catch a new outbound host; it cannot catch a vendor reached through an SDK with no literal host. |
| F8 | Mounts (Q-204i) and a real second-machine measurement remain invisible to every check here. | Known | Open. |
| F9 | The infra audit parses text with regular expressions, not HCL. A construct it does not know (a `dynamic` block, a module from the registry) is not judged. | Known | Mitigated by running `terraform validate` where a binary exists. |

## 4. Built to ..., say if wrong
- Built to: **online-safe scripts start at 028**; 001 to 027 are table rebuilds from before this story and are listed, not judged (`ONLINE_FROM` in `tools/upgrade_audit.py`). Say if the line should be elsewhere.
- Built to: a **trigger replaced in the same script is allowed**, a trigger removed is not. 028 replaces five. A replacement can tighten what the old build may write, so the audit reports the count and `docs/BLUE_GREEN.md` says a new trigger on an existing table needs a test of the old build's write; the audit does not fail on it.
- Built to: backups bucket expiry **35 days, noncurrent 7 days**: the nightly copies are kept 30 days (section 4 of `docs/RESIDENCY.md`) plus a few days of margin. Not tied to a variable. Say if the retention should follow `db_backup_retention_days` or a legal requirement.
- Built to: log retention allowed up to **400 days**, database backup retention **7 to 35 days** (35 is the RDS maximum). Numbers chosen to catch "unbounded" and "none", not a legal position.
- Built to: the audit's list of vendor hosts (`SUBPROCESSOR_HOSTS`) is explicit rather than inferred, so adding a connector forces a conscious edit of the list.
- Built to: the drill's projection is a straight line from this run and says so. At 2.3 MB the rate is dominated by process start, so it is not a forecast; REOS-52's measured 13.5 s for 360 MB plus 1 GB of attachments is the better anchor (the projection at 1 GB, about 75 s, is more pessimistic than that). It is shown so a reader sees how the RTO divides, not to promise a number.
- Built to: the guard in F2 is **pinned, not changed**.

## 5. Not done, by design (needs money, a cloud account or a Postgres provider)
Real cloud stacks and any `terraform apply`; managed Postgres (HA, point-in-time restore, failover); blue/green and online migrations exercised on real infrastructure; `terraform validate`; DPAs and contracts with sub-processors; EU email and AI endpoints; a support tool and access reviews; tenant provisioning; production-size restore measurement.

## 6. Verification run for this pass
`python3 tools/infra_audit.py` (infra rules and upgrade audit), `python3 tests/tools/test_infra.py` (24 tests), `python3 tests/reference/test_schema.py`, `dotnet build`, `dotnet test` of `ReleaseMgmt.DrDrill.Tests` (Regional) and `ReleaseMgmt.Infrastructure.Tests`. Results are in the pull request.
