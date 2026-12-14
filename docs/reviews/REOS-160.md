# REOS-160 gap report: SaaS foundation (Postgres plan, tenancy, SSO/SCIM, billing)

**Mode:** findings only. No product code, no schema change. Written 2026-12-14 against `main` at `123c4d4`.
**Sources:** Jira REOS-160 and its 14 children (read 2026-12-14), `docs/DECISIONS.md` (D57, D59, D62, D66), `docs/TENANCY.md`, `docs/SSO_SCIM.md`, `docs/RESIDENCY.md`, `docs/proposals/postgres-*.md`, and the per-story write-ups in `docs/QUESTIONS.md`.

## 1. What I checked myself, and what I did not

| Checked here | Result |
|---|---|
| Jira status of the epic and every child | read live (table in section 3) |
| `python3 tests/reference/test_schema.py` (SQLite) | **1756 passed, 0 failed** |
| `db/schema.sql` counts | 138 `CREATE TABLE`, 542 `CREATE TRIGGER` (matches CLAUDE.md) |
| Code and test files named below exist on `main` | listed per story |
| Unmerged work | branch `origin/reos-tenant-offboarding` (REOS-205) inspected by `git diff --stat` only |

**Not run by me, so everything below about them is the stories' own claim (from `docs/QUESTIONS.md`), not my evidence:** the Postgres oracle, parity, RLS and migration rehearsal (this session has a `psql` client but no Postgres server), `dotnet build` and `dotnet test` (no .NET SDK), Playwright. **Correction (2026-12-14, from the GitHub check runs on `main` at `123c4d4`):** the QUESTIONS write-ups say Actions was blocked by billing and the Postgres workflows had not run; that is out of date. `schema-oracle-postgres` (push, and the nightly schedule run) and `ef-postgres-spike` are **success** on `main`, so the Postgres oracle, parity, RLS and migration rehearsal do have a green CI result. I read the conclusions only, not the logs. The same commit's `build-test (windows-latest)` and `cross-browser (webkit on macos-latest)` are **failure** on `main`, so the whole-repo regression is not green there either.

## 2. The epic's own acceptance

REOS-160 has no acceptance section. Its description is the contract:

> Postgres is the direction for the SaaS offering; nothing is migrated before a plan to port and re-prove the rules (including same-event error order) is written and approved. Then tenant model, per-tenant SSO/SCIM, job queue, per-tenant secrets, plans and billing, regional stacks. SOC 2 waits unless a prospect requires it (D62). Open: whether the self-hosted edition continues.

| # | Line | Verdict | Evidence / gap |
|---|---|---|---|
| E1 | A plan to port and re-prove the rules and error order, written and approved, before migration | **Met, with one record gap** | `docs/proposals/postgres-port-plan.md` (701 lines); REOS-194 is Done in Jira. But the file's own header still reads "draft for owner approval", and the only comment on REOS-194 says it was kept In Review for the owner's review. The approval is recorded only by the Jira status change (2026-11-28). Add the approval line to the plan or to DECISIONS. |
| E2 | Self-hosted edition question closed | **Met** | D66 (2026-11-29): self-hosted continues, SQLite, one codebase; "revisit after the port proves out". REOS-193 Done. |
| E3 | Rules ported and re-proved on Postgres, same error order | **Met for the schema, not for the app** | Generated PL/pgSQL for all 542 triggers; oracle 1756 of 1756 on SQLite (re-run here) and, per the stories, on Postgres; `test_trigger_order.py` covers all 28 multi-trigger groups; parity table and migration rehearsal. See "Postgres runtime" below. |
| E4 | Tenant model | **Built on SQLite; isolation at the database exists only as proven SQL policies, not in the running app** | REOS-199. |
| E5 | Per-tenant SSO/SCIM | **Built, proved against fakes only** | REOS-200. |
| E6 | Job queue | **Partly built** | REOS-201: two job types on the queue, default off. |
| E7 | Per-tenant secrets | **Built, no real KMS** | REOS-202. |
| E8 | Plans and billing | **Built, no real provider** | REOS-203. |
| E9 | Regional stacks | **Code and policy only; nothing deployed or even validated** | REOS-204. |
| E10 | SOC 2 waits unless a prospect requires it | **Respected** | Nothing built; D62 stands. No prospect has been named in the repo. |

