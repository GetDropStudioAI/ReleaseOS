<!-- Appendix to docs/reviews/FABLE-REVIEW-2026-12.md. Area reviewer's full notes, verbatim apart from path clean-up. Severities here are the area reviewer's first rating; the canonical rating is the table in the main document. -->

# PLAT review: platform, supply chain, CI, front end

Date 2026-12-20. Read-only review of `/home/user/ReleaseOS` (HEAD of the checked-out branch). Nothing in the repo was changed (`git status` clean before and after).

## What ran, what could not

| Check | Result |
|---|---|
| `python3 tools/infra_audit.py` | exit 0: "infra audit clean: 6 .tf file(s), zones us, eu"; "upgrade audit clean: 38 scripts" |
| `python3 tests/tools/test_infra.py` | 29 tests OK, **2 skipped** (the two terraform tests: no binary) |
| `python3 tools/infra_audit.py --validate` | exit 0 but prints "terraform/tofu is not installed: validate NOT run". Tool read first: it copies `infra/` to a `tempfile.TemporaryDirectory` and never writes the repo. Terraform was not installed here and I did not install it, so **fmt/validate were not run in this review** |
| OSV (`api.osv.dev/v1/querybatch`, 23 direct NuGet package@version) | reachable; **0 advisories** for every pinned direct version. Control query `Microsoft.Bcl.Cryptography@10.0.2` returned GHSA-jhxf-6qff-p2jg, so the query works; the repo pins 10.0.16 (clean). Transitive NuGet packages were **not** checked (no `dotnet`, no lock file to read them from) |
| `npm audit --package-lock-only --json` in a scratch copy of `src/ReleaseMgmt.Web` | exit 1: **1 critical, 1 high** (PLAT-08) |
| same for `tests/e2e` | 0 vulnerabilities |
| `npm outdated --package-lock-only` (web) | @microsoft/signalr 10.0.11 (latest 11.0.0), lucide-react 1.52.0 (latest 1.94.0), react/react-dom lock 19.3.0 vs 19.3.1; echarts current |
| `dotnet build/test`, `docker build`, `terraform` | not available: not run |

## Findings

### PLAT-01: The image plus the Terraform task definition cannot start the product (five independent start-up refusals, and the database it would use is an ephemeral SQLite file, not the RDS instance)
- Severity: High
- Evidence: `infra/modules/region/main.tf:430-437` (the only env vars: `Residency__Enabled`, `Residency__StackRegion`, `Residency__DefaultRegion`, `Tenancy__RequireTenantContext`, `Secrets__Kms__Provider=Aws`, `DEPLOY_COLOR`; no `secrets` block); `Dockerfile:40-43` (`Db__Path=/app/data/releasemgmt.db`, no `Db__Provider`); app side:
  1. `src/ReleaseMgmt.Api/AllowedHostsGuard.cs:24-28` throws outside Development when `AllowedHosts` is empty; `appsettings.json` has no `AllowedHosts`; infra never sets it.
  2. `src/ReleaseMgmt.Api/Auth/KeyRingEncryption.cs:57-63` refuses to start without `DataProtection:Certificate:Path|Thumbprint` (or `AllowUnprotectedKeys`); infra sets none and mounts no certificate.
  3. `Program.cs:100` `ResidencyPolicy.Enforce(config)` with `Residency:Enabled=true` but no `Residency:Regions:*` (only in `infra/stack-config/*.json`, which nothing loads into the task) -> `ResidencyPolicy.cs:261` "'eu' is not a defined region".
  4. `Secrets__Kms__Provider=Aws` -> `SecretsServiceCollectionExtensions.cs:40,46-47` "no IAwsKmsClient is registered. This build contains no cloud SDK" (resolved at start by `KmsProviderCheck`).
  5. `Db:Provider` is never set, so `DbSettings.cs:21-23` picks SQLite at `/app/data` on Fargate ephemeral storage: each of the 3 tasks (2 active + 1 idle colour) gets its own empty database that is lost at every task replacement; the Multi-AZ RDS instance, its password (`random_password.db_master`, never written to the `reos-*/app` secret) and `iam_database_authentication_enabled` are unused (the task role has no `rds-db:connect`).
  6. If `Db__Provider=Postgres` is added: `Program.cs:301` calls `PgSchemaMigrator.LoadSchema`, which needs `Db:Postgres:SchemaFile` or `python3` + `tools/gen_pg_schema.py` found above the app dir (`PgSchemaMigrator.cs:23-33`). The runtime image has neither (Dockerfile copies only `db/upgrades`, `db/schema.sql`; `.dockerignore` excludes `tools/`), so the host throws at first start.
  7. `aws_ecs_task_definition.migrate` (`main.tf:504-529`) has no environment at all and runs `migrate --expand-only`, which is SQLite-only (`Program.cs:76`, exit 2 on Postgres) against a fresh ephemeral file: a no-op.
