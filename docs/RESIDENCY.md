# Regional stacks and data residency (REOS-204)

Goal: an EU customer's data, backups, logs and support access stay in the EU. This file says what is built and tested, what the residency scope is, who the sub-processors are, and what is **not** done (nothing here has touched a cloud account).

**Status in one paragraph.** The runtime is still SQLite on one machine (no Postgres provider yet, REOS-198 is partial). So the enforcement that exists today is: a *region setting* by configuration, a policy that resolves every data, backup, log and support location inside a tenant's region and refuses anything else, a start-up guard that stops a mis-configured host, an audit command, a per-region restore drill with measured recovery time and data loss, and **infrastructure code for two regions that has been linted offline only**. The managed-Postgres, multi-AZ, WAF and CDN parts are code, not running infrastructure, and are unproven until someone applies them (section 9).

## 1. The model

- **Two stacks**, `us` (primary) and `eu`. Each is a complete deployment with its own database, key ring, secrets, attachments, backups and logs. Nothing is shared and nothing replicates between them.
- **A tenant has a region, stored on its row** (REOS-221, upgrade 037): `Tenants.Region`, `us` or `eu`, chosen when the tenant is created and **never changed**: the trigger `trg_Tenant_RegionFixed` refuses any edit, from any writer. `Residency:Tenants:<tenantId> = eu` still pins a tenant by configuration (a tenant with no entry takes `Residency:DefaultRegion`); the start-up guard and the audit refuse a row that disagrees with a pin. A tenant is only ever *written* on the stack of its region (`ResidencyPolicy.EnsureServedHere`); moving a tenant is an export from one stack and an import into the other, never a setting change.
- **Provisioning** (REOS-221): `POST /api/v1/tenants { name, slug, region, adminEmail, adminName }` creates the tenant, its first workspace and its first administrator (RTE) in one transaction, and with residency on creates the tenant's data, backup and log folders through `ResidencyPolicy.PathFor` only. It is the operator's (an administrator of the default tenant, the same convention as legal holds, Q-221a) and needs `Provisioning:Enabled=true` (default off: a self-hosted install has one tenant). A US stack asked for an EU tenant answers 422 `WrongRegionStack` and writes nothing; the operator creates it on the EU stack. The screen is Teams & settings > Workspace > Create a tenant (shown to the operator only). No endpoint edits a tenant's region or deletes a tenant.
- The **control plane** (which tenant lives where, who signs in where) is the operator's directory; the stacks do not call each other.

## 2. Configuration keys

