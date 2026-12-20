# Proposed Jira stories from the December 2026 review

Source: [`FABLE-REVIEW-2026-12.md`](FABLE-REVIEW-2026-12.md), reviewed commit `0c317c1`. One block per story, in backlog order (Critical and High security first). Nothing here is scheduled: the coordinator places stories into sprints.

**Format (machine-readable):** each block starts with `## T-nn` and holds `key: value` lines, then `description:` with three parts (Goal, Scope, Acceptance). `jira_key` is empty until the story is created.

**Rules for whoever creates these:** project `REOS`, issue type Story; search Jira for a duplicate before each create; where `existing_jira` says CHECK FIRST, read that issue and create only what it does not cover; leave every story in the backlog; never transition anything. The Jira description is the Goal, Scope and Acceptance below plus the pointer line: exploit detail stays in the repository documents.

**Index**

| Ticket | Severity | Summary | Schema | Human or decision | Findings |
|---|---|---|---|---|---|
| T-01 | Critical | Email provider credential and events secret: operator-only or per tenant | no | decision-first | AUTHZ-01, INTEG-02 |
| T-02 | High | AI key and runtime settings: write in the caller's tenant; host settings operator-only | no | no | AUTHZ-02 |
| T-03 | High | Tenant administrator and platform operator roles | yes | decision-first | AUTHZ-03, IDSEC-01, DATA-01, AUTHZ-10 |
| T-04 | High | Interim guards on tenant-level routes until the tenant role exists | no | no | AUTHZ-03, IDSEC-01, DATA-01 |
| T-05 | High | Account activation and role grants: who may deactivate, reactivate and promote | maybe (one column if an admin-deactivated fact is stored) | decision-first | AUTHZ-04, AUTHZ-10, IDSEC-13 |
| T-06 | High | GitHub deployment protection: require the commit to match the certified manifest | no | no | INTEG-01 |
| T-07 | High | Audit chain: anchor heads outside the database and key the head | no (an anchors table is optional) | decision-first | DATA-02, DATA-15 (TenantId in the canonical row) |
| T-08 | Medium | Offboarding purge must not break the host-wide audit chain | no | decision-first | DATA-03 |
| T-09 | High | Infrastructure IAM and state: scope KMS, protect the data key, keep secrets out of state and git | no | no | PLAT-02, IDSEC-02, PLAT-04, PLAT-13, IDSEC-19 |
| T-10 | High | Container image builds and smoke-starts in CI (SQLite and Postgres) | no | no | GAP-01, LINK-01, PLAT-09 (part), JIRA-08 |
| T-11 | High | Regional stack wiring: database provider, secrets, key-ring home, hosts, proxy, logs | no | decision-first | PLAT-01, IDSEC-05, GAP-04, LINK-02, PLAT-06, GAP-12 |
| T-12 | Medium | Strict tenant mode passes through start-up, sign-in and background paths | no | no | AUTHZ-08, IDSEC-04 |
| T-13 | Medium | Multi-instance session state: sign-out, pending sign-in state, key cache | no (stateless cookie) or yes (a table) | no | AUTHZ-05, IDSEC-06, AUTHZ-06, IDSEC-11 |
| T-14 | Medium | Failure budgets and proxy trust: valid credentials are never locked out | no | no | AUTHZ-07, IDSEC-08, IDSEC-07, AUTHZ-14, INTEG-03, IDSEC-16 (SCIM brake), PLAT-06 |
| T-15 | Medium | Rate and concurrency limits on the signed-in API; separate liveness and readiness | no | no | AUTHZ-11, DATA-05, GAP-30 |
| T-16 | Medium | Move the remaining secrets into the per-tenant envelope | no (yes if the protected URL column changes) | decision-first | IDSEC-03, INTEG-11 |
| T-17 | Medium | Identity namespaces across tenants: email addresses, verified domains, issuer uniqueness | yes | decision-first | IDSEC-09, IDSEC-10, IDSEC-15, IDSEC-17 |
| T-18 | Medium | Webhook delivery fairness and anonymous receiver hardening | no | no | INTEG-04, INTEG-07, INTEG-08, INTEG-09 |
| T-19 | Medium | Slack identity linking: which Slack accounts may act as a member | no | decision-first | INTEG-05 |
| T-20 | Medium | Outbound HTTP hardening: split the private-target switch; AI client without redirects | no | no | INTEG-06, INTEG-10, DATA-10 |
| T-21 | Medium | AI spend controls: cancellation, batch on the queue, action view authorisation | no | no | DATA-04, DATA-11, DATA-15 (batch), GAP-11 (batch schedule) |
| T-22 | Medium | MCP server: bounded audit volume, cleaned output, capped periods | no (aggregation) or yes (separate access log) | decision-first | DATA-08, DATA-13, DATA-15 (metric period) |
| T-23 | Medium | Postgres audit sealer and freeze patterns: no starvation, a lag alert, safe globs | no | no | DATA-07, DATA-09 |
| T-24 | Medium | Front end: encode chart tooltips, add error boundaries, clear npm advisories | no | no | PLAT-07, PLAT-08, GAP-24 |
| T-25 | Medium | CI security jobs and reproducible restores | no | decision-first | PLAT-10, PLAT-11, PLAT-12, GAP-21, IDSEC-20 |
| T-26 | Medium | Regional stack hardening: network path, audit and flow logs, edge and container settings | no | decision-first | PLAT-03, PLAT-05, PLAT-09, PLAT-14 |
| T-27 | Low | Low-severity authorisation hygiene bundle | no | no | AUTHZ-12, AUTHZ-13, AUTHZ-15, AUTHZ-17, AUTHZ-18 |
| T-28 | Low | Low-severity token and key hygiene bundle | maybe (ingest key expiry column) | decision-first | IDSEC-12, IDSEC-14, IDSEC-16, IDSEC-18 |
| T-29 | Low | Exports and files: one formula-neutralisation helper, attachment quota, backup file protection | no (ICS scope column deferred) | no | DATA-12, DATA-15 (attachments, ICS scope), PLAT-15, PLAT-16 |
| T-30 | Low | Decision: retention of AI draft text in the audit chain | no | yes | DATA-14 |
| T-31 | High (gap) | Postgres schema upgrade path | no (tooling) | decision-first | GAP-02 |
| T-32 | High (gap) | Optimistic concurrency is atomic on Postgres | no | decision-first | GAP-05 |
| T-33 | High (gap) | Offboarding, backup, restore and verify-audit on Postgres | no | no | GAP-06 |
| T-34 | Medium (gap) | Postgres gating and platform decisions: required checks, explicit 501 list, collation, version | no | decision-first | GAP-23, LINK-03 |
| T-35 | High (gap) | Backups: off-box, encrypted, complete, and watched | no | decision-first | GAP-28, PLAT-15 |
| T-36 | High (gap) | Observability export and an operator alert channel | no (exporter) or yes (SLO history table) | decision-first | GAP-14, enhancement G6 |
| T-37 | Medium (gap) | Audit screen shows the hash-chain state | no | no | GAP-09 |
| T-38 | Medium (gap) | Screens for Jira write-back and approval policies | no | no | GAP-08, LINK-15 |
| T-39 | Medium (gap) | Screens for inbound webhooks, ingest keys and an AI hub with the query box | no | no | GAP-08, GAP-10, enhancement G13 |
| T-40 | Medium (gap) | Scheduled work and housekeeping: key rewrap, train archive, holiday calendar, multi-host switch | no | decision-first | GAP-11, GAP-12, GAP-16 |
| T-41 | Medium (gap) | Performance: overview query, push coalescing, bundle splitting and compression | no (audit index deferred to the next schema upgrade) | no | GAP-25, GAP-33, GAP-34, GAP-35 |
| T-42 | Low (gap) | Test gaps: untested actions, unstubbed e2e smoke, skip baseline, checks missing from CI | no | no | GAP-18, GAP-19, GAP-20, GAP-21, GAP-22, GAP-27 (contrast) |
| T-43 | Medium (gap) | Runbooks: incident, per-tenant restore, region loss, Postgres operation; fix numbering and the upgrade table | no | decision-first | GAP-29, GAP-17, LINK-08, LINK-19 |
| T-44 | Low (gap) | Retention sweep and the data-subject position | maybe | decision-first | GAP-31 |
| T-45 | High (gap) | Integration trial week and pilot evidence (human-led) | no | yes | GAP-07, GAP-32, GAP-27, JIRA-02, JIRA-03 |
| T-46 | Medium (gap) | Billing provider, seat limits on provisioning and plan feature enforcement | no | decision-first | GAP-13, AUTHZ-16, LINK-14 |
| T-47 | Low | Documentation consistency pass | no | decision-first for two items | LINK-04, LINK-05, LINK-06, LINK-07, LINK-10, LINK-16, LINK-20, JIRA-01, JIRA-05, JIRA-06 |
| T-48 | Medium | One gate: make regress.sh and ci.yml run the same checks, plus doc and count lint | no | no | LINK-09, LINK-07 (tooling), GAP-17 |
| T-49 | Low | Rule conformance: system clock, silent catches, PRAGMA helper, the missing config key | no | decision-first for the config key | LINK-11, LINK-12, LINK-13, LINK-18 |
| T-50 | Low | docs/QUESTIONS.md: status line per question, index, and an owner pass | no | yes | LINK-17 |
| T-51 | Low | Jira hygiene (coordinator or owner) | no | yes | JIRA-01, JIRA-04, JIRA-07 |
| T-52 | n/a | Enhancement: reference links on a release and its steps (bridge, dashboards, pipeline runs) | yes (one table) | decision-first | GAP-15, enhancement G3 |
| T-53 | n/a | Enhancement: immutable artifact reference per product | yes (one column) | decision-first | GAP-15, enhancement G4 |
| T-54 | n/a | Enhancement: audit streaming for SIEM | maybe | decision-first | GAP-15, enhancement G12, LINK-14 |
| T-55 | n/a | Enhancement: tenant onboarding wizard | no | decision-first | enhancement G15, GAP-08 |
| T-56 | n/a | Enhancement: automatic approval prompts in Slack and Teams, updated after the decision | no | no | enhancement G11 |

## T-01