### Postgres runtime (the honest headline)

The application does not run on Postgres. There is no `UseNpgsql`, no provider seam in `Program.cs` / `DbRegistration`, and no Npgsql reference under `src/`. The only Npgsql code is the spike test project `tests/ReleaseMgmt.PostgresSpike.Tests` (37 tests, 12 service scenarios, skip themselves without `REOS_PG_DSN`). Consequences stated by the stories themselves:

- No API test, no .NET suite and no Playwright run has ever executed on Postgres (Q-197 (a), Q-198 "Not done").
- The three concurrency hazards the spike reproduced are fixed **only inside the spike project**: the audit sealer (without it a late-committing audit row is never sealed and the verifier reports tampering), the child-side parent lock (a gate was certified with an open task), and the `Version` concurrency token (76 of 80 stale `If-Match` calls returned 200 on Postgres). The spike's own verdict was "NO-GO for Postgres as a system of record for evidence" if conditions 1 and 2 are rejected; nothing in `src/` meets them yet.
- A trigger `RAISE` on Postgres would surface as a 500, not the 422 `{guard:"DbRule"}` the contract requires (spike condition 4), until a Postgres `DbRules` mapper exists.
- Row-level security: the policies are generated and proven in `tests/reference/test_rls.py`, but the per-transaction `set_config('app.tenant_id', ...)` hook and the application/host roles are not wired (Q-199f). On SQLite the tenant is held by app filters, write stamping and triggers only, and `docs/TENANCY.md` says so plainly.
- The "app-layer" story the spike recommended (provider seam, sealer, locks, token, `DbRules`, analytics SQL, Testcontainers/CI amendment PG-6) is **not in Jira under REOS-160**. The children list contains no such story.

## 3. Child stories

Jira status read 2026-12-14. Points and acceptance text from Jira.

| Story | Jira | Verdict against its own acceptance |
|---|---|---|
| REOS-193 edition decision | Done | Met |
| REOS-194 Postgres port plan | Done | Met; record gap (E1) |
| REOS-195 dual-dialect oracle | Done | Met; the Postgres oracle workflow is green on `main` (see section 1) |
| REOS-196 EF Core Postgres spike | Done | Met (slice green on both, per story); workflow non-gating, green on `main` |
| REOS-197 trigger batch 1 | Done | **Acceptance partly unmet**: oracle half met; "API tests pass on Postgres" explicitly not done |
| REOS-198 trigger batch 2 + migration | In Review | **Key acceptance unmet** (full regression on Postgres) |
| REOS-199 tenant model and RLS | In Review | RLS half met in SQL; "existing API tests pass in single-tenant context" met on SQLite |
| REOS-200 SSO and SCIM | In Review | Met against fakes; real IdP unmet |
| REOS-201 durable job queue | In Review | **Partly met** |
| REOS-202 per-tenant secrets and KMS | In Review | Met against local/fake KMS; real KMS unmet |
| REOS-203 plans and billing | In Review | Met against in-process fake; real sandbox unmet |
| REOS-204 regional stacks | In Review | **Mostly unmet in substance** |
| REOS-205 export, deletion, offboarding | In Progress | Built on an unmerged branch |
| REOS-206 observability, SLOs, status page | In Review | Mostly met; publication and exporter unmet |

### REOS-193 Decision: self-hosted edition (Done)
Evidence: D66 in `docs/DECISIONS.md`. Nothing outstanding except D66's own "revisit after the port proves out", which cannot happen until E3's app half exists.