| Key | Default | Meaning |
|---|---|---|
| `Residency:Enabled` | `false` | Off for self-hosted (nothing changes). On for each SaaS stack. |
| `Residency:StackRegion` | none | The region this deployment runs in (`us` or `eu`). |
| `Residency:DefaultRegion` | `us` | Region of a tenant with no pin. Must equal `StackRegion` on a running stack (the audit enforces it). |
| `Residency:Regions:<id>:DataRoot`, `BackupRoot`, `LogRoot`, `SupportRoot` | none | The four places a region keeps things (absolute directories, mounted volumes). Regions must not share or nest roots. |
| `Residency:Regions:<id>:ProviderRegions` | none | Cloud regions of that zone, comma separated. A cloud region belongs to one zone; `eu-...` only under `eu`. |
| `Residency:Tenants:<tenantId>` | none | Pins a tenant to a region by configuration (a tenant's stored `Tenants.Region` is pinned at start-up and when it is created). |
| `Provisioning:Enabled` | `false` | Switches on `POST /api/v1/tenants` (the operator creates tenants with a region). |
| `Residency:Objectives:RpoSeconds` / `RtoSeconds` | `1200` / `1800` | The stated recovery objectives (provisional, Q-204c). |

Checked-in examples: `infra/stack-config/us.json` and `eu.json` (identical region tables; the test `Both_stacks_carry_the_same_region_table...` keeps them so).

## 3. What enforces it (and where it is tested)

| Mechanism | What it refuses | Test |
|---|---|---|
| `ResidencyPolicy.PathFor(tenant, kind, relative)` | A path that is rooted, climbs out of the tenant's folder, reaches a sibling tenant, or (after resolving symbolic links) lands in another region's root. Tenant ids must be `[a-z0-9-]` so an id cannot shape a path. | `ResidencyPolicyTests` (every kind x every tenant x adversarial paths, including a symbolic link into the other region) |
| Start-up guard `ResidencyPolicy.Enforce` (first thing after configuration is read) | With `Residency:Enabled`, a host whose database, key ring, secrets, KEK directory, attachments, backups or logs resolve outside its own region's matching root (or are left at a relative default) **does not start**. | `ResidencyPolicyTests` (backup in the other region; default data directory left in place) and the drill, which starts the real API under the guard |
| `dotnet ReleaseMgmt.Api.dll residency-audit` | The configuration audit: the same checks as the guard against the effective configuration, one line per finding, exit 1 on any. Run it in the release pipeline and after any configuration change. | `ResidencyPolicyTests` (`AuditStack`) |
| Start-up guard `ResidencyPolicy.EnforceStoredTenants` (REOS-221) | With `Residency:Enabled`, a database that holds a tenant whose stored region is not the stack's region, is not a defined region, or differs from a configuration pin **does not start**. Stored tenants are then pinned to their stored region. | `TenantProvisioningTests` |
| `residency-audit` (tenants, REOS-221) | Opens the stack's database read-only and reports each tenant stored in the wrong region (`tenant-in-stack-region`), in an undefined region, or contradicting a configuration pin. A new EU tenant on an EU stack is clean; a US tenant in an EU database is a finding and exit 1. Checked by hand against a real database file and `infra/stack-config/eu.json` (2026-12-18). | `TenantProvisioningTests` (`AuditTenants`) |
| `trg_Tenant_RegionFixed` + the `Region IN ('us','eu')` CHECK | A tenant created in any other region word, and any change of a tenant's region, by anyone. | `tests/reference/test_schema.py` (upgrade 037), `tests/reference/test_upgrades.py` |
| `ResidencyPolicy.Audit` | Nested or shared region roots, a cloud region listed under two zones or under the wrong zone, a tenant pinned to an undefined region. | `ResidencyPolicyTests` |
| `tools/infra_audit.py` (CI) | The infrastructure code naming a region outside its zone, a second provider or alias, any replication or cross-region copy, a CloudFront-scope WAF, an unencrypted or public store. **Logs:** a log group with no or unbounded retention, a container logging to another region, a database exporting no logs, log shipping or a multi-region trail, no lifecycle on the log and backup buckets. **Backups:** retention outside 7 to 35 days, no backup window or final snapshot, a snapshot copy. **Support paths:** SSH or RDP ingress, an internet-facing rule that is not HTTPS on the load balancer, a bastion host or key, a task role without the explicit deny for every other region. **Host configuration** (`infra/stack-config/*.json`): every data, key, secret, attachment, backup and log path under this region's own matching root, no path into the other region, the same region table and objectives in both stacks. **Load balancer access logs:** an `access_logs` block writing to the stack's own `alb_logs` bucket, which is private, versioned, expires with `log_retention_days` and grants only the load balancer log-delivery service (SSE-S3, because ALB log delivery cannot write to a KMS bucket: the one deliberate exception). **Sub-processors:** every outbound host the code names is on the list in section 5, the hosting row names the EU stack's region, the CDN row agrees with `enable_cdn`, every open row cites a question that exists. | `tests/tools/test_infra.py` (clean tree passes; each defect kind is injected and found) |
| `tools/upgrade_audit.py` (also run by `infra_audit.py`) | An upgrade script from 028 on that is not additive (drop, rename, rebuild, a required column without a default, a trigger removed), scripts that do not chain or name a table a later script creates. See `docs/BLUE_GREEN.md`. | `tests/tools/test_infra.py` (`UpgradeScripts`: each defect kind is injected and found) |
| Infrastructure itself | `aws_region` validated per environment; `terraform_data.residency_guard` precondition in the module; task role policy with an explicit `Deny` for every other region. | audited by `infra_audit.py`; **not applied** |

### What this cannot do (said plainly)
- It checks configuration and file locations, not where a cloud account actually puts bytes. Only the infrastructure audit and a human reading the account can say that.
- It does not see inside a container image, a vendor's systems or a customer's integration (section 5).
- A person with the database file on a SQLite stack can read every tenant on it (docs/TENANCY.md); residency is per stack, and isolation between tenants of one stack is the tenancy layers, not this.
- Provisioning proves residency for what this code writes: the rows, and the folders it creates. It cannot see a cloud account, a restore that puts another region's database on this stack (the start-up guard and the audit then refuse it), or a person who copies files by hand.

## 4. Residency scope

| Scope | In the region | How it stays |
|---|---|---|
| **Primary data** | Database (SQLite now; managed Postgres Multi-AZ in the stack code), key ring, per-tenant KEKs and credentials, attachments, evidence packs and exports (S3 in the region) | Roots in the policy; start-up guard; no replica, no global table (audited in code) |
| **Backups** | Application backups (15-minute SQLite online backups, nightly 30 days) in the region's backup root; Postgres automated backups and point-in-time restore inside the same region; the off-box copy of key ring, secrets and attachments in the backup root | Backup root is a region root; the guard checks `Backup:Directory`; no cross-region backup copy exists in the code (audited); restore drill reads only from the region's root |
| **Logs** | Application log file in the log root; CloudWatch group and log bucket in the region; the database's exported logs | `Logging:File` checked by the guard; log group and bucket in the stack module. Logs already scrub tokens and one-line every value (SEC-B10, SEC-D5); they can still carry business text, so they are in scope |
| **Support tooling** | Support staff open a tenant's data only through the support root and the region's own admin path (a bastion or SSM session in that region); a US account cannot read the EU stack | The policy has a `SupportRoot` and `PathFor(..., Support)`; **no support tool exists yet** and staff identity and access reviews are an organisational control (Q-204d) |

## 5. Sub-processors

The list for a tenant's region. "Customer-directed" means the customer connects its own account and chooses to send data; ReleaseOS only calls it from the stack the tenant is on.

| Sub-processor | Purpose | Data | EU stack | Notes |
|---|---|---|---|---|
| Amazon Web Services | Hosting: compute, database, cache, queue, object storage, key service, WAF, logs | All tenant data | `eu-central-1` (Frankfurt), standby in the same region (Multi-AZ) | Region list is `ProviderRegions`. The assumed provider (docs/proposals/pricing-and-infrastructure.md); not yet contracted |
| Email provider (SendGrid, if `Notifications:Email:Provider=SendGrid`) | Outbound notification email | Recipient address, release title and key, decision text | the vendor's EU host (the EU stack's `Notifications:Email:ApiBase`); **the host refuses to start with the US host**. Needs an EU-regional SendGrid account | Open (Q-204e). SMTP to a relay the operator runs in the EU is the residency-safe choice and is the default provider. Agreement not signed, owner action (Q-222a). Detail: `docs/SUBPROCESSORS.md` |
| Jira / ServiceNow / GitHub / Slack / Microsoft 365 | Customer-directed connectors | What the customer maps | Customer's own accounts; their regions are the customer's | Calls leave from the tenant's stack; ReleaseOS holds the credential in the stack's KMS-wrapped store |
| AI features (if enabled) | Drafts and summaries | Prompt content the customer allows | **Off by default**; **no EU endpoint is approved, so an EU stack refuses the call** until `Residency:Endpoints:eu:Ai:Anthropic` names one | Open (Q-204e, Q-222b); agreement not signed, owner action; no AI call is made unless the workspace opts in. Detail: `docs/SUBPROCESSORS.md` |
| CDN (CloudFront), optional | Static web assets only | None (no tenant data, no API traffic); IP addresses reach edge locations | Off by default in the EU stack (`enable_cdn=false`); when on, `PriceClass_100` (North America and Europe edges) | Edge locations are global by nature. See section 6 |
| Payment, support desk, product analytics | Not built | n/a | n/a | Added to this list when they exist |