- summary: Email provider credential and events secret: operator-only or per tenant
- issue_type: Story
- severity: Critical
- priority: Highest
- suggested_sprint: next
- epic: REOS-160
- changes_schema: no
- human_or_decision_only: decision-first (operator-only is the default if no answer)
- findings: AUTHZ-01, INTEG-02
- finding_docs: docs/reviews/FABLE-REVIEW-2026-12.md (sections 3 to 6); docs/reviews/FABLE-REVIEW-2026-12-appendix-authz.md, docs/reviews/FABLE-REVIEW-2026-12-appendix-integ.md
- existing_jira: none
- labels: fable-review-2026-12, security
- jira_key: REOS-232
- description:

  **Goal.** A host-wide credential store must not be writable by a tenant-level role.

  **Scope.** The three email credential routes and the events-secret rotation; where their audit rows are filed; the same check for any other host-wide store reached by the Admin policy.

  **Acceptance.**
  - An admin of a non-default tenant gets 403 on set, clear and rotate (new TenantIsolationTests case)
  - The events secret is never returned to a non-operator
  - Audit rows are readable by the operator
  - Owner decision recorded: operator-only, or per-tenant mail credentials

  **Reference.** Findings AUTHZ-01, INTEG-02 in `docs/reviews/FABLE-REVIEW-2026-12.md` on branch `reos-review-fable` (risk detail is in the repository document, not here).

## T-02

- summary: AI key and runtime settings: write in the caller's tenant; host settings operator-only
- issue_type: Story
- severity: High
- priority: Highest
- suggested_sprint: next
- epic: REOS-159
- changes_schema: no
- human_or_decision_only: no
- findings: AUTHZ-02
- finding_docs: docs/reviews/FABLE-REVIEW-2026-12.md (sections 3 to 6); docs/reviews/FABLE-REVIEW-2026-12-appendix-authz.md
- existing_jira: none
- labels: fable-review-2026-12, security
- jira_key: REOS-233
- description:

  **Goal.** A tenant sets its own AI key and can never replace another tenant's; host-wide settings are not tenant-writable.

  **Scope.** RuntimeSettingsService write scope; AI key store tenant resolution; PDF licence and AI provider settings.

  **Acceptance.**
  - A test proves a key saved from tenant B is stored for tenant B and the default tenant's key is unchanged
  - PDF licence and AI provider routes refuse a non-operator
  - No behaviour change on a single-tenant install

  **Reference.** Findings AUTHZ-02 in `docs/reviews/FABLE-REVIEW-2026-12.md` on branch `reos-review-fable` (risk detail is in the repository document, not here).

## T-03

- summary: Tenant administrator and platform operator roles
- issue_type: Story
- severity: High
- priority: Highest
- suggested_sprint: next (decision), then build
- epic: REOS-160
- changes_schema: yes
- human_or_decision_only: decision-first
- findings: AUTHZ-03, IDSEC-01, DATA-01, AUTHZ-10
- finding_docs: docs/reviews/FABLE-REVIEW-2026-12.md (sections 3 to 6); docs/reviews/FABLE-REVIEW-2026-12-appendix-authz.md, docs/reviews/FABLE-REVIEW-2026-12-appendix-data.md, docs/reviews/FABLE-REVIEW-2026-12-appendix-idsec.md
- existing_jira: none (Q-200j, Q-202s, Q-203h record the open question)
- labels: fable-review-2026-12, security
- jira_key: REOS-234
- description:

  **Goal.** Tenant-wide and host-wide administration require a role held at that level, not a workspace role.

  **Scope.** A tenant-level role and an operator flag (schema, upgrade script, triggers, oracle cases, Postgres parity); require it on SSO and SCIM administration, tenant secrets, offboarding, billing, the tenant job queue, tenant provisioning, legal holds and SLO reports; first-admin bootstrap for existing tenants; UI for granting it.

  **Acceptance.**
  - A workspace RTE without the tenant role gets 403 on every tenant-level route (role matrix extended)
  - Operator routes require the operator flag, not membership of the default tenant alone
  - Key shred and the deletion request need a second person and refuse under a legal hold
  - Upgrade keeps every existing install working (the current admins of the oldest workspace receive the role)
  - db/schema.sql changed first; oracle and parity green

  **Reference.** Findings AUTHZ-03, IDSEC-01, DATA-01, AUTHZ-10 in `docs/reviews/FABLE-REVIEW-2026-12.md` on branch `reos-review-fable` (risk detail is in the repository document, not here).

## T-04

- summary: Interim guards on tenant-level routes until the tenant role exists
- issue_type: Story
- severity: High
- priority: Highest
- suggested_sprint: next
- epic: REOS-160
- changes_schema: no
- human_or_decision_only: no
- findings: AUTHZ-03, IDSEC-01, DATA-01
- finding_docs: docs/reviews/FABLE-REVIEW-2026-12.md (sections 3 to 6); docs/reviews/FABLE-REVIEW-2026-12-appendix-authz.md, docs/reviews/FABLE-REVIEW-2026-12-appendix-data.md, docs/reviews/FABLE-REVIEW-2026-12-appendix-idsec.md
- existing_jira: none
- labels: fable-review-2026-12, security
- jira_key: REOS-235
- description:

  **Goal.** Close the reachable escalation paths now, without a schema change.

  **Scope.** Sign-in workspace of an SSO connection limited to workspaces the actor administers; SCIM link refused for accounts holding admin memberships elsewhere; tenant-level routes limited to admins of the tenant's default workspace; key shred refused under a legal hold.

  **Acceptance.**
  - Tests for each guard
  - No tenant-level route is reachable by an admin of a non-default workspace only
  - Documented as interim in docs/TENANCY.md

  **Reference.** Findings AUTHZ-03, IDSEC-01, DATA-01 in `docs/reviews/FABLE-REVIEW-2026-12.md` on branch `reos-review-fable` (risk detail is in the repository document, not here).

## T-05

- summary: Account activation and role grants: who may deactivate, reactivate and promote
- issue_type: Story
- severity: High
- priority: High
- suggested_sprint: next
- epic: REOS-160
- changes_schema: maybe (one column if an admin-deactivated fact is stored)
- human_or_decision_only: decision-first
- findings: AUTHZ-04, AUTHZ-10, IDSEC-13
- finding_docs: docs/reviews/FABLE-REVIEW-2026-12.md (sections 3 to 6); docs/reviews/FABLE-REVIEW-2026-12-appendix-authz.md, docs/reviews/FABLE-REVIEW-2026-12-appendix-idsec.md
- existing_jira: none
- labels: fable-review-2026-12, security
- jira_key: REOS-236
- description:

  **Goal.** A workspace admin cannot switch an account off or on for the whole tenant, nobody changes their own role, and a removed person stays removed.

  **Scope.** PATCH /users isActive; member add of an existing account; role change rules; SCIM and SSO reactivation paths; last-administrator guard; audit rows filed per affected workspace.

  **Acceptance.**
  - isActive refused when the person has memberships outside the caller's workspace
  - A role change that grants Release Manager or Governance Officer needs a holder of that role; self-change refused
  - An admin-deactivated account is not reactivated by SCIM sync or sign-in
  - docs/SSO_SCIM.md corrected

  **Reference.** Findings AUTHZ-04, AUTHZ-10, IDSEC-13 in `docs/reviews/FABLE-REVIEW-2026-12.md` on branch `reos-review-fable` (risk detail is in the repository document, not here).

## T-06

- summary: GitHub deployment protection: require the commit to match the certified manifest
- issue_type: Story
- severity: High
- priority: Highest
- suggested_sprint: next
- epic: REOS-157
- changes_schema: no
- human_or_decision_only: no
- findings: INTEG-01
- finding_docs: docs/reviews/FABLE-REVIEW-2026-12.md (sections 3 to 6); docs/reviews/FABLE-REVIEW-2026-12-appendix-integ.md
- existing_jira: none (REOS-171 is Done)
- labels: fable-review-2026-12, security
- jira_key: REOS-237
- description:

  **Goal.** A deployment is approved only for the commit the release certified.

  **Scope.** The manifest match in the protection decision service; behaviour for a moved tag or a same-named branch; the comment text.

  **Acceptance.**
  - A request whose ref name matches but whose commit differs is rejected with a clear comment
  - Existing approve and hold tests still pass
  - One real delivery captured to confirm the payload shape (human step)

  **Reference.** Findings INTEG-01 in `docs/reviews/FABLE-REVIEW-2026-12.md` on branch `reos-review-fable` (risk detail is in the repository document, not here).

## T-07

- summary: Audit chain: anchor heads outside the database and key the head
- issue_type: Story
- severity: High
- priority: High
- suggested_sprint: next
- epic: none
- changes_schema: no (an anchors table is optional)
- human_or_decision_only: decision-first (where anchors live)
- findings: DATA-02, DATA-15 (TenantId in the canonical row)
- finding_docs: docs/reviews/FABLE-REVIEW-2026-12.md (sections 3 to 6); docs/reviews/FABLE-REVIEW-2026-12-appendix-data.md
- existing_jira: none (REOS-114 is Done)
- labels: fable-review-2026-12, security
- jira_key: REOS-238
- description:

  **Goal.** A rewrite of audit history by someone with database access is detectable.

  **Scope.** Scheduled publication of each chain head to a store the database writer cannot change; head id and hash printed in evidence packs and audit exports; both verifiers accept the anchors; tail and whole-chain deletion detected; the runtime role cannot drop the append-only triggers on Postgres.

  **Acceptance.**
  - A test rewrites a sealed row and re-seals: verification fails against the anchor
  - Deleting the tail or a whole chain is reported
  - tools/verify_audit_chain.py accepts an anchors file
  - Runbook section for a Failed chain

  **Reference.** Findings DATA-02, DATA-15 (TenantId in the canonical row) in `docs/reviews/FABLE-REVIEW-2026-12.md` on branch `reos-review-fable` (risk detail is in the repository document, not here).

## T-08

- summary: Offboarding purge must not break the host-wide audit chain
- issue_type: Story
- severity: Medium
- priority: High
- suggested_sprint: next
- epic: REOS-160
- changes_schema: no
- human_or_decision_only: decision-first (per-tenant host chain, or a signed pruned checkpoint)
- findings: DATA-03
- finding_docs: docs/reviews/FABLE-REVIEW-2026-12.md (sections 3 to 6); docs/reviews/FABLE-REVIEW-2026-12-appendix-data.md
- existing_jira: none
- labels: fable-review-2026-12, security
- jira_key: REOS-239
- description:

  **Goal.** After a tenant is purged every remaining chain still verifies.

  **Scope.** Host-wide rows chained per tenant or a checkpoint row for the gap; one-off re-chain of existing rows; both verifiers.

  **Acceptance.**
  - OffboardingTests asserts VerifyAll is Verified after a purge
  - Verifier parity between the app and the Python tool

  **Reference.** Findings DATA-03 in `docs/reviews/FABLE-REVIEW-2026-12.md` on branch `reos-review-fable` (risk detail is in the repository document, not here).