### REOS-194 Postgres port plan (Done)
Evidence: `docs/proposals/postgres-port-plan.md`, `tools/schema_inventory.py`. Acceptance: "committed and reviewed by the owner; every trigger classified; sprint 9 to 12 stories updated with real estimates." Classification and estimates are in the file (and refreshed by the spike). Owner review: Jira Done is the only trace; header says draft (see E1). The plan's story count assumed 152 triggers; the schema now has 542, which the plan did not anticipate (the generator absorbed it).

### REOS-195 Dual-dialect oracle (Done)
Evidence: `tests/reference/{dialect.py,pg_oracle.py,test_schema.py --dialect postgres}`, `tools/gen_pg_schema.py`, `.github/workflows/schema-oracle-postgres.yml`. Acceptance: the Postgres run "runs in CI; SQLite unchanged; drift fails CI". SQLite unchanged: re-run here, 1756 of 1756. "Runs in CI": the workflow exists and `tests/tools/test_workflows.py` validates it, and the workflow is green on `main` (push and nightly runs). Met.

### REOS-196 EF Core Postgres spike (Done)
Evidence: `tests/ReleaseMgmt.PostgresSpike.Tests`, `docs/proposals/postgres-ef-spike-findings.md`, `.github/workflows/ef-postgres-spike.yml` (non-gating, `continue-on-error`; green on `main`). Acceptance met as a spike. The findings' four conditions (sealer, child-side locks, `Version` token, `DbRules` mapper) are the real remaining work and none is applied to `src/`. The recommended Jira changes (split REOS-197, add app-layer and analytics stories, a 3-point RLS probe) were "not applied in Jira" (Q-196a) and are still not there.

### REOS-197 Trigger batch 1 (Done)
Evidence: generated PL/pgSQL (no hand-written port, Q-197), `tests/reference/test_trigger_order.py` (all 28 multi-trigger groups; nine curated multi-violation statements). Acceptance has two halves: oracle with identical messages (met locally); "API tests for these areas pass on Postgres" is **explicitly not done** (Q-197 (a)). The story is Done in Jira with half its acceptance outstanding. Cascade audit rows (decertify, baseline capture, PIR) on Postgres are proved by oracle cases, not by the app.

### REOS-198 Trigger batch 2 and data migration (In Review)
Evidence: `tests/reference/test_parity.py` (+ 36 parity-only cases, `parity_unproven.txt`), `tools/migrate_sqlite_to_pg.py`, `tests/reference/test_migration.py`, docs/proposals/postgres-{parity-table,oracle-report,migration-rehearsal}.md. Unmet: "Full regression (build, .NET tests, oracle, Playwright) green on Postgres" (Q-198 Not done); the load-test database was never migrated (a 100 000-audit-row stand-in migrated clean in 6.6 s); the committed `seed.db` fixture is stale and the tool refuses it by name; concurrency, `BEFORE TRUNCATE` guards, sealer and `Version` token not done. One trigger (`trg_Ws_AiCreditPacks_Update`) plus three `trg_Ws_*_Update` rules are unprovable and listed in `parity_unproven.txt` (schema change needed to remove). Checksum is by value, not bytes (Q-198i). **Recommendation: keep In Review; this is the gate for E3.**

### REOS-199 Tenant model and RLS (In Review)
Evidence: `docs/TENANCY.md`, upgrade `db/upgrades/028_tenant_model.sql`, `tests/ReleaseMgmt.Api.Tests/TenantIsolationTests.cs`, `tests/ReleaseMgmt.Infrastructure.Tests/TenantScopeTests.cs`, `tests/reference/test_rls.py`, `test_upgrades.py` (every row of every table identical after upgrade). Acceptance line 1 ("refused at the database even if the application is wrong") is met **in SQL on a Postgres sandbox only**; the running app has no Postgres connection to be refused by. Line 2 met on SQLite. Not done (Q-199): tenant onboarding (nothing creates a tenant; only `default` exists), Postgres wiring (Q-199f), silo option (designed, not built), per-tenant background loops and strict mode default-on (Q-199e), suspended-tenant sign-in refusal (Q-199g), 85 pre-existing parity problems (Q-199i, since reported fixed in Q-200l).

