# REOS-204 finish pass: what could be closed without a cloud account, money or a Postgres provider

Mode: code and IaC only. **The story is not done and this document does not say it is.** No schema change (`db/schema.sql` and `db/upgrades/` untouched). Findings keep the numbering of `docs/reviews/REOS-204.md`. Judgement calls are written "Built to ..., say if wrong".

## 1. Findings: state after this pass
| # | State | What changed |
|---|---|---|
| F2 restart trap | **Fixed and proven offline** | `UpgradeGuard.Classify`: an unknown migration that sorts after the newest known one means a newer build's expand step ran, so the build starts and skips `Database.MigrateAsync`; an older or interleaved unknown id is still refused. Proof: `ExpandOnlyMigratorTests` (old build = the schema at upgrade 027; scripts 028 to 036 run by the verb; the old build's start-up decision, its inserts, updates and deletes, column order and defaults, then the new build starting on the result and the object set equal to a fresh migration). `OnlineMigrationGuardTests` replaced: it used to pin the refusal. |
| F3 `migrate --expand-only` | **Built, tested on SQLite files** | `ReleaseMgmt.Api migrate --expand-only [--upgrades <dir>]` (`ExpandOnlyMigrator`). Plans the chain from the scripts' own guards, judges every script before running any (below 028 or any drop, rename, non-`ADD COLUMN` alter, `UPDATE`/`DELETE` of rows: refused, exit 2, nothing run), one transaction per script, a failure stops with exit 1 and leaves that step unapplied. Also run end to end through the built `ReleaseMgmt.Api.dll` on a database at 027: nine scripts applied, second run "Nothing to do". The module's migrate task (`command = ["migrate", "--expand-only"]`) now names a verb that exists. |
| F4 load balancer access logs | **Fixed in IaC, audited** | `aws_s3_bucket.alb_logs` (private, versioned, lifecycle `log_retention_days`, policy for `logdelivery.elasticloadbalancing.amazonaws.com` limited to this account's prefix) and an `access_logs` block on the `aws_lb`. New audit rules (`access-logs`, `retention`) with injected-defect tests. |
| F1 | Fixed earlier | unchanged |
| F5, F6, F7, F8, F9 | Unchanged | F9 is now mitigated for real: see section 2. |
| F10 (new) | Open, informational | The migrate verb needs `db/upgrades` inside the image. This repository has **no Dockerfile**, so nothing builds or ships the image; the verb takes `--upgrades <dir>`, default `<app>/db/upgrades`. Whoever writes the image must copy the directory. |
| F11 (new) | Open, known limit | The "ahead" start is safe only while the newer build's steps were expand-only (the verb and `tools/upgrade_audit.py` enforce that for scripts from 028). The guard cannot see a contract step; the procedure keeps contract steps for a release after no older build can start. |
| F12 (new) | Open | CI (`.github/workflows/ci.yml`) does not install Terraform, so `test_infra.py` skips the two Terraform tests there. Adding `hashicorp/setup-terraform` is a supply-chain choice for the owner, not made here. |

## 2. `terraform validate`
Terraform **1.17.3 could be installed**: `releases.hashicorp.com` is reachable through the proxy and the provider plugins (aws 5.100.0, random 3.9.1) download from the public registry. On a temporary copy of `infra/` (no backend, no credentials, no state, never `plan` or `apply`): `terraform fmt -check` found alignment problems in `main.tf` (fixed with `terraform fmt`), and `terraform validate` **passes on `envs/us` and `envs/eu`**. Added as `python3 tools/infra_audit.py --validate` (`terraform_validate`) and two tests in `tests/tools/test_infra.py` (the checked-in tree passes; a provider-schema error the text lint cannot see is found). Without a binary, or without a route to the registry, the check says so and the test is skipped; it is never counted as a pass. `validate` is not `plan`: it does not know instance classes, engine versions or quotas, so the first plan against a real account can still fail (Q-204h).

## 3. Acceptance lines that can be evidenced offline
| Line | Verdict | Evidence |
|---|---|---|
| "A new tenant is created in a chosen region and its data never leaves it (a test and a configuration audit)" | **Not met as worded. The part that can be shown offline is green.** | Nothing creates a tenant (Q-204f), so there is no create-tenant flow to test. Green: `ResidencyPolicyTests` (every kind of path for every tenant resolves inside the tenant's pinned region, a symbolic link into the other region is refused, a stack refuses a tenant pinned elsewhere, both checked-in stack configurations pass the residency audit and the host guard, the two stacks carry the same region table) and the configuration audit (`infra_audit.py`: host configuration under each stack's own root, no cross-region copy, logs, backups, support paths, the new load balancer logs). Both pass in this pass (982 Infrastructure tests, 28 tool tests). |
| "A restore drill meets the stated recovery objectives" | **Met, against provisional objectives, on SQLite.** | `RegionalRecoveryDrillTests`, both regions, passed in this pass: US RTO 7.1 s, EU RTO 7.0 s against 1 800 s (headroom about 1 793 s); recovery point: one backup interval of 900 s against RPO 1 200 s, 30 rows lost in each region. The objectives are a judgement (Q-204c), the data is 2 MB on one machine, and Postgres point-in-time restore and Multi-AZ failover are unmeasured. |

## 4. Built to ..., say if wrong
- Built to: **a database ahead of the build starts without migrating** and logs a warning, rather than refusing. The alternative (keep refusing, never restart the old colour) is the old behaviour; it makes a rollback that needs a fresh task impossible.
- Built to: "ahead" means **every unknown migration id sorts after the newest known id** (ordinal compare; ids are timestamps). Anything else is still refused.
- Built to: the verb refuses **below script 028** and any drop, rename, non-`ADD COLUMN` alter or row `UPDATE`/`DELETE`, judged for the whole plan before the first script runs. It does not run a contract step even with a flag; that is a release of its own.
- Built to: `ExpandOnlyFrom = 28` is a copy of `ONLINE_FROM` in `tools/upgrade_audit.py`; a test fails if they differ.
- Built to: the **ALB log bucket uses SSE-S3**, not the region's KMS key, because ALB log delivery cannot write to a KMS bucket. It is the only bucket that does; the audit allows exactly that exception for `alb_logs` and nothing else.
- Built to: CI unchanged (F12).

## 5. What still needs the owner to provide or pay for
Nothing below can be done from code. The story stays open until these are done or the owner reduces its scope.
1. **A cloud account per region** (an AWS account or organisation, US and EU, credentials, a state bucket per zone, a certificate, a domain) and the decision to spend: a first `terraform plan` and `apply`, expected fixes at that point, and the running cost of two regions (Q-204b, Q-204h). Also the choice of AWS itself.
2. **Managed Postgres.** The application cannot run on the database the module creates until the Postgres provider (REOS-198) exists. Needed for real HA, point-in-time restore, Multi-AZ failover, a Postgres restore drill, and online migrations under load. The expand verb and its audit are SQLite only.
3. **Contracts and DPAs with every sub-processor**, and EU paths for email (SendGrid) and AI providers (Q-204e).
4. **A tenant provisioning flow** (product work, with the owner's decision on where a tenant's region is stored, Q-204a, Q-204f) before the "new tenant in a chosen region" line can be tested as worded.
5. **A support tool, its access reviews and approvals** (Q-204d), an organisational decision.
6. **Recovery objectives a customer is promised** (Q-204c), and a restore measured on production-size data on real infrastructure.
7. **A container image and its Dockerfile** (F10), a real blue/green exercise with traffic (soak, failure injection, switch time), and whether CI should install Terraform (F12).
8. A decision on **F5** (a second EU region) and **F8** (volume mounts).

## 6. Verification run for this pass
`python3 tools/infra_audit.py --validate`, `python3 tests/tools/test_infra.py` (28 tests, Terraform tests ran), `python3 tests/reference/test_schema.py` (1842 passed), `python3 tests/reference/test_upgrades.py` (0 failures), `dotnet build` (0 errors), `dotnet test` of `ReleaseMgmt.Infrastructure.Tests` (982 passed) and `ReleaseMgmt.DrDrill.Tests` (7 passed). `dotnet build` reports four NU1903 warnings (`Microsoft.Bcl.Cryptography` 10.0.2 has a known high severity advisory): they come from the package reference, are not from this change, and were not touched. Nothing was applied and no cloud API was called.