## T-09

- summary: Infrastructure IAM and state: scope KMS, protect the data key, keep secrets out of state and git
- issue_type: Story
- severity: High
- priority: Highest
- suggested_sprint: next
- epic: REOS-160
- changes_schema: no
- human_or_decision_only: no
- findings: PLAT-02, IDSEC-02, PLAT-04, PLAT-13, IDSEC-19
- finding_docs: docs/reviews/FABLE-REVIEW-2026-12.md (sections 3 to 6); docs/reviews/FABLE-REVIEW-2026-12-appendix-idsec.md, docs/reviews/FABLE-REVIEW-2026-12-appendix-plat.md
- existing_jira: related REOS-220 (first apply)
- labels: fable-review-2026-12, security
- jira_key: REOS-240
- description:

  **Goal.** An application compromise cannot delete or use keys it does not own; state and local secret files cannot be committed.

  **Scope.** Task-role KMS statement scoped to tenant keys with an explicit deny on the data key; managed master password; backend example with locking and a key; provider lock file; .gitignore patterns; new infra_audit.py rules.

  **Acceptance.**
  - infra_audit.py fails on a wildcard KMS resource and on a password in state
  - .gitignore covers backend, state, tfvars, key and env files; a CI step fails on tracked matches
  - tests/tools/test_infra.py extended

  **Reference.** Findings PLAT-02, IDSEC-02, PLAT-04, PLAT-13, IDSEC-19 in `docs/reviews/FABLE-REVIEW-2026-12.md` on branch `reos-review-fable` (risk detail is in the repository document, not here).

## T-10

- summary: Container image builds and smoke-starts in CI (SQLite and Postgres)
- issue_type: Story
- severity: High
- priority: Highest
- suggested_sprint: next
- epic: REOS-160
- changes_schema: no
- human_or_decision_only: no
- findings: GAP-01, LINK-01, PLAT-09 (part), JIRA-08
- finding_docs: docs/reviews/FABLE-REVIEW-2026-12.md (sections 3 to 6); docs/reviews/FABLE-REVIEW-2026-12-appendix-gaps.md, docs/reviews/FABLE-REVIEW-2026-12-appendix-link.md, docs/reviews/FABLE-REVIEW-2026-12-appendix-plat.md, docs/reviews/FABLE-REVIEW-2026-12.md section 6
- existing_jira: related REOS-223 (In Review): do before its sign-off
- labels: fable-review-2026-12, security
- jira_key: REOS-241
- description:

  **Goal.** The image is built on every change and proven to start.

  **Scope.** Copy every embedded db file; generate the Postgres schema at build time and set the schema-file key; derive the Dockerfile test from the project's embedded resources; a CI job that builds and smoke-starts on SQLite and against a Postgres service; drop the Development settings file from the image.

  **Acceptance.**
  - CI job builds the image and gets 200 from the health route on both providers
  - test_dockerfile.py fails when an embedded resource is not copied
  - tests/tools/test_dockerfile.py and test_workflows.py run in CI

  **Reference.** Findings GAP-01, LINK-01, PLAT-09 (part), JIRA-08 in `docs/reviews/FABLE-REVIEW-2026-12.md` on branch `reos-review-fable` (risk detail is in the repository document, not here).

## T-11

- summary: Regional stack wiring: database provider, secrets, key-ring home, hosts, proxy, logs
- issue_type: Story
- severity: High
- priority: High
- suggested_sprint: after T-10, T-12, T-13
- epic: REOS-160
- changes_schema: no
- human_or_decision_only: decision-first (where the key ring and secret files live; build-time or start-time schema)
- findings: PLAT-01, IDSEC-05, GAP-04, LINK-02, PLAT-06, GAP-12
- finding_docs: docs/reviews/FABLE-REVIEW-2026-12.md (sections 3 to 6); docs/reviews/FABLE-REVIEW-2026-12-appendix-gaps.md, docs/reviews/FABLE-REVIEW-2026-12-appendix-idsec.md, docs/reviews/FABLE-REVIEW-2026-12-appendix-link.md, docs/reviews/FABLE-REVIEW-2026-12-appendix-plat.md
- existing_jira: related REOS-220 (first apply, human and funded); this is the code side
- labels: fable-review-2026-12, security
- jira_key: REOS-242
- description:

  **Goal.** The task definition gives the app everything its start-up guards require, on Postgres, with shared persistent key material.

  **Scope.** Environment and secrets blocks; persistent shared home for the key ring and secret files; allowed hosts, trusted proxy networks and public base URL; console log sink; queue keys and Redis backplane behind one multi-host switch; KMS client registration; migrate task that works on Postgres; infra_audit.py rules for each.

  **Acceptance.**
  - infra_audit.py fails when a stack with a database does not select it or lacks a start-up-required key
  - Two instances share one key ring (a cookie issued by one is accepted by the other) in a compose-level test
  - Application logs reach stdout

  **Reference.** Findings PLAT-01, IDSEC-05, GAP-04, LINK-02, PLAT-06, GAP-12 in `docs/reviews/FABLE-REVIEW-2026-12.md` on branch `reos-review-fable` (risk detail is in the repository document, not here).

## T-12

- summary: Strict tenant mode passes through start-up, sign-in and background paths
- issue_type: Story
- severity: Medium
- priority: High
- suggested_sprint: next
- epic: REOS-160
- changes_schema: no
- human_or_decision_only: no
- findings: AUTHZ-08, IDSEC-04
- finding_docs: docs/reviews/FABLE-REVIEW-2026-12.md (sections 3 to 6); docs/reviews/FABLE-REVIEW-2026-12-appendix-authz.md, docs/reviews/FABLE-REVIEW-2026-12-appendix-idsec.md
- existing_jira: none
- labels: fable-review-2026-12, security
- jira_key: REOS-243
- description:

  **Goal.** The host runs with Tenancy:RequireTenantContext on, as the SaaS configuration sets it.

  **Scope.** Explicit host-wide declarations on the start-up, session validation, workspace resolution, sign-out, provisioning and hub monitor lookups; an Api test class that boots with the key on.

  **Acceptance.**
  - Role-matrix and tenant-isolation suites pass with strict mode on
  - Sign-in, sign-out, SSO, SCIM, an API token and an ingest key each exercised in strict mode

  **Reference.** Findings AUTHZ-08, IDSEC-04 in `docs/reviews/FABLE-REVIEW-2026-12.md` on branch `reos-review-fable` (risk detail is in the repository document, not here).

## T-13

- summary: Multi-instance session state: sign-out, pending sign-in state, key cache
- issue_type: Story
- severity: Medium
- priority: High
- suggested_sprint: next
- epic: REOS-160
- changes_schema: no (stateless cookie) or yes (a table)
- human_or_decision_only: no
- findings: AUTHZ-05, IDSEC-06, AUTHZ-06, IDSEC-11
- finding_docs: docs/reviews/FABLE-REVIEW-2026-12.md (sections 3 to 6); docs/reviews/FABLE-REVIEW-2026-12-appendix-authz.md, docs/reviews/FABLE-REVIEW-2026-12-appendix-idsec.md
- existing_jira: none
- labels: fable-review-2026-12, security
- jira_key: REOS-244
- description:

  **Goal.** Sign-out, SSO sign-in and tenant key shredding behave the same on two instances as on one, and the pending sign-in store cannot be exhausted.

  **Scope.** Revocations re-read on a short TTL or published on the backplane; SSO pending state as a protected, time-limited cookie (or capped per tenant and address, evicting oldest); key cache invalidation published; an alert when a cap is hit.

  **Acceptance.**
  - Two-host test: a session signed out on one is refused on the other within the recheck interval
  - SSO started on one host completes on the other
  - An anonymous flood of the login route cannot stop another tenant's sign-in

  **Reference.** Findings AUTHZ-05, IDSEC-06, AUTHZ-06, IDSEC-11 in `docs/reviews/FABLE-REVIEW-2026-12.md` on branch `reos-review-fable` (risk detail is in the repository document, not here).

## T-14

- summary: Failure budgets and proxy trust: valid credentials are never locked out
- issue_type: Story
- severity: Medium
- priority: High
- suggested_sprint: next
- epic: REOS-157
- changes_schema: no
- human_or_decision_only: no
- findings: AUTHZ-07, IDSEC-08, IDSEC-07, AUTHZ-14, INTEG-03, IDSEC-16 (SCIM brake), PLAT-06
- finding_docs: docs/reviews/FABLE-REVIEW-2026-12.md (sections 3 to 6); docs/reviews/FABLE-REVIEW-2026-12-appendix-authz.md, docs/reviews/FABLE-REVIEW-2026-12-appendix-idsec.md, docs/reviews/FABLE-REVIEW-2026-12-appendix-integ.md, docs/reviews/FABLE-REVIEW-2026-12-appendix-plat.md
- existing_jira: none (REOS-67 fixed the same class for calendar feeds only)
- labels: fable-review-2026-12, security
- jira_key: REOS-245
- description:

  **Goal.** Bad credentials from an address do not block good ones, and security decisions do not depend on an unlisted proxy.

  **Scope.** Authenticate first, charge the budget only for unknown credentials (public API, ingest, inbound receivers per endpoint); one "is this request secure" decision for SSO cookies and their enforcement; a failure brake on SCIM; a loud start-up warning or refusal when forwarded headers arrive from an untrusted peer.

  **Acceptance.**
  - A valid token is served while the same address sends bad ones
  - SAML binding cookie is required outside Development regardless of the scheme the app sees
  - Unknown inbound endpoint ids cannot rate-limit other tenants' senders

  **Reference.** Findings AUTHZ-07, IDSEC-08, IDSEC-07, AUTHZ-14, INTEG-03, IDSEC-16 (SCIM brake), PLAT-06 in `docs/reviews/FABLE-REVIEW-2026-12.md` on branch `reos-review-fable` (risk detail is in the repository document, not here).

## T-15