## 6. Decisions inside the stack code (say if wrong, Q-204b)
- **WAF is regional, on the load balancer.** A CloudFront-scope web ACL can only be created in `us-east-1`; using it would put an EU stack's edge rules in the US. The audit refuses `scope = "CLOUDFRONT"`.
- **The CDN fronts static assets only** (the web bundle), from an S3 origin that holds no tenant data. API and SignalR traffic goes to the regional load balancer. In the EU stack it is off until the owner decides whether edge-IP processing outside the EU is acceptable.
- **Per-tenant keys** stay in the region's KMS (`Secrets:Kms:Provider=Aws`, REOS-202); the KMS key is single-region (`multi_region = false`).
- **State** for each environment goes to a state bucket in its own zone (`backend.hcl.example`; real values are never committed).

## 7. Blue/green deploys with online schema migrations (as coded)
Two ECS services and two target groups per stack; `active_color` chooses which the HTTPS listener forwards to. A deploy: (1) roll the idle colour with the new image and let its `/healthz` pass; (2) run the **migrate** task definition (`migrate --expand-only`) against the live database: additive changes only; (3) switch `active_color`; (4) a later release runs the contract step. The `migrate --expand-only` verb **does not exist in the API yet**: today's migrations run at start-up and are not split into expand and contract (Q-204g). The deployment circuit breaker rolls a failing colour back. The full procedure, the rules a schema change must meet (proved offline for upgrade scripts 028 on by `tools/upgrade_audit.py`) and one trap found while writing it (an old-colour task cannot *restart* after an expand step) are in `docs/BLUE_GREEN.md`.