- Scenario: first `terraform apply` + deploy: every task exits at start (circuit breaker rolls back). An operator under pressure "fixes" it with `DataProtection__AllowUnprotectedKeys=true`, `Secrets__Kms__Provider=Local`, `Residency__Enabled=false` and a wildcard-ish `AllowedHosts`; the product then "works" on per-task SQLite files: sessions, key rings, tenant KEKs and all customer data differ per task and vanish on redeploy, while backups (`Backup:Directory=/app/data/backups`) are on the same ephemeral disk.
- Fix: decide the SaaS runtime contract and encode it: `Db__Provider=Postgres` + connection string via ECS `secrets` (Secrets Manager, `manage_master_user_password=true`), ship a pre-generated `schema.pg.sql` in the image and set `Db__Postgres__SchemaFile`, set `AllowedHosts`, mount the key-ring certificate (or implement a KMS-backed key-ring protector), register an `IAwsKmsClient`, pass the region table (bake `infra/stack-config/<zone>.json` as `appsettings.Production.json` or env), shared storage (EFS/S3) for attachments, exports, key ring. Add a test that boots the host with exactly the env the task definition sets.
- Effort: L
- Schema change: no   - Needs human decision: yes
- Status vs prior reviews: partly previously noted (docs/reviews/REOS-204-finish.md section 5 item 2 "the application cannot run on the database the module creates"; RUNBOOK section 20.1.5; BLUE_GREEN.md section 5), still open. Items 1-4 and 6 (config keys never set; python/schema generator missing from the image now that REOS-198/224 made Postgres a runtime provider) are new.

### PLAT-02: Task role may create and schedule deletion of any KMS key in the account/region, including the stack's single data key
- Severity: High
- Evidence: `infra/modules/region/main.tf:379-388`: `Action = ["kms:Decrypt","kms:Encrypt","kms:GenerateDataKey","kms:DescribeKey","kms:CreateKey","kms:ScheduleKeyDeletion"]`, `Resource = "*"`, only condition `aws:RequestedRegion`. `aws_kms_key.data` (line 31) encrypts RDS, Performance Insights, Valkey, SQS, all five buckets, Secrets Manager and the log group. The same role is attached to the migrate task.
- Scenario: any code-execution or credential-theft bug in the API (or a malicious image) calls `ScheduleKeyDeletion` on the data key (and any other key in the region). 7 to 30 days later the database, every backup/snapshot, evidence packs and logs are unreadable in one stroke: every recovery copy is encrypted by the same key. No alarm exists (PLAT-05). Also `kms:Decrypt` on `*` lets the app decrypt data of any other workload sharing the account.
- Fix: scope `Decrypt/Encrypt/GenerateDataKey/DescribeKey` to `aws_kms_key.data.arn` plus tenant keys by alias/tag condition (`kms:RequestAlias` / `aws:ResourceTag/Purpose=tenant-kek`, alias prefix `reos-tenant-` = `Secrets:Kms:KeyPrefix`); allow `ScheduleKeyDeletion` only on keys tagged as tenant KEKs; add an explicit Deny for `ScheduleKeyDeletion`/`DisableKey`/`PutKeyPolicy` on the data key; separate role for the migrate task; give the data key an explicit key policy.
- Effort: S
- Schema change: no   - Needs human decision: no
- Status vs prior reviews: new

### PLAT-03: No outbound path and no route tables: the stack cannot pull the image or reach AWS APIs
- Severity: Medium
- Evidence: `infra/modules/region/main.tf:44-72` (VPC, 6 subnets, IGW; no `aws_route_table`, `aws_nat_gateway`, `aws_vpc_endpoint`; grep finds none). ECS service uses private subnets with default `assign_public_ip=false` (`main.tf:486-489`).
- Scenario: the ALB in "public" subnets has no route to the IGW; Fargate tasks cannot reach ECR, CloudWatch Logs, Secrets Manager, KMS, SQS, Jira/Slack. Deploy fails. When fixed in a hurry the likely shortcut is `assign_public_ip=true` on the app tasks.
- Fix: route tables (public -> IGW), NAT per AZ or interface endpoints (ecr.api, ecr.dkr, logs, secretsmanager, kms, sqs) + S3 gateway endpoint; prefer endpoints + a NAT restricted by an egress proxy/allow-list (the app SG allows 0.0.0.0/0:443, which is also the SSRF blast radius).
- Effort: M
- Schema change: no   - Needs human decision: yes (cost, Q-220h)
- Status vs prior reviews: previously noted in docs/reviews/REOS-220.md (F13), still open

### PLAT-04: Database master password lives in Terraform state; state backend example has no locking and no dedicated key
- Severity: Medium
- Evidence: `main.tf:157-160,178` (`random_password.db_master` -> `password = random_password.db_master.result`); no `manage_master_user_password`, no `aws_secretsmanager_secret_version`; `infra/envs/*/backend.hcl.example` has `encrypt = true` only (no `use_lockfile`/`dynamodb_table`, no `kms_key_id`); `.gitignore` has no entry for `backend.hcl`, `*.tfstate*`, `.terraform/`, `*.tfvars`, `plan.tfplan` although RUNBOOK 20.2 tells the operator to create `backend.hcl` and `plan.tfplan` inside `infra/envs/<zone>`.
- Scenario: anyone with read on the state bucket (or a `plan.tfplan`/local state accidentally committed with `git add -A`) gets the `reos_host` superuser password of the regional database. Two concurrent applies corrupt state (no lock).
- Fix: `manage_master_user_password = true` + `master_user_secret_kms_key_id` (password never in state), or IAM auth only; add `use_lockfile = true` and `kms_key_id` to the backend examples; add the Terraform ignores to `.gitignore`; commit `.terraform.lock.hcl` per env (PLAT-13).
- Effort: S
- Schema change: no   - Needs human decision: no
- Status vs prior reviews: partly noted (RUNBOOK 20.1.3 says the state holds the password and must be locked); the missing lock setting, the .gitignore gap and the fix are new