- summary: Rate and concurrency limits on the signed-in API; separate liveness and readiness
- issue_type: Story
- severity: Medium
- priority: High
- suggested_sprint: next+1
- epic: none
- changes_schema: no
- human_or_decision_only: no
- findings: AUTHZ-11, DATA-05, GAP-30
- finding_docs: docs/reviews/FABLE-REVIEW-2026-12.md (sections 3 to 6); docs/reviews/FABLE-REVIEW-2026-12-appendix-authz.md, docs/reviews/FABLE-REVIEW-2026-12-appendix-data.md, docs/reviews/FABLE-REVIEW-2026-12-appendix-gaps.md
- existing_jira: none (Q-SEC-D6 accepted the gap for a single-tenant tool)
- labels: fable-review-2026-12, security
- jira_key: REOS-246
- description:

  **Goal.** One user or tenant cannot saturate the host; an orchestrator does not restart a host that can still serve.

  **Scope.** Framework rate limiter partitioned by user, tenant and address; concurrency limits on exports, workbooks, PDFs, integrity recheck and AI routes; cached integrity recheck; /livez and /readyz beside /healthz.

  **Acceptance.**
  - Limits configurable and covered by tests
  - 429 with Retry-After, never a 500
  - Dockerfile and target-group health checks use the new routes

  **Reference.** Findings AUTHZ-11, DATA-05, GAP-30 in `docs/reviews/FABLE-REVIEW-2026-12.md` on branch `reos-review-fable` (risk detail is in the repository document, not here).

## T-16

- summary: Move the remaining secrets into the per-tenant envelope
- issue_type: Story
- severity: Medium
- priority: Medium
- suggested_sprint: next+1
- epic: REOS-160
- changes_schema: no (yes if the protected URL column changes)
- human_or_decision_only: decision-first (scope)
- findings: IDSEC-03, INTEG-11
- finding_docs: docs/reviews/FABLE-REVIEW-2026-12.md (sections 3 to 6); docs/reviews/FABLE-REVIEW-2026-12-appendix-idsec.md, docs/reviews/FABLE-REVIEW-2026-12-appendix-integ.md
- existing_jira: none (Q-202p lists two of the six stores)
- labels: fable-review-2026-12, security
- jira_key: REOS-247
- description:

  **Goal.** Rotation, crypto-shredding and offboarding cover every tenant secret.

  **Scope.** OIDC client secret, inbound and outbound webhook signing secrets, control secrets, email credentials, webhook URL vault; idempotent legacy migration; canary scan extended.

  **Acceptance.**
  - After a tenant key shred none of these secrets can be opened
  - Access log shows reads of them
  - docs/TENANT_SECRETS_DESIGN.md "Not moved" list is empty or explicit

  **Reference.** Findings IDSEC-03, INTEG-11 in `docs/reviews/FABLE-REVIEW-2026-12.md` on branch `reos-review-fable` (risk detail is in the repository document, not here).

## T-17

- summary: Identity namespaces across tenants: email addresses, verified domains, issuer uniqueness
- issue_type: Story
- severity: Medium
- priority: Medium
- suggested_sprint: next+1
- epic: REOS-160
- changes_schema: yes
- human_or_decision_only: decision-first
- findings: IDSEC-09, IDSEC-10, IDSEC-15, IDSEC-17
- finding_docs: docs/reviews/FABLE-REVIEW-2026-12.md (sections 3 to 6); docs/reviews/FABLE-REVIEW-2026-12-appendix-idsec.md
- existing_jira: none
- labels: fable-review-2026-12, security
- jira_key: REOS-248
- description:

  **Goal.** One tenant cannot probe, squat or block another tenant's people or identity provider.

  **Scope.** Email unique per tenant or verified domains per tenant; issuer uniqueness scoped (active connections, tenant plus client id); neutral conflict answers; SAML adoption rule; metadata only for tenants with a SAML connection.

  **Acceptance.**
  - Provisioning answers do not reveal another tenant's users
  - A draft connection cannot reserve an issuer
  - Shared-issuer providers can serve more than one tenant
  - Schema first; oracle and parity green

  **Reference.** Findings IDSEC-09, IDSEC-10, IDSEC-15, IDSEC-17 in `docs/reviews/FABLE-REVIEW-2026-12.md` on branch `reos-review-fable` (risk detail is in the repository document, not here).

## T-18

- summary: Webhook delivery fairness and anonymous receiver hardening
- issue_type: Story
- severity: Medium
- priority: Medium
- suggested_sprint: next+1
- epic: REOS-157
- changes_schema: no
- human_or_decision_only: no
- findings: INTEG-04, INTEG-07, INTEG-08, INTEG-09
- finding_docs: docs/reviews/FABLE-REVIEW-2026-12.md (sections 3 to 6); docs/reviews/FABLE-REVIEW-2026-12-appendix-integ.md
- existing_jira: none
- labels: fable-review-2026-12, security
- jira_key: REOS-249
- description:

  **Goal.** One tenant's slow receiver cannot stall others; receivers bound replay and refuse floods.

  **Scope.** Per-tenant concurrency or the durable queue for outbound sends; limits on test and replay; time bound or signed delivery id on hub-scheme receivers; failure budget, dedupe and byte cap on the email events route; no exception type aborts the email pass.

  **Acceptance.**
  - A tarpit destination delays only its own tenant
  - Replay of an old signed delivery is refused
  - Email pass continues past a poisoned row and raises an alert

  **Reference.** Findings INTEG-04, INTEG-07, INTEG-08, INTEG-09 in `docs/reviews/FABLE-REVIEW-2026-12.md` on branch `reos-review-fable` (risk detail is in the repository document, not here).

## T-19

- summary: Slack identity linking: which Slack accounts may act as a member
- issue_type: Story
- severity: Medium
- priority: Medium
- suggested_sprint: next+1
- epic: REOS-157
- changes_schema: no
- human_or_decision_only: decision-first
- findings: INTEG-05
- finding_docs: docs/reviews/FABLE-REVIEW-2026-12.md (sections 3 to 6); docs/reviews/FABLE-REVIEW-2026-12-appendix-integ.md
- existing_jira: none (REOS-173 is Done)
- labels: fable-review-2026-12, security
- jira_key: REOS-250
- description:

  **Goal.** An approval recorded from Slack is attributable to a verified member.

  **Scope.** Linking rule (explicit confirmation in the app, or refuse guest and externally shared accounts and require the workspace team id); unlink; audit.

  **Acceptance.**
  - Guest and shared-channel accounts cannot approve
  - Linking is audited and reversible
  - docs/SLACK.md states the rule

  **Reference.** Findings INTEG-05 in `docs/reviews/FABLE-REVIEW-2026-12.md` on branch `reos-review-fable` (risk detail is in the repository document, not here).

## T-20

- summary: Outbound HTTP hardening: split the private-target switch; AI client without redirects
- issue_type: Story
- severity: Medium
- priority: Medium
- suggested_sprint: next+1
- epic: none
- changes_schema: no
- human_or_decision_only: no
- findings: INTEG-06, INTEG-10, DATA-10
- finding_docs: docs/reviews/FABLE-REVIEW-2026-12.md (sections 3 to 6); docs/reviews/FABLE-REVIEW-2026-12-appendix-data.md, docs/reviews/FABLE-REVIEW-2026-12-appendix-integ.md
- existing_jira: none
- labels: fable-review-2026-12, security
- jira_key: REOS-251
- description:

  **Goal.** Tenant-entered addresses never inherit an operator exemption; no outbound client follows redirects with a credential.

  **Scope.** Separate client or flag for tenant SSO issuers; AI client with redirects off, no ambient proxy, response size cap.

  **Acceptance.**
  - Tenant issuer discovery refuses private targets even when connectors may use them
  - A 3xx from the AI endpoint is a provider error; test proves the key is not forwarded

  **Reference.** Findings INTEG-06, INTEG-10, DATA-10 in `docs/reviews/FABLE-REVIEW-2026-12.md` on branch `reos-review-fable` (risk detail is in the repository document, not here).

## T-21

- summary: AI spend controls: cancellation, batch on the queue, action view authorisation
- issue_type: Story
- severity: Medium
- priority: Medium
- suggested_sprint: next+1
- epic: REOS-159
- changes_schema: no
- human_or_decision_only: no (revisit Q-185a)
- findings: DATA-04, DATA-11, DATA-15 (batch), GAP-11 (batch schedule)
- finding_docs: docs/reviews/FABLE-REVIEW-2026-12.md (sections 3 to 6); docs/reviews/FABLE-REVIEW-2026-12-appendix-data.md, docs/reviews/FABLE-REVIEW-2026-12-appendix-gaps.md
- existing_jira: none
- labels: fable-review-2026-12, security
- jira_key: REOS-252
- description:

  **Goal.** Allowance and rate limits hold whatever the client does; raw model text is visible only to those entitled.

  **Scope.** Provider calls detached from request abort and always settled; released entries that reached the provider count towards the rate limit; summary batch as a scheduled job; rate limit before gathering in the query path; action view limited to requester and audit roles.

  **Acceptance.**
  - A cancel loop trips the per-person limit
  - Batch runs as a job and returns 202
  - A Viewer cannot read another person's PIR draft by id

  **Reference.** Findings DATA-04, DATA-11, DATA-15 (batch), GAP-11 (batch schedule) in `docs/reviews/FABLE-REVIEW-2026-12.md` on branch `reos-review-fable` (risk detail is in the repository document, not here).

## T-22

- summary: MCP server: bounded audit volume, cleaned output, capped periods
- issue_type: Story
- severity: Medium
- priority: Medium
- suggested_sprint: next+1
- epic: REOS-159
- changes_schema: no (aggregation) or yes (separate access log)
- human_or_decision_only: decision-first (what "every MCP read is audited" means)
- findings: DATA-08, DATA-13, DATA-15 (metric period)
- finding_docs: docs/reviews/FABLE-REVIEW-2026-12.md (sections 3 to 6); docs/reviews/FABLE-REVIEW-2026-12-appendix-data.md
- existing_jira: none (REOS-190 is Done)
- labels: fable-review-2026-12, security
- jira_key: REOS-253
- description:

  **Goal.** A read token cannot bloat the audit chain, and stored free text reaches external assistants neutralised.

  **Scope.** Audit only tool calls or aggregate per token per minute; MCP-specific rate limit; free text through the existing neutraliser with length caps; metric period capped.

  **Acceptance.**
  - Unknown methods write no audit row
  - Hidden characters and fence look-alikes are stripped from MCP results
  - Period over 366 days refused

  **Reference.** Findings DATA-08, DATA-13, DATA-15 (metric period) in `docs/reviews/FABLE-REVIEW-2026-12.md` on branch `reos-review-fable` (risk detail is in the repository document, not here).