## 8. Restore drill per region

`dotnet test tests/ReleaseMgmt.DrDrill.Tests --filter FullyQualifiedName~Regional` (CI runs it with the other tests; about 20 s a region). `DR_REGION_REPORT=<file>` also writes JSON per region. It builds on the REOS-52 drill (`docs/DR_DRILL.md`): same real API process, same restore CLI.

For each region it: starts the real API under the residency guard with every location from the policy; takes a backup into the region's backup root and copies key ring, secrets and attachments there; destroys the region's data; restores from the region's backup root and starts the API (**RTO**: loss to healthy `/healthz` and data served); separately runs three simulated hours with a manual clock, the real `BackupService` every 15 minutes and a write every 30 seconds, and loses the region one second before the next backup (**RPO**: age of the newest write the restored database lacks, rows lost); then checks that every file created is under the region's roots, **nothing was written under the other region's roots**, and the process working directory holds no data, key, credential or log file.

Stated objectives (provisional, Q-204c): **RPO 1 200 s** (20 minutes), **RTO 1 800 s** (30 minutes).

Result on the build machine (2026-12-05, 4 vCPU Linux container, tiny data set of 2 MB, one run each, SQLite on local disk):

| Region | RTO measured | RPO measured (loss one second before next backup) | Rows lost | RPO by design (interval + longest backup) | Objectives met |
|---|---:|---:|---:|---:|---|
| `us` | 5.75 s | 900 s | 30 | 900.05 s | yes |
| `eu` | 5.48 s | 900 s | 30 | 900.05 s | yes |

The report now also gives, per region: the headroom against each objective, each step's share of the RTO, the RTO split into the part that grows with data (restore, copy-back) and the part that does not (API start, health, data check), and a straight-line projection to 100 MB, 1 GB and 10 GB marked as extrapolation, not measurement (`DR_REGION_REPORT` carries the same as JSON). The objectives are printed as provisional (Q-204c). The drill also fails if the measured loss exceeds the by-design worst case.

How to read it: the RPO figure is the 15-minute backup interval, as designed; the margin to 1 200 s is the allowance for the backup and the off-box copy. The RTO is for a **2 MB** database; the REOS-52 drill measured 13.5 s for 360 MB with 1 GB of attachments, and the same scaling applies. **Not measured:** a real second machine, a network copy between a volume and the backup root, Postgres point-in-time restore, Multi-AZ failover, restoring a *managed* snapshot. Those need real infrastructure (section 9).

## 9. Not done (also in docs/QUESTIONS.md, Q-204)
Nothing was applied, no cloud API was called, no credentials were used. `terraform fmt -check` and `terraform validate` now pass on both environments (`python3 tools/infra_audit.py --validate`, real Terraform on a temporary copy, no backend or credentials; `plan` and `apply` were never run). Not done: a real EU and US stack; managed Postgres and so the Postgres restore drill; Multi-AZ failover test; WAF, CDN and blue/green exercised on real infrastructure (the expand-only verb exists and is tested on SQLite files only); a support tool and access reviews; contracts and a DPA with each sub-processor; EU email and AI endpoints; measured RTO/RPO on production-size data.