### PLAT-05: No audit trail or network logging in the regional stack; WAF has no logs
- Severity: Medium
- Evidence: `infra/modules/region/main.tf`: no `aws_flow_log`, `aws_cloudtrail`, `aws_guardduty_detector`, `aws_config_*`, `aws_wafv2_web_acl_logging_configuration`, no CloudWatch alarms. `tools/infra_audit.py:54-55,61-62` forbids multi-region trails and aggregators (correct for residency) but nothing requires a single-region trail. WAF `sampled_requests_enabled = false` on every rule (`main.tf:548,565,571`).
- Scenario: PLAT-02's `ScheduleKeyDeletion`, a changed security group, or S3 `DeleteObject` on the evidence bucket by the task role leaves no record reviewable by the operator; a blocked/allowed WAF request cannot be investigated; SOC 2-style customers ask for exactly this.
- Fix: single-region CloudTrail (management + S3 data events on evidence/backups) into the `logs` bucket with log-file validation; VPC flow logs to the regional log group; WAF logging to an `aws-waf-logs-*` group in region with redacted `cookie`/`authorization` headers; alarms on KMS `ScheduleKeyDeletion`/`DisableKey`, root use, SG changes. Extend `infra_audit.py` to require them.
- Effort: M
- Schema change: no   - Needs human decision: no
- Status vs prior reviews: new

### PLAT-06: Behind the ALB the app ignores X-Forwarded-*: every client is the load balancer
- Severity: Medium
- Evidence: `src/ReleaseMgmt.Api/Auth/ProxyHeaders.cs:13-22` trusts loopback only unless `Proxy:KnownProxies`/`Proxy:KnownNetworks` is set; `main.tf:430-437` sets neither; target group protocol is HTTP (`main.tf:455-457`).
- Scenario: per-IP brakes (ICS feed brake, sign-in/receiver lockouts, public API limits keyed by address) count all users as one ALB node address: one abusive client locks out everyone, or the brake never isolates the attacker; security log lines record the ALB IP; OIDC/SSO builds `http://` return addresses and `UseHsts` never emits the header because the request scheme is http (SEC-E5 regression in this deployment shape). Only the WAF rate rule sees real IPs.
- Fix: set `Proxy__KnownNetworks__0 = var.vpc_cidr` (better: the three public-subnet CIDRs) in the task definition; add `Sso__PublicBaseUrl`/`App__PublicBaseUrl`; consider HTTPS target groups.
- Effort: S
- Schema change: no   - Needs human decision: no
- Status vs prior reviews: regression of SEC-E5 (docs/security/scan-config-supplychain.md) for the container/Terraform shape, which did not exist at that scan