## T-23

- summary: Postgres audit sealer and freeze patterns: no starvation, a lag alert, safe globs
- issue_type: Story
- severity: Medium
- priority: Medium
- suggested_sprint: next+1
- epic: REOS-160
- changes_schema: no
- human_or_decision_only: no
- findings: DATA-07, DATA-09
- finding_docs: docs/reviews/FABLE-REVIEW-2026-12.md (sections 3 to 6); docs/reviews/FABLE-REVIEW-2026-12-appendix-data.md
- existing_jira: related REOS-226 (Done)
- labels: fable-review-2026-12, security
- jira_key: REOS-254
- description:

  **Goal.** Sealing keeps up under write load and is observable; a stored pattern cannot break freeze checks.

  **Scope.** Set-based seal per batch or lock timeout instead of skip; an alert when the oldest unsealed row is too old; pattern validation at save; the generated glob function returns false on an invalid expression.

  **Acceptance.**
  - A Postgres test with steady writers shows the unsealed tail bounded
  - Seal-lag alert raised and resolved
  - An invalid pattern is refused at save and harmless if already stored

  **Reference.** Findings DATA-07, DATA-09 in `docs/reviews/FABLE-REVIEW-2026-12.md` on branch `reos-review-fable` (risk detail is in the repository document, not here).

## T-24

- summary: Front end: encode chart tooltips, add error boundaries, clear npm advisories
- issue_type: Story
- severity: Medium
- priority: High
- suggested_sprint: next
- epic: none
- changes_schema: no
- human_or_decision_only: no
- findings: PLAT-07, PLAT-08, GAP-24
- finding_docs: docs/reviews/FABLE-REVIEW-2026-12.md (sections 3 to 6); docs/reviews/FABLE-REVIEW-2026-12-appendix-gaps.md, docs/reviews/FABLE-REVIEW-2026-12-appendix-plat.md
- existing_jira: none
- labels: fable-review-2026-12, security
- jira_key: REOS-255
- description:

  **Goal.** Stored titles cannot inject markup; one render error does not blank the app; no known critical or high advisory in the lockfile.

  **Scope.** HTML-encode data in ECharts tooltip formatters (or text mode); error boundary around main and around drawers; update vite and the transitive ws.

  **Acceptance.**
  - A release titled with markup renders as text in every chart (unit test)
  - A thrown render error shows the error state and keeps the shell (e2e)
  - npm audit reports no critical or high

  **Reference.** Findings PLAT-07, PLAT-08, GAP-24 in `docs/reviews/FABLE-REVIEW-2026-12.md` on branch `reos-review-fable` (risk detail is in the repository document, not here).

## T-25

- summary: CI security jobs and reproducible restores
- issue_type: Story
- severity: Medium
- priority: Medium
- suggested_sprint: next+1
- epic: none
- changes_schema: no
- human_or_decision_only: decision-first (D39 chose no Dependabot)
- findings: PLAT-10, PLAT-11, PLAT-12, GAP-21, IDSEC-20
- finding_docs: docs/reviews/FABLE-REVIEW-2026-12.md (sections 3 to 6); docs/reviews/FABLE-REVIEW-2026-12-appendix-gaps.md, docs/reviews/FABLE-REVIEW-2026-12-appendix-idsec.md, docs/reviews/FABLE-REVIEW-2026-12-appendix-plat.md
- existing_jira: none (REOS-76 decided against Dependabot)
- labels: fable-review-2026-12, security
- jira_key: REOS-256
- description:

  **Goal.** Vulnerable dependencies, leaked secrets and unpinned inputs are caught by CI rather than by review.

  **Scope.** Weekly dependency audit (NuGet and npm), secret scan on full history, SAST, SBOM and image scan; test_workflows.py asserts SHA pins, permissions, timeouts and concurrency; NuGet lock files and a pinned SDK; lint and an ubuntu SQLite leg.

  **Acceptance.**
  - Each job exists and fails on a seeded example
  - Workflow test fails on a tag-pinned action
  - Restore is locked

  **Reference.** Findings PLAT-10, PLAT-11, PLAT-12, GAP-21, IDSEC-20 in `docs/reviews/FABLE-REVIEW-2026-12.md` on branch `reos-review-fable` (risk detail is in the repository document, not here).

## T-26

- summary: Regional stack hardening: network path, audit and flow logs, edge and container settings
- issue_type: Story
- severity: Medium
- priority: Medium
- suggested_sprint: with REOS-220
- epic: REOS-160
- changes_schema: no
- human_or_decision_only: decision-first (NAT or endpoints; cost)
- findings: PLAT-03, PLAT-05, PLAT-09, PLAT-14
- finding_docs: docs/reviews/FABLE-REVIEW-2026-12.md (sections 3 to 6); docs/reviews/FABLE-REVIEW-2026-12-appendix-plat.md
- existing_jira: related REOS-220 (F13)
- labels: fable-review-2026-12, security
- jira_key: REOS-257
- description:

  **Goal.** The stack has an outbound path, records who did what, and runs containers with least privilege.

  **Scope.** Route tables with NAT or VPC endpoints; CloudTrail, flow logs, WAF logs and alarms; read-only root file system, dropped capabilities, health checks, digest-pinned bases; object lock on evidence, TLS to targets, deletion protection, cache auth.

  **Acceptance.**
  - infra_audit.py rules for each item
  - terraform validate passes where a binary is available

  **Reference.** Findings PLAT-03, PLAT-05, PLAT-09, PLAT-14 in `docs/reviews/FABLE-REVIEW-2026-12.md` on branch `reos-review-fable` (risk detail is in the repository document, not here).

## T-27

- summary: Low-severity authorisation hygiene bundle
- issue_type: Story
- severity: Low
- priority: Low
- suggested_sprint: backlog
- epic: none
- changes_schema: no
- human_or_decision_only: no (AUTHZ-15 needs a short answer)
- findings: AUTHZ-12, AUTHZ-13, AUTHZ-15, AUTHZ-17, AUTHZ-18
- finding_docs: docs/reviews/FABLE-REVIEW-2026-12.md (sections 3 to 6); docs/reviews/FABLE-REVIEW-2026-12-appendix-authz.md
- existing_jira: none
- labels: fable-review-2026-12, security
- jira_key: REOS-258
- description:

  **Goal.** Close the small authorisation gaps in one pass.

  **Scope.** If-Match on security-relevant writes and no global opt-out outside Development; origin check with scheme and port, and on the hub handshake; token analytics limited to its workspace; a member view record instead of the account row; host-wide alert hints only to the operator tenant.

  **Acceptance.**
  - Tests per item
  - Endpoint inventory shows no security-relevant write without a version

  **Reference.** Findings AUTHZ-12, AUTHZ-13, AUTHZ-15, AUTHZ-17, AUTHZ-18 in `docs/reviews/FABLE-REVIEW-2026-12.md` on branch `reos-review-fable` (risk detail is in the repository document, not here).

## T-28

- summary: Low-severity token and key hygiene bundle
- issue_type: Story
- severity: Low
- priority: Low
- suggested_sprint: backlog
- epic: none
- changes_schema: maybe (ingest key expiry column)
- human_or_decision_only: decision-first (lifetimes; what suspension stops)
- findings: IDSEC-12, IDSEC-14, IDSEC-16, IDSEC-18
- finding_docs: docs/reviews/FABLE-REVIEW-2026-12.md (sections 3 to 6); docs/reviews/FABLE-REVIEW-2026-12-appendix-idsec.md
- existing_jira: none
- labels: fable-review-2026-12, security
- jira_key: REOS-259
- description:

  **Goal.** Machine credentials expire, suspension stops them, idempotency keys recover from a dropped connection, the secret access log is bounded.

  **Scope.** Suspended-tenant check for ingest keys and feeds; idempotency finish without the request token, short lease, per-token cap, 413 for oversize; maximum token lifetimes; access-log throttling and retention.

  **Acceptance.**
  - Tests per item

  **Reference.** Findings IDSEC-12, IDSEC-14, IDSEC-16, IDSEC-18 in `docs/reviews/FABLE-REVIEW-2026-12.md` on branch `reos-review-fable` (risk detail is in the repository document, not here).

## T-29

- summary: Exports and files: one formula-neutralisation helper, attachment quota, backup file protection
- issue_type: Story
- severity: Low
- priority: Low
- suggested_sprint: backlog
- epic: none
- changes_schema: no (ICS scope column deferred)
- human_or_decision_only: no
- findings: DATA-12, DATA-15 (attachments, ICS scope), PLAT-15, PLAT-16
- finding_docs: docs/reviews/FABLE-REVIEW-2026-12.md (sections 3 to 6); docs/reviews/FABLE-REVIEW-2026-12-appendix-data.md, docs/reviews/FABLE-REVIEW-2026-12-appendix-plat.md
- existing_jira: none
- labels: fable-review-2026-12, security
- jira_key: REOS-260
- description:

  **Goal.** Every exporter neutralises formulas the same way; shared disk cannot be filled; backup files and the migration tool do not expose data or credentials.

  **Scope.** Single helper covering line-feed and leading-space cases, headers and analytics workbooks; per-tenant attachment quota; backup file modes; migration tool reads its DSN from the environment and validates the schema name.

  **Acceptance.**
  - A test enumerates every exporter with a hostile title
  - Quota enforced with a clear message

  **Reference.** Findings DATA-12, DATA-15 (attachments, ICS scope), PLAT-15, PLAT-16 in `docs/reviews/FABLE-REVIEW-2026-12.md` on branch `reos-review-fable` (risk detail is in the repository document, not here).

## T-30

- summary: Decision: retention of AI draft text in the audit chain
- issue_type: Story
- severity: Low
- priority: Low
- suggested_sprint: backlog
- epic: REOS-159
- changes_schema: no
- human_or_decision_only: yes (decision only)
- findings: DATA-14
- finding_docs: docs/reviews/FABLE-REVIEW-2026-12.md (sections 3 to 6); docs/reviews/FABLE-REVIEW-2026-12-appendix-data.md
- existing_jira: none
- labels: fable-review-2026-12, security
- jira_key: REOS-261
- description:

  **Goal.** Decide whether draft text is stored in audit rows (seven-year retention) or only its hash.

  **Scope.** Owner and legal decision; record as a D-number; update the sub-processor and retention text.

  **Acceptance.**
  - Decision recorded in docs/DECISIONS.md

  **Reference.** Findings DATA-14 in `docs/reviews/FABLE-REVIEW-2026-12.md` on branch `reos-review-fable` (risk detail is in the repository document, not here).