### REOS-200 Per-tenant SSO and SCIM (In Review)
Evidence: `docs/SSO_SCIM.md`, upgrade 029, `tests/ReleaseMgmt.Api.Tests/Sso/` (SAML validator negative tests, OIDC, SCIM, deprovisioning timings), `tests/e2e/specs/sso.spec.ts`. Acceptance: removed user loses access within the documented time (met against fakes: at once in-process, at most `Auth:SessionRecheckSeconds` = 10 s elsewhere; a person removed only at the IdP waits for the 12 h session limit), forged assertion refused (met, per-check tests), role mapping tests (met), axe-clean (spec exists). **Unmet:** "Tested against a real identity provider (Entra ID) and one other"; the measured removal time against a real provider. Human item: `docs/SSO_IDP_CHECKLIST.md`. Nothing here has seen a live IdP, which also leaves the handoff's "never tested against a real IdP" gap open.

### REOS-201 Durable job queue (In Review)
Evidence: `docs/JOB_QUEUE.md`, upgrade 031, `tests/ReleaseMgmt.Infrastructure.Tests/JobQueueTests.cs`, `JobEndpointsTests.cs`, `tests/e2e/specs/jobs.spec.ts`. Only email and exports run on the queue, and both are **off by default** (`Jobs:Queue:*`). Every other background service (sync poller and watchdog, notifications, digest and report schedulers, webhook workers, Jira/ServiceNow write-back, backup, audit-chain sealer, telemetry maintenance, GitHub sync) keeps its in-process loop. **Unmet scope:** the replacement itself, the SignalR backplane and tenant-scoped groups, per-installation quotas, the Postgres claim and the large load test (Q-201i, j, k). The "kill a worker mid-job, run once" test uses two service instances over one SQLite file, not two OS processes. Acceptance cannot be called met for the story's stated goal.

### REOS-202 Per-tenant secrets and KMS (In Review)
Evidence: `docs/TENANT_SECRETS_DESIGN.md`, upgrade 030, `tests/ReleaseMgmt.Infrastructure.Tests/{TenantSecretsTests,CloudKmsProviderTests}.cs`, `tests/ReleaseMgmt.Api.Tests/TenantSecretsApiTests.cs`, `tests/e2e/specs/tenant-secrets.spec.ts`. Three steps built (schema, services, API and screen). **Unmet:** a real AWS/Azure/Google KMS client (human item), scheduling of rewrap and the sweep, a platform-operator role and multi-tenant operator screen, the webhook URL vault, and moving keys between providers. "A database dump contains no usable secret" is tested at the service level; confirming it against a real managed key service is not possible without one.

### REOS-203 Plans, entitlements and billing (In Review)
Evidence: `docs/PRICING.md`, upgrade 035, `tests/ReleaseMgmt.Infrastructure.Tests/BillingTests.cs`, `tests/ReleaseMgmt.Api.Tests/BillingApiTests.cs`, `tests/e2e/specs/billing.spec.ts`. Limit messages with an upgrade path and plan-driven module enablement are built and tested. **Unmet:** "billing events reconcile in a test with the provider's sandbox" (the test uses an in-process fake; no Stripe/Paddle adapter, no tax, invoices PDFs or dunning mail), no billing-owner role, no seat-limit refusal on IdP provisioning (Q-203d), several plan features not gated (executive analytics, audit export, regional data, SIEM, SLA: Q-203g). Merged late (Sprint 13 second merge); the merge regression note says the .NET steps were not re-run for the last commit.