### PLAT-07: Stored HTML injection through ECharts tooltip formatters (train title, runbook step title)
- Severity: Medium
- Evidence: `src/ReleaseMgmt.Web/src/analyticsCharts.ts:55` ``return `${titles[i]}<br/>slip ${fmt(slip[i])} d` `` with `titles = recs.map(r => s(r.Title))`; same pattern at `:104` and `:135` (`${titles[i]}` and `worst ${s(r.worst_step)}`). `AnalyticsChart.tsx:10,37` uses `TooltipComponent` with no `renderMode`, so ECharts' default `html` mode assigns the formatter's return value as innerHTML. No escaping helper is applied (the file's `esc` lives in `analyticsExport.ts` and is used only for the SVG title).
- Scenario: a user who can name a train or a runbook step (RTE / Release Manager, or a CSV import, or a public API token with write scope) stores `Q4 <form action="/auth/..."><input ...>` or `<style>` / `<a href>` markup. When an executive or Governance Officer hovers the M2/M9/M12 bar, the markup is rendered in the page. The page CSP (`RequestSecurity.cs:58-59`: `script-src 'self'`, `form-action 'self'`, `img-src 'self' data: blob:`) blocks script, inline handlers and off-site exfiltration, so this is HTML/CSS injection (UI redress, fake prompts, defacing the dashboard), not script execution; it becomes full XSS the day the CSP is relaxed or absent (e.g. static assets served from the planned CDN bucket, `enable_cdn=true` in US, where the API's CSP header is not applied).
- Fix: escape in the three formatters (`echarts.format.encodeHTML` or the existing `esc`), or set `tooltip.renderMode: 'richText'` in `base()`; add a unit test in `tests-unit` with a `<img>` title; CSP stays as the second layer.
- Effort: S
- Schema change: no   - Needs human decision: no
- Status vs prior reviews: new (SECURITY_SCAN.md states "XSS ... checked clean")

### PLAT-08: npm audit: Vite dev-server RCE advisory (critical, dev) and ws DoS (high, transitive of @microsoft/signalr)
- Severity: Medium
- Evidence: `src/ReleaseMgmt.Web/package-lock.json`: `vite` 8.3.3 (dev, direct; GHSA-p4f5-76q4-ffq7 "Network-exposed development server permits remote code execution", range >=8.3.0 <8.3.7); `ws` 7.5.13 (transitive of `@microsoft/signalr` 10.0.11, a prod dependency; GHSA-37g9-w4hg-h9qr, CVSS 7.5, range <7.5.14). Both `fixAvailable: true`. `tests/e2e`: 0.
- Scenario: Vite: `vite.config.ts:18` binds `127.0.0.1` and `start.py` does not pass `--host`, so the advisory's precondition (network-exposed dev server) is not met by default; it bites a developer who runs `vite --host` or a CI runner/Codespace that forwards the port. `start.py` is also how the e2e suites run in CI. ws: only used by the SignalR client under Node (not in the browser bundle, which uses the native WebSocket), so production exposure is nil; it matters to Node-side tests/tools.
- Fix: `npm update vite ws` (vite >= 8.3.7, ws >= 7.5.14) and commit the lock; add `npm audit --audit-level=high` (both lock files) to CI (PLAT-10).
- Effort: S
- Schema change: no   - Needs human decision: no
- Status vs prior reviews: new (scan of 2026-09-30 reported 0; D39 "no Dependabot, by hand" means nothing surfaced these since)

### PLAT-09: Container hardening gaps in the image and task definition
- Severity: Medium
- Evidence:
  - `Dockerfile:7,16,28` base images by mutable tag (`node:22-bookworm-slim`, `mcr.microsoft.com/dotnet/sdk:10.0`, `aspnet:10.0`), `# syntax=docker/dockerfile:1` floating; `variables.tf:24-27` asks for a digest-pinned app image while its own bases are not. `apt-get install curl` unpinned (`Dockerfile:29-30`).
  - `/app/logs` is written by Serilog (`Program.cs:95`, default `logs/releasemgmt-.log` relative to `/app`) but only `/app/data` is a `VOLUME` (`Dockerfile:39,46`): logs grow in the writable layer, and `readonlyRootFilesystem` cannot be turned on. Task definitions (`main.tf:417-447`) set no `readonlyRootFilesystem`, no `linuxParameters.capabilities.drop`, no `user`, no container `healthCheck`, no `stopTimeout`; logs also go to awslogs, so the file sink is a duplicate holding tenant data on ephemeral disk.
  - `appsettings.Development.json` ships in the image (publish output; RUNBOOK section 4 confirms) and `tools/build_image.py:29` runs the image with `ASPNETCORE_ENVIRONMENT=Development`: one env var turns on loopback `AllowedHosts`, demo seeding (`Program.cs:330`) and removes the key-ring and AllowedHosts guards. Dev sign-in still needs loopback + `Auth:DevLogin:Enabled` (SEC-B1/B2), so this is hardening, not a bypass.
  - No image build, scan or SBOM anywhere in CI; RUNBOOK 20 states "the image has never been built or run".
- Scenario: a rebuilt image silently picks up a different base (supply chain); a compromised process can write anywhere under `/app` it owns... (it owns only data/logs: good) and fill the task's disk with logs; an operator copies the smoke-test command line into a real environment.
- Fix: pin bases by digest (`FROM ...@sha256:`) with the tag as a comment, like the workflow actions; `ENV Logging__File=/app/data/logs/...` or console-only logging in containers; set `readonlyRootFilesystem=true` + tmpfs `/tmp`, drop all capabilities, ECS `healthCheck`; exclude `appsettings.Development.json` from publish (`<Content Update=... CopyToPublishDirectory="Never">`) and have the smoke test pass explicit settings instead of Development; add a CI job that builds, runs `--smoke`, and scans (trivy/grype) the image.
- Effort: M
- Schema change: no   - Needs human decision: no
- Status vs prior reviews: "never built / no CI build" previously noted in RUNBOOK section 20, still open; the rest new

### PLAT-10: CI has no security jobs and no regression guard for its own hardening
- Severity: Medium
- Evidence: all six workflows in `.github/workflows/`: no `dotnet list package --vulnerable`, `npm audit`, OSV, gitleaks/secret scan, CodeQL/Semgrep, SBOM or image scan step (grep for audit|vulnerable|gitleaks|codeql|sbom|trivy: only the infra audit). `tests/tools/test_workflows.py:14-24` checks only "parses and has jobs": nothing asserts `permissions: contents: read`, SHA-pinned `uses:`, or absence of `pull_request_target`. `tests/tools/test_dockerfile.py` and `test_workflows.py` are run by `tools/regress.sh` only, not by CI. No Dependabot/Renovate (D39, deliberate); `oxlint` (`npm run lint`) is never run in CI. `dotnet build` in CI does not fail on NU190x (no `TreatWarningsAsErrors`/`NuGetAuditMode=all` in any csproj; no `Directory.Build.props`), and REOS-204-finish.md section 6 records NU1903 warnings sitting unnoticed until someone bumped the package.
- Scenario: the one-off scan of 2026-09-30 is the only dependency/secret/SAST evidence; PLAT-08 appeared since and nothing flagged it. A future edit that swaps a SHA for `@v5` or adds `permissions: write-all` passes every check.
- Fix: one `security` job (ubuntu, PR + nightly): `dotnet list package --vulnerable --include-transitive` failing on any hit, `npm audit --audit-level=high` for both lock files, gitleaks, CodeQL or Semgrep, CycloneDX SBOM as artifact, image build + scan. Extend `test_workflows.py` to assert top-level `permissions == {contents: read}`, every `uses:` matches `@[0-9a-f]{40}`, and no `pull_request_target`/`workflow_run`; run it and `test_dockerfile.py` in CI. Add `Directory.Build.props` with `NuGetAuditMode=all`, `NuGetAuditLevel=moderate`, `WarningsAsErrors=NU1901;NU1902;NU1903;NU1904`.
- Effort: M
- Schema change: no   - Needs human decision: yes (D39 no-Dependabot decision interacts)
- Status vs prior reviews: new (SEC-E3 fixed the pins/permissions; nothing keeps them or the dependency state checked)

### PLAT-11: NuGet restore is not reproducible: no lock files, no central package management, floating SDK
- Severity: Low
- Evidence: no `packages.lock.json`, `Directory.Packages.props`, `Directory.Build.props`, `nuget.config` or `global.json` in the tree (`git ls-files`). Direct versions are exact (list below) but transitive versions resolve at restore time; CI uses `dotnet-version: 10.0.x`; Dockerfile `sdk:10.0`. ClosedXML is referenced in both Api and Infrastructure csproj (same version today, can drift). Microsoft packages are on mixed patch levels (ASP.NET/EF 10.0.12, SignalR.Client 10.0.13, Bcl.Cryptography 10.0.16).
- Scenario: two builds of the same commit ship different transitive assemblies; a dependency-confusion or yanked-package event cannot be detected; no source mapping restricts feeds to nuget.org.
- Fix: `RestorePackagesWithLockFile=true` + `dotnet restore --locked-mode` in CI and Dockerfile; `Directory.Packages.props`; `nuget.config` with `<clear/>` + nuget.org and package source mapping; `global.json` with `rollForward: latestPatch`.
- Effort: S
- Schema change: no   - Needs human decision: no
- Status vs prior reviews: new

### PLAT-12: Workflow hygiene: no timeouts/concurrency on the main CI, checkout keeps the token, unpinned pip and service images
- Severity: Low
- Evidence: `ci.yml` (249 lines): no `timeout-minutes` on any job (comment at `:14-15` records a 3.5 h Windows job and a lost runner; default limit is 360 min x 14 matrix jobs) and no `concurrency` group (every push to a PR starts 14 more jobs without cancelling the previous ones); `ef-postgres-spike.yml`, `schema-oracle-postgres.yml` also have no timeout. `actions/checkout` is used without `persist-credentials: false` in all six. `schema-oracle-postgres.yml:54` `pip install -r tests/reference/requirements-postgres.txt` where the file is `psycopg2-binary>=2.9` (floating, no hashes). `postgres:16` by tag (`services:` in three workflows and `docker run` at `dotnet-postgres.yml:55`). `npx playwright install` downloads browsers unpinned beyond the lock's Playwright version (acceptable).
- Scenario: a fork PR (workflows run on `pull_request` with a read-only token and no secrets: good) can still burn up to 14 x 6 h of Windows/macOS minutes per push; a compromised psycopg2-binary release runs in the oracle job (read-only token, no secrets: limited impact).
- Fix: `timeout-minutes` per job; `concurrency: { group: ci-${{ github.ref }}, cancel-in-progress: true }` for PRs; `persist-credentials: false`; pin `psycopg2-binary==x.y.z` with `--require-hashes`; require approval for first-time contributors' workflow runs (repo setting).
- Effort: S
- Schema change: no   - Needs human decision: no
- Status vs prior reviews: new

### PLAT-13: Terraform provider versions are ranges and no dependency lock file is committed
- Severity: Low
- Evidence: `infra/modules/region/versions.tf:1-12` (`aws ~> 5.80`, `random ~> 3.6`, `required_version >= 1.9.0` with no upper bound); no `.terraform.lock.hcl` in `infra/envs/eu|us`; `infra/envs/*/main.tf` declare no `required_providers`.
- Scenario: the operator's `terraform init` selects whatever 5.x is newest with no hash verification; CI validated a different provider build than the one that applies.
- Fix: run `terraform providers lock -platform=linux_amd64 -platform=darwin_arm64 ...` per env and commit the lock files; cap `required_version` (`~> 1.17`).
- Effort: S
- Schema change: no   - Needs human decision: no
- Status vs prior reviews: new

### PLAT-14: Edge/TLS and data-tier details in the module
- Severity: Low
- Evidence (all `infra/modules/region/main.tf`):
  - `:455-457` target groups speak HTTP: session cookies and API tokens cross the VPC in clear between ALB and tasks.
  - `:447-455` ALB has no `enable_deletion_protection`; no bucket has a TLS-only (`aws:SecureTransport`) policy; `evidence` and `backups` have versioning but no Object Lock/MFA-delete, and the task role holds `s3:DeleteObject` on them (`:391-394`); evidence packs are the audit product.
  - `:204-220` Valkey has `transit_encryption_enabled` but no `auth_token`/user group: any ENI in the app SG can read/publish the SignalR backplane channel.
  - `:586-613` CloudFront uses `cloudfront_default_certificate = true` (minimum protocol TLSv1, `*.cloudfront.net` name), no response-headers policy (the SPA's CSP/COOP headers come from the API only), and there is no bucket policy/KMS grant letting the OAC read the KMS-encrypted `static` bucket (US only; EU has the CDN off).
  - `:188` `enabled_cloudwatch_logs_exports` go to `/aws/rds/instance/...` log groups created by RDS: no retention, no KMS key (the module's own log group has both).
  - `:538` WAF: only `AWSManagedRulesCommonRuleSet` + a 2000/5 min IP rate rule; no `KnownBadInputs`, no tighter rule for `/auth`, `/sso`, `/scim`, `/api/github-protection`.
  - `:480` idle colour keeps 1 task running the old build against the shared database (by design, BLUE_GREEN.md), reachable only through its target group: fine, noted.
- Scenario: defence-in-depth gaps; the evidence-bucket one matters to auditors (an app compromise can delete current versions; previous versions survive only until someone with broader rights purges them).
- Fix: HTTPS target group or accept and document; deletion protection on the ALB; Object Lock (governance) on evidence, drop `DeleteObject` there; Valkey RBAC user + token in the secret; ACM cert + `TLSv1.2_2021` + headers policy on CloudFront; pre-create the RDS log groups with retention + KMS; add WAF rule groups and path-scoped rate limits.
- Effort: M
- Schema change: no   - Needs human decision: yes (cost/operability trade-offs)
- Status vs prior reviews: new

### PLAT-15: SQLite backups are plaintext files with default permissions on the data volume
- Severity: Low
- Evidence: `src/ReleaseMgmt.Infrastructure/Backup/BackupRunner.cs:17,52` (`Directory.CreateDirectory(backupDir)` and `source.BackupDatabase(dest)`; no `UnixFileMode`, no encryption); compare the key ring/credential files, which are written 0600/0700 (SEC-B12). `Dockerfile:43` puts backups under `/app/data/backups`, the same volume as the live database. Restore (`BackupRunner.cs:82-89`) verifies `integrity_check` before overwriting: good.
- Scenario: on a self-hosted Linux box any local account that can traverse the data directory reads every tenant's rows from a backup file (umask 022 default); a lost volume loses database and backups together. Secrets inside the DB are envelopes (REOS-202), so this is data confidentiality, not credential theft.
- Fix: create the backup directory 0700 and files 0600 (as for keys); document/automate off-box copy (S3 `backups` bucket exists but nothing writes to it); optional age/AES envelope with the tenant KMS.
- Effort: S
- Schema change: no   - Needs human decision: no
- Status vs prior reviews: new (SECURITY_REVIEW covered secrets inside backups, not the files' own protection)

### PLAT-16: `tools/migrate_sqlite_to_pg.py`: DSN on the command line, unvalidated `--schema` in DDL, default DSN with a password
- Severity: Low
- Evidence: `tools/migrate_sqlite_to_pg.py:334` `--dsn` (password visible in `ps`/shell history; `REOS_PG_DSN` is the alternative), `:33` `DEFAULT_DSN = "postgresql://postgres:postgres@localhost:5432/reos_oracle"`, `:282-283,288` `f'DROP SCHEMA "{schema}" CASCADE'` / `CREATE SCHEMA` / `SET search_path` with `--schema` interpolated unvalidated (a `"` in the value breaks out of the identifier). Table/column names from the source are safe: `:67-69` refuses any table not in `db/schema.sql` before any f-string uses them; values go through parameters (`:127`, `execute_values`).
- Scenario: operator error rather than attack: `--schema 'reos"; DROP ...'` is self-inflicted; the realistic risk is `--replace` with the default DSN pointing at a local instance someone uses, and the production DSN left in shell history.
- Fix: validate `--schema` against `^[a-z_][a-z0-9_]{0,62}$` (or `psycopg2.sql.Identifier`); drop the default DSN (require env or flag) and warn when `--dsn` carries a password; ask for typed confirmation on `--replace` outside `--rehearse`.
- Effort: S
- Schema change: no   - Needs human decision: no
- Status vs prior reviews: new

### PLAT-17: Docs reference a workflow/config that does not exist; config drift list
- Severity: Info
- Evidence: every workflow named in docs exists (ci, cross-browser, dotnet-postgres, e2e-postgres, ef-postgres-spike, schema-oracle-postgres); `.github/dependabot.yml` is mentioned only as "not adopted" (QUESTIONS.md:766). RUNBOOK has two sections numbered 20 (`:504` and `:510`), and `:519` still says "The repository has no Dockerfile (REOS-204 F10)" although `Dockerfile` exists since REOS-223. REOS-204-finish.md F12 ("CI does not install Terraform") is now fixed (`ci.yml:78-79`, SHA-256-pinned `tools/install_terraform.py`).
  Config keys, app vs infra:
  - **Required in Production, never set by Dockerfile/Terraform:** `AllowedHosts`; `DataProtection:Certificate:Path|Password|Thumbprint` (or `AllowUnprotectedKeys`); `Residency:Regions:<zone>:DataRoot|BackupRoot|LogRoot|SupportRoot|ProviderRegions` (once `Residency:Enabled=true`); an `IAwsKmsClient` registration (once `Secrets:Kms:Provider=Aws`); for the RDS the module builds: `Db:Provider=Postgres`, `Db:Postgres:ConnectionString`, `Db:Postgres:SchemaFile`.
  - **Needed for correct behaviour, never set:** `Proxy:KnownNetworks` (PLAT-06); `Realtime:Backplane=Redis` + `Realtime:Redis:ConnectionString` (2+ tasks: SignalR pushes reach only the task that wrote; the Valkey cluster exists but is unused); `Sso:PublicBaseUrl` / `App:PublicBaseUrl`; `Auth:Oidc:*` or tenant SSO; `Sync:AllowedHosts`, `Webhooks:Out:AllowedHosts` (default-deny outside Development: safe); `Pdf:QuestPdfLicense`; `Jobs:Worker:Enabled` per colour (both colours run background workers against one database).
  - **Set by infra, never read by the app:** `DEPLOY_COLOR` (`main.tf:436`; no match in `src/`).
  - **Set by `infra/stack-config/*.json` but not wired into any task definition:** the whole file (region table, `/mnt/reos/<zone>/...` paths for which no EFS/volume exists in the module, `Db:Path` = SQLite).
- Scenario: n/a (inventory)
- Fix: fix the runbook lines; generate the task-definition environment from one checked source and test it against the app's start-up guards (see PLAT-01).
- Effort: S
- Schema change: no   - Needs human decision: no
- Status vs prior reviews: new

## Inventory: `uses:` references (all six workflows)
All first-party, all pinned by full commit SHA with the tag as a comment; no third-party action anywhere.
- `actions/checkout@11d5960a326750d5838078e36cf38b85af677262` (v4): ci, cross-browser, dotnet-postgres, e2e-postgres, ef-postgres-spike, schema-oracle-postgres
- `actions/setup-dotnet@67a3573c9a986a3f9c594539f4ab511d57bb3ce9` (v4): all except schema-oracle-postgres
- `actions/setup-node@49933ea5288caeca8642d1e84afbd3f7d6820020` (v4): ci, cross-browser, dotnet-postgres, e2e-postgres
- `actions/setup-python@a26af69be951a213d495a4c3e4e4022e16d87065` (v5): all six
- `actions/upload-artifact@ea165f8d65b6e75b540449e92b4886f43607fa02` (v4): all six
(I could not check from here that each SHA still equals the tag's commit; the pins are from CI run 71, 2026-09-30, and are moved by hand per D39.)

## Inventory: NuGet direct packages (all exact versions, none pre-release, none floating)
- Api: ClosedXML 0.105.1; Microsoft.AspNetCore.Authentication.OpenIdConnect 10.0.12; Microsoft.Bcl.Cryptography 10.0.16; Serilog.AspNetCore 10.0.0; Serilog.Sinks.File 7.0.0; StackExchange.Redis 2.8.58
- Infrastructure: Microsoft.Bcl.Cryptography 10.0.16; Microsoft.EntityFrameworkCore.Design 10.0.12; Microsoft.EntityFrameworkCore.Sqlite 10.0.12; Npgsql.EntityFrameworkCore.PostgreSQL 10.0.4; QuestPDF 2026.9.1; Sep 0.17.1; Ical.Net 5.2.3; ClosedXML 0.105.1; Microsoft.IdentityModel.JsonWebTokens 8.19.2
- Tests: xunit 2.9.3 (legacy line, successor xunit.v3); xunit.runner.visualstudio 3.1.4; Microsoft.NET.Test.Sdk 17.14.1; coverlet.collector 6.0.4; Microsoft.AspNetCore.Mvc.Testing 10.0.12; Microsoft.AspNetCore.SignalR.Client 10.0.13; Microsoft.Extensions.TimeProvider.Testing 10.10.0; PdfPig 0.1.16; NBomber 6.6.0; MessagePack 2.5.307 (LoadTests)
- OSV: no advisory for any of these versions. Sep 0.17.1, PdfPig 0.1.16, ClosedXML 0.105.1 are 0.x versions (stable releases, pre-1.0 APIs). QuestPDF needs a paid licence above the Community threshold (OI-2, already tracked).

## Checked and fine
- Workflows: only `push`, `pull_request`, `schedule`, `workflow_dispatch`; no `pull_request_target`, `workflow_run`, `issue_comment`. Top-level `permissions: contents: read` in all six; no job widens it. No `secrets.*` reference anywhere, so fork PRs get nothing.
- Script injection: the only `${{ }}` inside `run:` are `matrix.part`, `matrix.browser`, `needs.*.result` (repo-controlled constants); no `github.event.*` in any workflow.
- Caches: only `setup-node` npm cache keyed by the lock file; with a read-only token and `pull_request` (not `_target`) a fork cannot write the base branch's cache scope.
- Artifacts: Playwright reports, test results and `logs` from throwaway databases; the Postgres credentials are the public `postgres:postgres` of a job-local service container bound to the runner.
- `tools/install_terraform.py`: version 1.17.3 pinned with per-platform SHA-256, refuses on mismatch, extracts only the `terraform` member.
- npm: both lock files committed (lockfileVersion 3); every `resolved` URL is registry.npmjs.org (no git/URL dependencies); only install script in the tree is `fsevents` (optional, macOS); `npm ci` everywhere (CI, Dockerfile, start.py, regress.sh); no `.npmrc`.
- Dockerfile: multi-stage, runtime has no SDK; non-root uid 10001 is the final `USER`; no `ARG`/`ENV` secret; no `curl | sh`; `ASPNETCORE_ENVIRONMENT` not set (Production default); `DOTNET_EnableDiagnostics=0`; HEALTHCHECK on loopback `/healthz`; `.dockerignore` is deny-all + allow-list and re-excludes `*.db`, `*.pfx`, `*.pem`, `*.key`, `.env*`, `secrets.json`, `data/`, `logs/`; `.git`, tests, docs (except two token files) and `tests/reference/fixtures/seed.db` stay out of the context.
- `/healthz` (anonymous): states and timestamps only, no version, paths or tenant data (`Health.cs`).
- Terraform: no 0.0.0.0/0 ingress except ALB 443; DB and cache SGs accept the app SG only; `publicly_accessible=false`; RDS encrypted with the regional CMK, Multi-AZ, deletion protection, final snapshot, 14-day PITR, `rds.force_ssl=1`; KMS rotation on, 30-day window, not multi-region; all buckets have full public-access block, versioning, SSE-KMS (ALB-log bucket SSE-S3, documented exception) and lifecycle on logs/backups; SQS and secret encrypted; log group encrypted with 90-day retention; TLS policy `ELBSecurityPolicy-TLS13-1-2-2021-06`; `drop_invalid_header_fields`; WAF attached with a rate rule; task role has an explicit Deny outside the region; no cross-region replication, replica, alias provider or global table (audit enforces); no secret in any variable default or output; nothing in `infra/envs/eu` or `stack-config/eu.json` points an EU runtime at a US resource (the `us` entries in eu.json are the shared region table, and EU `Ai.Anthropic` is empty by design).
- No `*.tfstate`, `*.tfvars`, `backend.hcl`, `.env`, key or certificate file is tracked in git (only `tests/reference/fixtures/seed.db`, a synthetic fixture).
- Front end: no `dangerouslySetInnerHTML`, `innerHTML`, `eval`, `new Function`, `postMessage` handler, service worker or markdown-to-HTML anywhere in `src/ReleaseMgmt.Web/src` (CommsDrawer renders its tiny markdown as React nodes). No auth token in `localStorage`/`sessionStorage` (theme, workspace id, per-tab client id and unsaved-draft buffer only; session is the HttpOnly `__Host-` cookie). API token secrets are held in component state and shown once (`tokens/ApiTokens.tsx`). All `target="_blank"` links carry `rel="noopener noreferrer"`. External links are built only from an admin-set https base + a strictly shaped key (`externalLinks.ts`). No returnUrl/redirect parameter is honoured client-side; `window.location.assign` targets are app paths or the server-issued Microsoft authorize URL. `index.html` has no inline script or style (CSP-compatible). Vite build sets no `sourcemap` (default off). Client CSV (`analyticsExport.ts`, `exchangeApi.ts`) applies the OWASP formula-prefix escape and RFC 4180 quoting. SVG export escapes the title/desc it injects.
- `tools/regress.sh`: no push, no network writes; the only `rm -rf` is the literal `src/ReleaseMgmt.Api/logs`; variables are quoted; resumable marker keyed to HEAD and a clean tree.
- `tools/dr_drill.py`: scratch directory only, no credentials, drives the xUnit drill; report path via `mkdtemp` (0700).
- `start.py`: loopback-only launcher (prior SEC-E1/E2 fixes still in place: Vite `host: '127.0.0.1'`, control channel Host check); not re-audited in depth.

## Done well
- Actions pinned to SHAs, least-privilege token, zero secrets in CI, no third-party actions: a very small CI attack surface.
- Fail-fast start-up guards (AllowedHosts, key-ring protection, residency, KMS client) make an insecure production start hard; PLAT-01 is the flip side of that strength.
- The infra audit encodes residency rules as tests with mutation cases (29 tests), and Terraform is installed by checksum rather than by a marketplace action.
- Deny-all `.dockerignore`, non-root runtime, no baked secrets, offline Dockerfile lint.
- Strict page CSP (`script-src 'self'`, `form-action 'self'`, `frame-ancestors 'none'`) is what limits PLAT-07 to markup injection.
- The migration tool opens the source read-only, refuses unknown tables before using any identifier, verifies row digests and the audit chain on both engines, and supports a rolled-back rehearsal.
- Restore verifies `integrity_check` before replacing the target.

## Unverified / needs runtime check
- `terraform fmt`/`validate`/`plan`: no binary here. Likely first-apply failures I could not confirm: the CloudWatch log group and SQS/Secrets using `aws_kms_key.data` with no key policy granting `logs.<region>.amazonaws.com`; `engine_version = "17"` / `postgres17` family / Valkey 8.0 availability; S3 bucket-name global uniqueness (`reos-eu-evidence`).
- Whether the image builds and starts at all (no docker daemon; RUNBOOK says it never has). QuestPDF/Skia native dependencies and fonts on `aspnet:10.0` (Debian slim has no fontconfig/fonts; `Pdf:UseSystemFonts`) were not exercised.
- Transitive NuGet vulnerabilities (`dotnet list package --vulnerable --include-transitive` needs dotnet).
- Whether the pinned action SHAs still match their tags, and branch-protection/"require approval for fork workflows" repository settings (GitHub API not queried).
- PLAT-07 was confirmed by reading the code and ECharts' documented default (`tooltip.renderMode: 'html'`); I did not run a browser to render a payload.
- Exactly which per-IP limiters degrade behind the ALB (PLAT-06): `ProxyHeaders` was read; the individual limiters belong to other review areas.