## T-31

- summary: Postgres schema upgrade path
- issue_type: Story
- severity: High (gap)
- priority: High
- suggested_sprint: next+1
- epic: REOS-160
- changes_schema: no (tooling)
- human_or_decision_only: decision-first (generated diffs or hand-written scripts)
- findings: GAP-02
- finding_docs: docs/reviews/FABLE-REVIEW-2026-12.md (sections 3 to 6); docs/reviews/FABLE-REVIEW-2026-12-appendix-gaps.md
- existing_jira: none (REOS-230 ports the tests; this is the mechanism)
- labels: fable-review-2026-12
- jira_key: REOS-262
- description:

  **Goal.** An existing Postgres database can be upgraded when db/schema.sql changes.

  **Scope.** Numbered Postgres upgrade scripts with a chain marker; parity test "baseline plus upgrades equals generated schema"; upgrade_audit.py Postgres mode; expand-only verb on Postgres.

  **Acceptance.**
  - A populated Postgres database upgrades across one synthetic schema change with data intact
  - CI job proves chain equals generated schema

  **Reference.** Findings GAP-02 in `docs/reviews/FABLE-REVIEW-2026-12.md` on branch `reos-review-fable` (risk detail is in the repository document, not here).

## T-32

- summary: Optimistic concurrency is atomic on Postgres
- issue_type: Story
- severity: High (gap)
- priority: High
- suggested_sprint: next+1
- epic: REOS-160
- changes_schema: no
- human_or_decision_only: decision-first (Q-224a)
- findings: GAP-05
- finding_docs: docs/reviews/FABLE-REVIEW-2026-12.md (sections 3 to 6); docs/reviews/FABLE-REVIEW-2026-12-appendix-gaps.md
- existing_jira: none
- labels: fable-review-2026-12
- jira_key: REOS-263
- description:

  **Goal.** Two writes with the same If-Match cannot both succeed on Postgres.

  **Scope.** Version as an EF concurrency token (or the option the owner picks in Q-224a); map the conflict to the existing 409 with the current row; audit of the roughly 80 services.

  **Acceptance.**
  - A Postgres test races two writes on a gate and a task: exactly one 409
  - SQLite behaviour unchanged

  **Reference.** Findings GAP-05 in `docs/reviews/FABLE-REVIEW-2026-12.md` on branch `reos-review-fable` (risk detail is in the repository document, not here).

## T-33

- summary: Offboarding, backup, restore and verify-audit on Postgres
- issue_type: Story
- severity: High (gap)
- priority: High
- suggested_sprint: next+1
- epic: REOS-160
- changes_schema: no
- human_or_decision_only: no
- findings: GAP-06
- finding_docs: docs/reviews/FABLE-REVIEW-2026-12.md (sections 3 to 6); docs/reviews/FABLE-REVIEW-2026-12-appendix-gaps.md
- existing_jira: CHECK FIRST: REOS-230 (In Progress) may already cover part; create only what it does not
- labels: fable-review-2026-12
- jira_key: REOS-264
- description:

  **Goal.** The SaaS edition can export and delete a tenant and can be backed up and restored.

  **Scope.** Provider-neutral export, deletion and audit purge; documented and drilled managed-Postgres backup and point-in-time restore; verify-audit against Postgres.

  **Acceptance.**
  - No offboarding route answers 501 on Postgres
  - A restore drill job runs against a Postgres service in CI

  **Reference.** Findings GAP-06 in `docs/reviews/FABLE-REVIEW-2026-12.md` on branch `reos-review-fable` (risk detail is in the repository document, not here).

## T-34

- summary: Postgres gating and platform decisions: required checks, explicit 501 list, collation, version
- issue_type: Story
- severity: Medium (gap)
- priority: Medium
- suggested_sprint: next+1
- epic: REOS-160
- changes_schema: no
- human_or_decision_only: decision-first (Q-198c collation; when checks become required)
- findings: GAP-23, LINK-03
- finding_docs: docs/reviews/FABLE-REVIEW-2026-12.md (sections 3 to 6); docs/reviews/FABLE-REVIEW-2026-12-appendix-gaps.md, docs/reviews/FABLE-REVIEW-2026-12-appendix-link.md
- existing_jira: none
- labels: fable-review-2026-12
- jira_key: REOS-265
- description:

  **Goal.** A Postgres regression blocks a merge, and production matches what CI proves.

  **Scope.** Make the Postgres workflows required; replace the blanket 501 allowance with a named list; decide and enforce the collation (fail start on mismatch); one Postgres major version in CI and infra; a repeat-run job for the concurrency classes.

  **Acceptance.**
  - Branch protection lists the Postgres jobs
  - Role matrix fails on an unexpected 501
  - Collation rule in the runbook and Terraform

  **Reference.** Findings GAP-23, LINK-03 in `docs/reviews/FABLE-REVIEW-2026-12.md` on branch `reos-review-fable` (risk detail is in the repository document, not here).

## T-35

- summary: Backups: off-box, encrypted, complete, and watched
- issue_type: Story
- severity: High (gap)
- priority: High
- suggested_sprint: next+1
- epic: none
- changes_schema: no
- human_or_decision_only: decision-first (storage target)
- findings: GAP-28, PLAT-15
- finding_docs: docs/reviews/FABLE-REVIEW-2026-12.md (sections 3 to 6); docs/reviews/FABLE-REVIEW-2026-12-appendix-gaps.md, docs/reviews/FABLE-REVIEW-2026-12-appendix-plat.md
- existing_jira: none (REOS-14 is the original backup story)
- labels: fable-review-2026-12
- jira_key: REOS-266
- description:

  **Goal.** A lost disk loses at most one interval, and a restore brings back keys, secrets and attachments with the database.

  **Scope.** Off-site target with client-side encryption; include key ring, secret files, attachments, exports and runtime settings; weekly verified restore; health turns unhealthy on a stale backup.

  **Acceptance.**
  - DR drill restores from the off-site copy on a clean machine
  - Stale backup raises an alert and fails readiness

  **Reference.** Findings GAP-28, PLAT-15 in `docs/reviews/FABLE-REVIEW-2026-12.md` on branch `reos-review-fable` (risk detail is in the repository document, not here).

## T-36

- summary: Observability export and an operator alert channel
- issue_type: Story
- severity: High (gap)
- priority: Medium
- suggested_sprint: next+1
- epic: none
- changes_schema: no (exporter) or yes (SLO history table)
- human_or_decision_only: decision-first (targets, channel)
- findings: GAP-14, enhancement G6
- finding_docs: docs/reviews/FABLE-REVIEW-2026-12.md (sections 3 to 6); docs/reviews/FABLE-REVIEW-2026-12-appendix-gaps.md
- existing_jira: none (REOS-206 is Done)
- labels: fable-review-2026-12
- jira_key: REOS-267
- description:

  **Goal.** Metrics and traces leave the process and someone is told when the host is unhealthy and nobody is signed in.

  **Scope.** OTLP exporter behind a config key; JSON console sink; host-wide alerts to email or webhook; counters for integration calls and the public API.

  **Acceptance.**
  - Exporter covered by a test with a local collector
  - A stalled sync or failed audit chain reaches the operator channel

  **Reference.** Findings GAP-14, enhancement G6 in `docs/reviews/FABLE-REVIEW-2026-12.md` on branch `reos-review-fable` (risk detail is in the repository document, not here).

## T-37

- summary: Audit screen shows the hash-chain state
- issue_type: Story
- severity: Medium (gap)
- priority: High
- suggested_sprint: next
- epic: none
- changes_schema: no
- human_or_decision_only: no
- findings: GAP-09
- finding_docs: docs/reviews/FABLE-REVIEW-2026-12.md (sections 3 to 6); docs/reviews/FABLE-REVIEW-2026-12-appendix-gaps.md
- existing_jira: none
- labels: fable-review-2026-12
- jira_key: REOS-268
- description:

  **Goal.** Governance Officers see that the log is chained and verified, and can re-check.

  **Scope.** Replace the "not hash-chained" copy; show status, verified time, first bad row and a re-check action; update the spec.

  **Acceptance.**
  - Screen reflects the integrity endpoint
  - e2e spec asserts the new copy in both themes

  **Reference.** Findings GAP-09 in `docs/reviews/FABLE-REVIEW-2026-12.md` on branch `reos-review-fable` (risk detail is in the repository document, not here).

## T-38

- summary: Screens for Jira write-back and approval policies
- issue_type: Story
- severity: Medium (gap)
- priority: Medium
- suggested_sprint: next+1
- epic: REOS-157
- changes_schema: no
- human_or_decision_only: no
- findings: GAP-08, LINK-15
- finding_docs: docs/reviews/FABLE-REVIEW-2026-12.md (sections 3 to 6); docs/reviews/FABLE-REVIEW-2026-12-appendix-gaps.md, docs/reviews/FABLE-REVIEW-2026-12-appendix-link.md
- existing_jira: none (REOS-168 and REOS-113 delivered the APIs)
- labels: fable-review-2026-12
- jira_key: REOS-269
- description:

  **Goal.** Two shipped features become usable without the API.

  **Scope.** Jira write-back settings, queue, approve, retry and consent; approval policy editor, requests and exceptions; UI rule D41.

  **Acceptance.**
  - Playwright specs against the real API for both
  - axe clean in both themes

  **Reference.** Findings GAP-08, LINK-15 in `docs/reviews/FABLE-REVIEW-2026-12.md` on branch `reos-review-fable` (risk detail is in the repository document, not here).

## T-39

- summary: Screens for inbound webhooks, ingest keys and an AI hub with the query box
- issue_type: Story
- severity: Medium (gap)
- priority: Low
- suggested_sprint: backlog
- epic: REOS-157
- changes_schema: no
- human_or_decision_only: no
- findings: GAP-08, GAP-10, enhancement G13
- finding_docs: docs/reviews/FABLE-REVIEW-2026-12.md (sections 3 to 6); docs/reviews/FABLE-REVIEW-2026-12-appendix-gaps.md
- existing_jira: none
- labels: fable-review-2026-12
- jira_key: REOS-270
- description:

  **Goal.** Remaining API-only features get a screen; the AI nav entry stops saying nothing is built.

  **Scope.** Integrations sub-pages for inbound receivers and ingest keys; AI hub linking the built features with the read-only query.

  **Acceptance.**
  - Each screen has a spec
  - Placeholder removed

  **Reference.** Findings GAP-08, GAP-10, enhancement G13 in `docs/reviews/FABLE-REVIEW-2026-12.md` on branch `reos-review-fable` (risk detail is in the repository document, not here).