### REOS-204 Regional stacks and data residency (In Review)
Evidence: `infra/` (Terraform modules and two environments), `tools/infra_audit.py`, `docs/RESIDENCY.md`, `src/` `ResidencyPolicy`, `tests/ReleaseMgmt.Infrastructure.Tests/Residency/ResidencyPolicyTests.cs`, `docs/DR_DRILL.md`, per-region restore drill. Acceptance: "a new tenant is created in a chosen region and its data never leaves it (test + configuration audit); a restore drill meets stated recovery objectives." Honest reading:
- **Tenant creation in a region is not testable end to end**: nothing creates a tenant (Q-204f). Residency is proved at policy level only, and the region is a configuration pin, not a column (Q-204a).
- **The infrastructure has never been type-checked or planned**: Terraform could not be installed, so `terraform validate`/`plan` never ran; the only check is the repo's own structural lint. Never applied: no account, credentials or spend.
- **The restore drill measured SQLite on local disk, a 2 MB database, both "regions" on one machine.** RPO 1 200 s / RTO 1 800 s are provisional numbers chosen by the story (Q-204c), not a customer promise.
- **CI finding (Windows, red on `main` at `123c4d4` and on this PR):** `ResidencyPolicyTests.The_audit_finds_nested_regions_shared_provider_regions_wrong_zone_and_bad_pins` fails on `windows-latest` (`Assert.Superset`: an expected audit finding is missing). The residency policy and its audit were developed on Linux and are not proven on Windows, the platform CI treats as primary (D31). A second Windows failure on `main` is outside this epic (`GitHubProtectionApiTests...no_answer_carries_the_key_or_the_secret`, REOS-171). I read the test names and messages only, not the cause.
- **Restore drills are not stable on CI:** on a later Windows run (e0c0914) `DrDrillTests.Total_loss_is_restored...` and `RegionalRecoveryDrillTests...(region: "eu")` failed with `/healthz was not healthy within 90s`, though both passed (6 of 6) on the earlier run and on `main`. The drill's pass/fail therefore depends on runner speed; its measured recovery times are not a reliable basis for the stated objectives.
- Not done: blue/green and online expand/contract migrations (`migrate --expand-only` does not exist), support-access controls (no tool), sub-processor paths for EU (SendGrid, AI providers, CloudFront), DPAs, mount-level audit, and any Postgres restore/PITR/failover.
Q-s13-merge-2 itself says the story "stays In Review, not Done".

### REOS-205 Tenant export, deletion and offboarding (In Progress)
No evidence on `main`: no upgrade 036 in `db/upgrades/`, no Q-205 entry (only the note that it started as upgrade 036). Branch `origin/reos-tenant-offboarding` (6 commits, 53 files, ~4 900 lines) holds the schema (34 triggers), service, queue jobs, endpoints, an admin screen, `OffboardingTests.cs`, `OffboardingApiTests.cs`, `offboarding.spec.ts`, and a regenerated `seed.db` / `expected_metrics.json`. I did not build or run it and have seen no regression result for it. It is unmerged, so none of its acceptance (export then import reproduces the data by checksum; deletion removes live data and queues backup expiry; audited) is evidenced on `main`. It depends on a tenant-provisioning path and regional stacks that do not exist.

### REOS-206 Per-tenant observability, SLOs and status page (In Review)
Evidence: `docs/OBSERVABILITY.md`, `tests/ReleaseMgmt.Api.Tests/ObservabilityTests.cs`, `tests/e2e/specs/observability.spec.ts`, Q-206. Built: tenant id on metrics and traces, log-scan test, per-tenant SLO window and numbers, a public status page. **Unmet:** a persisted history and 30-day window, an OpenTelemetry exporter or collector, tenant-attributed counts for key-authenticated requests and the public API (they count as `unattributed`), several integrations uncounted (write-back, Slack, M365, email, GitHub), per-tenant dashboards in a charting tool, a *published* SLO commitment (targets are for the owner), and nothing run on Postgres.