## T-40

- summary: Scheduled work and housekeeping: key rewrap, train archive, holiday calendar, multi-host switch
- issue_type: Story
- severity: Medium (gap)
- priority: Medium
- suggested_sprint: next+1
- epic: none
- changes_schema: no
- human_or_decision_only: decision-first (batch cadence; archive or drop the column)
- findings: GAP-11, GAP-12, GAP-16
- finding_docs: docs/reviews/FABLE-REVIEW-2026-12.md (sections 3 to 6); docs/reviews/FABLE-REVIEW-2026-12-appendix-gaps.md
- existing_jira: none
- labels: fable-review-2026-12
- jira_key: REOS-271
- description:

  **Goal.** Things that should happen on a schedule do; the holiday calendar never runs out silently.

  **Scope.** Schedule key rewrap after rotation; train archive action or removal of the unused column filter; seed holidays for the current year plus two and a data-quality finding when next year is empty; one Hosting:Mode switch that turns on every queue key and the backplane.

  **Acceptance.**
  - Jobs registered and tested
  - Due dates in 2028 use holidays
  - Start refused in multi-host mode without the backplane

  **Reference.** Findings GAP-11, GAP-12, GAP-16 in `docs/reviews/FABLE-REVIEW-2026-12.md` on branch `reos-review-fable` (risk detail is in the repository document, not here).

## T-41

- summary: Performance: overview query, push coalescing, bundle splitting and compression
- issue_type: Story
- severity: Medium (gap)
- priority: Medium
- suggested_sprint: next+1
- epic: none
- changes_schema: no (audit index deferred to the next schema upgrade)
- human_or_decision_only: no
- findings: GAP-25, GAP-33, GAP-34, GAP-35
- finding_docs: docs/reviews/FABLE-REVIEW-2026-12.md (sections 3 to 6); docs/reviews/FABLE-REVIEW-2026-12-appendix-gaps.md
- existing_jira: none
- labels: fable-review-2026-12
- jira_key: REOS-272
- description:

  **Goal.** Page load and live updates stay fast as history and viewers grow.

  **Scope.** Overview projection with a date floor and no per-pair queries; debounce and targeted refetch on pushes; lazy routes; response compression and immutable cache headers.

  **Acceptance.**
  - Main bundle under an agreed budget
  - Load test covers 50 hub clients during a run
  - No regression in the existing load figures

  **Reference.** Findings GAP-25, GAP-33, GAP-34, GAP-35 in `docs/reviews/FABLE-REVIEW-2026-12.md` on branch `reos-review-fable` (risk detail is in the repository document, not here).

## T-42

- summary: Test gaps: untested actions, unstubbed e2e smoke, skip baseline, checks missing from CI
- issue_type: Story
- severity: Low (gap)
- priority: Medium
- suggested_sprint: next+1
- epic: none
- changes_schema: no
- human_or_decision_only: no
- findings: GAP-18, GAP-19, GAP-20, GAP-21, GAP-22, GAP-27 (contrast)
- finding_docs: docs/reviews/FABLE-REVIEW-2026-12.md (sections 3 to 6); docs/reviews/FABLE-REVIEW-2026-12-appendix-gaps.md
- existing_jira: none
- labels: fable-review-2026-12
- jira_key: REOS-273
- description:

  **Goal.** The few untested actions get contract tests and newer screens are exercised against the real server.

  **Scope.** Contract tests for the twelve routes (the direct gate waive first); one unstubbed smoke spec per stub-only screen; skip baseline that fails on growth; contrast matrix and a weekly load job in CI.

  **Acceptance.**
  - Tests exist and pass
  - Skip count is pinned

  **Reference.** Findings GAP-18, GAP-19, GAP-20, GAP-21, GAP-22, GAP-27 (contrast) in `docs/reviews/FABLE-REVIEW-2026-12.md` on branch `reos-review-fable` (risk detail is in the repository document, not here).

## T-43

- summary: Runbooks: incident, per-tenant restore, region loss, Postgres operation; fix numbering and the upgrade table
- issue_type: Story
- severity: Medium (gap)
- priority: Medium
- suggested_sprint: next+1
- epic: none
- changes_schema: no
- human_or_decision_only: decision-first (per-tenant restore position)
- findings: GAP-29, GAP-17, LINK-08, LINK-19
- finding_docs: docs/reviews/FABLE-REVIEW-2026-12.md (sections 3 to 6); docs/reviews/FABLE-REVIEW-2026-12-appendix-gaps.md, docs/reviews/FABLE-REVIEW-2026-12-appendix-link.md
- existing_jira: none
- labels: fable-review-2026-12
- jira_key: REOS-274
- description:

  **Goal.** An operator can follow the runbook for the situations the SaaS will meet.

  **Scope.** Four one-page procedures; a "Running on Postgres" section with the configuration keys; the four missing upgrade rows; unique section numbers; a check that every upgrade script is named.

  **Acceptance.**
  - Doc-lint test for numbering and upgrade names
  - Each procedure reviewed by the owner

  **Reference.** Findings GAP-29, GAP-17, LINK-08, LINK-19 in `docs/reviews/FABLE-REVIEW-2026-12.md` on branch `reos-review-fable` (risk detail is in the repository document, not here).

## T-44

- summary: Retention sweep and the data-subject position
- issue_type: Story
- severity: Low (gap)
- priority: Low
- suggested_sprint: backlog
- epic: none
- changes_schema: maybe
- human_or_decision_only: decision-first
- findings: GAP-31
- finding_docs: docs/reviews/FABLE-REVIEW-2026-12.md (sections 3 to 6); docs/reviews/FABLE-REVIEW-2026-12-appendix-gaps.md
- existing_jira: none
- labels: fable-review-2026-12
- jira_key: REOS-275
- description:

  **Goal.** Tables that grow with use are pruned by rule, and there is a stated answer for a person's erasure request.

  **Scope.** One retention job with per-table settings; decision on pseudonymising a person while keeping audit rows.

  **Acceptance.**
  - Job tested
  - Decision recorded

  **Reference.** Findings GAP-31 in `docs/reviews/FABLE-REVIEW-2026-12.md` on branch `reos-review-fable` (risk detail is in the repository document, not here).

## T-45

- summary: Integration trial week and pilot evidence (human-led)
- issue_type: Story
- severity: High (gap)
- priority: High
- suggested_sprint: next
- epic: REOS-9
- changes_schema: no
- human_or_decision_only: yes (human only)
- findings: GAP-07, GAP-32, GAP-27, JIRA-02, JIRA-03
- finding_docs: docs/reviews/FABLE-REVIEW-2026-12.md (sections 3 to 6); docs/reviews/FABLE-REVIEW-2026-12-appendix-gaps.md, docs/reviews/FABLE-REVIEW-2026-12.md section 6
- existing_jira: CHECK FIRST: REOS-208 (Done) and REOS-210 (Done) cover parts in name; this records the evidence they lack
- labels: fable-review-2026-12
- jira_key: REOS-276
- description:

  **Goal.** Every integration meets a real counterpart once and the pilot outcome is on record.

  **Scope.** Throwaway tenants for Jira, ServiceNow, an IdP pair, GitHub, Slack and Microsoft 365; real KMS, email and AI key; tick the checklists; capture wire samples back into the recorded fakes; a screen-reader pass; record the pilot.

  **Acceptance.**
  - Each checklist ticked or annotated with a defect link
  - Pilot record in docs/PILOT_GUIDE.md

  **Reference.** Findings GAP-07, GAP-32, GAP-27, JIRA-02, JIRA-03 in `docs/reviews/FABLE-REVIEW-2026-12.md` on branch `reos-review-fable` (risk detail is in the repository document, not here).

## T-46

- summary: Billing provider, seat limits on provisioning and plan feature enforcement
- issue_type: Story
- severity: Medium (gap)
- priority: Low
- suggested_sprint: backlog
- epic: REOS-160
- changes_schema: no
- human_or_decision_only: decision-first
- findings: GAP-13, AUTHZ-16, LINK-14
- finding_docs: docs/reviews/FABLE-REVIEW-2026-12.md (sections 3 to 6); docs/reviews/FABLE-REVIEW-2026-12-appendix-authz.md, docs/reviews/FABLE-REVIEW-2026-12-appendix-gaps.md, docs/reviews/FABLE-REVIEW-2026-12-appendix-link.md
- existing_jira: none (REOS-203 is Done on a sandbox provider)
- labels: fable-review-2026-12
- jira_key: REOS-277
- description:

  **Goal.** What the price list sells is what the API enforces.

  **Scope.** Provider decision and one adapter; seat limit in SCIM provisioning; enforce or relabel executive analytics, audit export, regional data; drop or label features with no implementation.

  **Acceptance.**
  - A lower-plan tenant is refused the gated features, or the plan text says "not enforced"

  **Reference.** Findings GAP-13, AUTHZ-16, LINK-14 in `docs/reviews/FABLE-REVIEW-2026-12.md` on branch `reos-review-fable` (risk detail is in the repository document, not here).

## T-47

- summary: Documentation consistency pass
- issue_type: Story
- severity: Low
- priority: Medium
- suggested_sprint: next
- epic: none
- changes_schema: no
- human_or_decision_only: decision-first for two items (is the Team branch retired; is Redis an accepted stack component)
- findings: LINK-04, LINK-05, LINK-06, LINK-07, LINK-10, LINK-16, LINK-20, JIRA-01, JIRA-05, JIRA-06
- finding_docs: docs/reviews/FABLE-REVIEW-2026-12.md (sections 3 to 6); docs/reviews/FABLE-REVIEW-2026-12-appendix-link.md, docs/reviews/FABLE-REVIEW-2026-12.md section 6
- existing_jira: none
- labels: fable-review-2026-12, security
- jira_key: REOS-278
- description:

  **Goal.** Documents agree with each other and with the code on the Postgres track, counts, decisions and sprint history.

  **Scope.** CLAUDE.md (decision range, stack, layout, metric count, stale pointer); annotate superseded decisions; one Postgres status paragraph the others link to; dated "superseded" lines on old reviews; roadmap Sprints 14 and 15; stale counts and file names; stale generated reports.

  **Acceptance.**
  - Every item in the LINK-07 table corrected
  - No living document says there is no Postgres provider

  **Reference.** Findings LINK-04, LINK-05, LINK-06, LINK-07, LINK-10, LINK-16, LINK-20, JIRA-01, JIRA-05, JIRA-06 in `docs/reviews/FABLE-REVIEW-2026-12.md` on branch `reos-review-fable` (risk detail is in the repository document, not here).

## T-48

- summary: One gate: make regress.sh and ci.yml run the same checks, plus doc and count lint
- issue_type: Story
- severity: Medium
- priority: Medium
- suggested_sprint: next
- epic: none
- changes_schema: no
- human_or_decision_only: no
- findings: LINK-09, LINK-07 (tooling), GAP-17
- finding_docs: docs/reviews/FABLE-REVIEW-2026-12.md (sections 3 to 6); docs/reviews/FABLE-REVIEW-2026-12-appendix-gaps.md, docs/reviews/FABLE-REVIEW-2026-12-appendix-link.md
- existing_jira: none
- labels: fable-review-2026-12, security
- jira_key: REOS-279
- description:

  **Goal.** A green local gate and a green CI mean the same thing.

  **Scope.** Add the missing steps on each side; rewrite the gate table in docs/REGRESSION.md from the script; fix or remove schema_inventory.py; a doc check for the canonical counts.

  **Acceptance.**
  - A table in REGRESSION.md generated from regress.sh
  - seed_and_query, the workflow and Dockerfile tests run in CI; infra and upgrade audits, generated-file checks and web unit tests run locally

  **Reference.** Findings LINK-09, LINK-07 (tooling), GAP-17 in `docs/reviews/FABLE-REVIEW-2026-12.md` on branch `reos-review-fable` (risk detail is in the repository document, not here).

## T-49

- summary: Rule conformance: system clock, silent catches, PRAGMA helper, the missing config key
- issue_type: Story
- severity: Low
- priority: Low
- suggested_sprint: backlog
- epic: none
- changes_schema: no
- human_or_decision_only: decision-first for the config key (open item 9)
- findings: LINK-11, LINK-12, LINK-13, LINK-18
- finding_docs: docs/reviews/FABLE-REVIEW-2026-12.md (sections 3 to 6); docs/reviews/FABLE-REVIEW-2026-12-appendix-link.md
- existing_jira: none
- labels: fable-review-2026-12, security
- jira_key: REOS-280
- description:

  **Goal.** The few departures from the non-negotiable rules are removed or written down as exemptions.

  **Scope.** TimeProvider in the three places; a log line in the twelve silent catches; one helper for raw SQLite connections; wire or relabel Governance:BlockOnChgMismatch; architecture tests for the clock and catch rules.

  **Acceptance.**
  - Architecture tests fail on a new violation

  **Reference.** Findings LINK-11, LINK-12, LINK-13, LINK-18 in `docs/reviews/FABLE-REVIEW-2026-12.md` on branch `reos-review-fable` (risk detail is in the repository document, not here).

## T-50

- summary: docs/QUESTIONS.md: status line per question, index, and an owner pass
- issue_type: Story
- severity: Low
- priority: Low
- suggested_sprint: backlog
- epic: none
- changes_schema: no
- human_or_decision_only: yes (human: 382 "say if wrong" items need an answer or a silence rule)
- findings: LINK-17
- finding_docs: docs/reviews/FABLE-REVIEW-2026-12.md (sections 3 to 6); docs/reviews/FABLE-REVIEW-2026-12-appendix-link.md
- existing_jira: none
- labels: fable-review-2026-12, security
- jira_key: REOS-281
- description:

  **Goal.** It is possible to tell which questions are open.

  **Scope.** A status line under every heading and a generated index; fix duplicate and dangling ids; mark the three answered by decisions; owner pass or a rule that silence after N days is acceptance.

  **Acceptance.**
  - Index generated by a script and checked in CI
  - Q-222d and Q-085a answered or assigned

  **Reference.** Findings LINK-17 in `docs/reviews/FABLE-REVIEW-2026-12.md` on branch `reos-review-fable` (risk detail is in the repository document, not here).

## T-51

- summary: Jira hygiene (coordinator or owner)
- issue_type: Story
- severity: Low
- priority: Low
- suggested_sprint: backlog
- epic: none
- changes_schema: no
- human_or_decision_only: yes (human only)
- findings: JIRA-01, JIRA-04, JIRA-07
- finding_docs: docs/reviews/FABLE-REVIEW-2026-12.md (sections 3 to 6); docs/reviews/FABLE-REVIEW-2026-12.md section 6
- existing_jira: none
- labels: fable-review-2026-12, security
- jira_key: REOS-282
- description:

  **Goal.** The board reflects reality.

  **Scope.** Confirm or reopen REOS-198, 201 and 204 against their review files; set the epics' status; link REOS-88 and REOS-89 as duplicates.

  **Acceptance.**
  - Each item actioned by a person; no automated transition

  **Reference.** Findings JIRA-01, JIRA-04, JIRA-07 in `docs/reviews/FABLE-REVIEW-2026-12.md` on branch `reos-review-fable` (risk detail is in the repository document, not here).

## T-52

- summary: Enhancement: reference links on a release and its steps (bridge, dashboards, pipeline runs)
- issue_type: Story
- severity: n/a
- priority: Low
- suggested_sprint: backlog
- epic: none
- changes_schema: yes (one table)
- human_or_decision_only: decision-first
- findings: GAP-15, enhancement G3
- finding_docs: docs/reviews/FABLE-REVIEW-2026-12.md (sections 3 to 6); docs/reviews/FABLE-REVIEW-2026-12-appendix-gaps.md
- existing_jira: none
- labels: fable-review-2026-12
- jira_key: REOS-283
- description:

  **Goal.** People in a live run reach the bridge and dashboards from the release.

  **Scope.** Links on a release and step; a comm token for the bridge.

  **Acceptance.**
  - Schema first; screen and token covered by tests

  **Reference.** Findings GAP-15, enhancement G3 in `docs/reviews/FABLE-REVIEW-2026-12.md` on branch `reos-review-fable` (risk detail is in the repository document, not here).

## T-53

- summary: Enhancement: immutable artifact reference per product
- issue_type: Story
- severity: n/a
- priority: Low
- suggested_sprint: backlog
- epic: none
- changes_schema: yes (one column)
- human_or_decision_only: decision-first
- findings: GAP-15, enhancement G4
- finding_docs: docs/reviews/FABLE-REVIEW-2026-12.md (sections 3 to 6); docs/reviews/FABLE-REVIEW-2026-12-appendix-gaps.md
- existing_jira: none
- labels: fable-review-2026-12
- jira_key: REOS-284
- description:

  **Goal.** Each product in a release names the exact commit or image digest shipped.

  **Scope.** Field, validation that flags mutable tags, prefill from the GitHub manifest, evidence pack line.

  **Acceptance.**
  - Schema first; evidence pack shows the reference

  **Reference.** Findings GAP-15, enhancement G4 in `docs/reviews/FABLE-REVIEW-2026-12.md` on branch `reos-review-fable` (risk detail is in the repository document, not here).

## T-54

- summary: Enhancement: audit streaming for SIEM
- issue_type: Story
- severity: n/a
- priority: Low
- suggested_sprint: backlog
- epic: REOS-157
- changes_schema: maybe
- human_or_decision_only: decision-first
- findings: GAP-15, enhancement G12, LINK-14
- finding_docs: docs/reviews/FABLE-REVIEW-2026-12.md (sections 3 to 6); docs/reviews/FABLE-REVIEW-2026-12-appendix-gaps.md, docs/reviews/FABLE-REVIEW-2026-12-appendix-link.md
- existing_jira: none
- labels: fable-review-2026-12
- jira_key: REOS-285
- description:

  **Goal.** Enterprise customers can stream sealed audit rows to their SIEM (the plan list already names the feature).

  **Scope.** Webhook sink of sealed rows and a pull cursor API.

  **Acceptance.**
  - Delivery is at-least-once and ordered per chain

  **Reference.** Findings GAP-15, enhancement G12, LINK-14 in `docs/reviews/FABLE-REVIEW-2026-12.md` on branch `reos-review-fable` (risk detail is in the repository document, not here).

## T-55

- summary: Enhancement: tenant onboarding wizard
- issue_type: Story
- severity: n/a
- priority: Low
- suggested_sprint: backlog
- epic: REOS-160
- changes_schema: no
- human_or_decision_only: decision-first
- findings: enhancement G15, GAP-08
- finding_docs: docs/reviews/FABLE-REVIEW-2026-12.md (sections 3 to 6); docs/reviews/FABLE-REVIEW-2026-12-appendix-gaps.md
- existing_jira: none (REOS-221 built provisioning with a region)
- labels: fable-review-2026-12
- jira_key: REOS-286
- description:

  **Goal.** A new customer can be created, invited and put on a plan without the API.

  **Scope.** Create tenant, first admin invite, plan or trial, region; suspend and rename.

  **Acceptance.**
  - e2e spec for the flow; operator-only

  **Reference.** Findings enhancement G15, GAP-08 in `docs/reviews/FABLE-REVIEW-2026-12.md` on branch `reos-review-fable` (risk detail is in the repository document, not here).

## T-56

- summary: Enhancement: automatic approval prompts in Slack and Teams, updated after the decision
- issue_type: Story
- severity: n/a
- priority: Low
- suggested_sprint: backlog
- epic: REOS-157
- changes_schema: no
- human_or_decision_only: no (after T-19)
- findings: enhancement G11
- finding_docs: docs/reviews/FABLE-REVIEW-2026-12.md (sections 3 to 6); docs/reviews/FABLE-REVIEW-2026-12.md section 6
- existing_jira: none
- labels: fable-review-2026-12
- jira_key: REOS-287
- description:

  **Goal.** Approvers are prompted where they work and the message reflects the outcome.

  **Scope.** Send on approval request; update on decision; respects the linking rule of T-19.

  **Acceptance.**
  - Covered against the recorded fakes; one real trial in T-45

  **Reference.** Findings enhancement G11 in `docs/reviews/FABLE-REVIEW-2026-12.md` on branch `reos-review-fable` (risk detail is in the repository document, not here).