## 4. Human checks outstanding

1. **Owner:** record the approval of the Postgres port plan (header still "draft"); decide whether Jira Done on REOS-197 is acceptable with its API-on-Postgres half open.
2. **Entra ID trial and one of Okta/Keycloak** with measured removal time (`docs/SSO_IDP_CHECKLIST.md`), REOS-200.
3. **A real cloud KMS** (AWS, Azure or Google) for REOS-202.
4. **A billing provider sandbox** and its credentials for REOS-203; the owner's choice of provider, tax and invoice handling.
5. **Terraform:** `terraform fmt -check` and `terraform validate` in each `infra/envs/<zone>`, then a plan against a real account (REOS-204); expect first-plan fixes.
6. **Owner decisions:** RPO/RTO the customer is promised (Q-204c), the cloud (AWS assumed, Q-204b), SLO targets and status-page domain (REOS-206), support-access policy and sub-processor DPAs for EU (Q-204d, e), amendment of CLAUDE.md for a real Postgres in CI (PG-6, D31).
7. **CI on `main` is red** for `build-test (windows-latest)` and `cross-browser (webkit on macos-latest)` at `123c4d4`; read those failures before treating the Sprint 13 merge as green. (The Postgres workflows are green.) One of the two Windows failures is REOS-204's `ResidencyPolicyTests` audit test (see REOS-204 above); the Sprint 13 note that the merge regression was green did not include Windows CI.
8. **A .NET machine:** `dotnet build`/`dotnet test` for the last merge commit (the merge note says the .NET steps were not re-run), the REOS-198 migration of the real load-test database, and review/regression of the REOS-205 branch.
9. **Real mail clients and other trials** listed in the roadmap belong to sibling epics, not this one.

## 5. Recommendation

**Do not close REOS-160.** Keep it open (it is still To Do in Jira, which also under-reports the work). The epic's sequence reads Postgres first, then everything built on it, and the first part is not finished: the schema and rule contract are proven on Postgres, but the application cannot run on it, and none of the SaaS features has ever run against Postgres, a real IdP, a real KMS, a real billing provider or a real cloud.

What can honestly be said: **the foundation is built and proven on SQLite plus a Postgres sandbox for the rule contract**; the SaaS runtime is not.

Suggested, for the owner to decide (nothing here has been done):

1. **Create the missing app-layer story** (provider seam in `Program.cs`/`DbRegistration`, Postgres `DbRules` mapper, `Version` concurrency token, audit sealer, child-side parent locks, `set_config` tenant hook and roles, analytics SQL, CI service container) and run the full .NET and Playwright regression on Postgres. It is the actual acceptance of REOS-198 and the precondition for REOS-199's database-level isolation, REOS-201's Postgres claim, REOS-204 and REOS-206 on Postgres. The spike recommended it on 2026-11-27 and it is still not in Jira.
2. **Tenant provisioning** (Q-199c, Q-204f): one story. REOS-204's acceptance and REOS-205 cannot be demonstrated without it.
3. **Reopen or annotate REOS-197** (its second acceptance half is open) rather than leaving it Done.
4. **Finish REOS-201's migration** of the remaining services and the SignalR backplane, or cut it down in Jira to what was built.
5. **Move REOS-204 out of In Review** until at least `terraform validate` and a Postgres restore drill exist; keep REOS-200, 202, 203 In Review until their human trials pass.
6. **Merge or park REOS-205** after a regression run, then decide whether it needs the provisioning story first.
7. Close REOS-160 only when: the app runs on Postgres with the full regression green, one tenant can be created in a chosen region, the three vendor-dependent items (IdP, KMS, billing) have passed their human checks, and the Terraform has at least validated. A narrower alternative is to **split the epic**: close this one as "SaaS foundation, built and proven on SQLite and the Postgres rule contract" and open a "SaaS go-live" epic holding items 1, 2 and the human checks above.
