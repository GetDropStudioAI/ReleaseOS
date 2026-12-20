<!-- Appendix to docs/reviews/FABLE-REVIEW-2026-12.md. Area reviewer's full notes, verbatim apart from path clean-up. Severities here are the area reviewer's first rating; the canonical rating is the table in the main document. -->

# IDSEC review: identity federation, tokens and secrets

Reviewer area: SSO (OIDC/SAML), SCIM, API tokens / ingest keys, idempotency keys, per-tenant secrets and Data Protection, secret grep (tree + history), logging of sensitive data.
Branch `reos-review-fable` (= `main` head), read-only. `dotnet` is not installed, so nothing below was executed against a running host: every finding was traced by reading the code path end to end; where a runtime check would add certainty it says so.
Prior reviews read: `docs/SECURITY_REVIEW.md`, `docs/SECURITY_SCAN.md`, `docs/security/scan-authn.md`, `scan-config-supplychain.md`, `docs/SSO_SCIM.md`, `docs/SSO_IDP_CHECKLIST.md`, `docs/TENANT_SECRETS_DESIGN.md`, `docs/TENANCY.md`, `docs/QUESTIONS.md` (Q-199*, Q-200*, Q-202*, Q-SEC-B*), `docs/reviews/REOS-204-finish.md`.

Paths are relative to `/home/user/ReleaseOS`. `Api/` = `src/ReleaseMgmt.Api/`, `Infra/` = `src/ReleaseMgmt.Infrastructure/`.

---

## Findings

### IDSEC-01: A workspace-level admin controls the whole tenant's identity (SSO, SCIM, group-to-role table, sign-in workspace) and can escalate into any other workspace
- Severity: High
- Evidence:
  - `Api/Endpoints/SsoAdminEndpoints.cs:41-65`: every route is `RequireAuthorization(Policies.Admin)`; `Api/Auth/Policies.cs:24` `Admin = RTE or ReleaseManager`; `Api/Auth/WorkspaceResolution.cs:98,109-122` replaces the role claims with the role held **in the workspace the caller names** (`X-Workspace`), so "Admin" means "RTE/RM in any one workspace of the tenant".
  - `Infra/Sso/TenantSsoService.cs:61` `GetStateAsync` returns **every** non-archived workspace of the tenant (`db.Set<Workspaces>()…`, tenant-filtered, not membership-filtered); `:96` `DefaultWorkspaceId` is validated only as "a workspace of the tenant", not one the actor belongs to; `:110` only protocol and issuer are locked while Active, `DefaultWorkspaceId`, `GroupClaim`, `ClientId`, `SsoUrl` stay editable.
  - `Infra/Sso/TenantSsoService.cs:315-331` any role (incl. `GovernanceOfficer`) can be mapped to any group string; `:360-374` the same admin mints a SCIM token.
  - `Infra/Sso/ScimService.cs:198-206` SCIM "Link": an existing account of the tenant found by email becomes SCIM-managed; `Infra/Sso/ScimRoleSync.cs:31-35` then sets `Users.IsActive = su.Active && role != null`, `Users.Role`, and creates/updates the membership of the **sign-in workspace** with the mapped role.
  - `Infra/Sso/SamlResponseValidator.cs:113` SAML identities are always `EmailVerified: true`; `Infra/Sso/SsoIdentityResolver.cs:45-51` an unbound account of the tenant is adopted by email.
- Scenario (all with endpoints an RTE of workspace A already has; verified by reading, not run):
  1. Escalate into workspace B: `GET /api/v1/sso` (learn B's id) → `PUT /sso/provider` with `defaultWorkspaceId = B` → `PUT /sso/mappings {group:"x", role:"GovernanceOfficer"}` → `POST /sso/scim-tokens` → with that token `POST /scim/v2/Users` for the attacker's own email ("Link") and `POST /scim/v2/Groups {displayName:"x", members:[self]}` → `ScimRoleSync` makes the attacker GovernanceOfficer (or RM/RTE) in workspace B. No one in B is asked. This also breaks the RTE vs Governance Officer separation of duties inside a single workspace.
  2. Lock out / deactivate anyone in the tenant, including other workspaces' admins: SCIM-link their email with `active:false` (or with no mapped group) → `IsActive=0`, sessions evicted (`ScimService.cs:213`), API tokens they own stop.
  3. Where no connection exists yet (or after `provider:disable`, which also drops `EnforceSso`): point the tenant at an IdP the attacker runs (SAML metadata import or OIDC issuer) and assert the email of any unbound account of the tenant → signed in as that account, keeping its memberships in every other workspace.
  4. Same policy guards `POST /tenant-secrets/keys:shred` (`Api/Endpoints/TenantSecretsEndpoints.cs:29,48`): one workspace admin irreversibly destroys every workspace's integration credentials of the tenant with a typed slug and a reason; no second person, no legal-hold check.
- Fix: introduce a tenant-owner capability (a `Tenants`-level membership/role, or at minimum "Admin in every workspace of the tenant / in the tenant's oldest workspace") and require it for `/sso/*`, SCIM token minting, `/tenant-secrets/*` (shred additionally: two-person approval and refuse under an active legal hold), offboarding and billing. Until then: restrict `DefaultWorkspaceId` to workspaces the actor administers, and refuse SCIM "Link" of an account that holds an admin membership the token's creator does not.
- Effort: L
- Schema change: yes (tenant-level role)   - Needs human decision: yes
- Status vs prior reviews: previously noted in docs/QUESTIONS.md Q-200j and Q-202s ("say if a tenant owner role is wanted") still open; the cross-workspace escalation, SoD break and tenant-wide deactivation consequences are new

### IDSEC-02: The ECS task role may create, use and schedule deletion of any KMS key in the region
- Severity: Medium
- Evidence: `infra/modules/region/main.tf:429-437` `Action = ["kms:Decrypt","kms:Encrypt","kms:GenerateDataKey","kms:DescribeKey","kms:CreateKey","kms:ScheduleKeyDeletion"]`, `Resource = "*"`, only condition `aws:RequestedRegion`. The same file's `aws_kms_key.data` (`:29`) encrypts the database, cache, queues, buckets, logs and the stack secret.
- Scenario: any code-execution or logic flaw in the app (or a wrong `TenantKeys.KmsKeyRef` reaching `DestroyKekAsync`, `Infra/Secrets/TenantKeyService.cs:286`) can call `ScheduleKeyDeletion` on the region's data key (or any other team's key in the account/region) and decrypt with any key whose policy defers to IAM. The app only ever needs its own per-tenant KEKs (`Secrets:Kms:KeyPrefix`, default `reos-tenant-`).
- Fix: scope the statement with `kms:ResourceAliases`/`aws:ResourceTag` (e.g. alias `alias/reos-tenant-*` or a `reos:purpose=tenant-kek` tag enforced with `aws:RequestTag` on `CreateKey`), add an explicit `Deny` of `kms:ScheduleKeyDeletion`/`DisableKey` on `aws_kms_key.data.arn`, and give the data key its own narrow statement (Decrypt/GenerateDataKey only). Add the rule to `tools/infra_audit.py`.
- Effort: S
- Schema change: no   - Needs human decision: no
- Status vs prior reviews: new

### IDSEC-03: Several tenant secrets are outside the per-tenant envelope, so key rotation, crypto-shredding and offboarding do not cover them
- Severity: Medium
- Evidence: still protected only by the host-wide Data Protection key ring (one purpose string per tenant/workspace, but one ring):
  - OIDC client secret: `Infra/Sso/TenantSsoCredentials.cs:22-48` (`ReleaseMgmt.TenantSso.OidcSecret.v1`, file `secrets/tenant-sso/{tenant}/oidc.secret`)
  - inbound webhook signing secrets: `Infra/Webhooks/InboundSecrets.cs:28-40`
  - outbound webhook signing secrets: `Infra/Webhooks/WebhookSeams.cs:53-65`
  - deployment-control secrets: `Infra/Sync/DataProtectionControlSecrets.cs:16-28`
  - email provider credentials: `Infra/Email/EmailCore.cs:141`
  - webhook URLs in rows: `Infra/Comms/WebhookUrlVault.cs:52-53` (`WebhookDestinations.ProtectedUrl`, `db/schema.sql:595`)
  - Only connector, AI, GitHub App, GitHub protection and Slack credentials go through `SecretFileStore`/`ISecretEnvelope`.
  - `docs/TENANT_SECRETS_DESIGN.md` goal: "deleting a tenant's key (crypto-shredding) makes its secrets unrecoverable".
- Scenario: a tenant is offboarded and its keys shredded; the operator (or anyone with a backup of `keys/` + `secrets/`, or of the database for webhook URLs) can still decrypt that tenant's IdP client secret, webhook signing secrets and Slack/Teams webhook addresses. `SecretAccessLog` shows no access to them at all, and `keys:rotate`/`rewrap` do nothing for them.
- Fix: move the remaining stores onto `SecretFileStore` (names `tenant-sso:oidc`, `inbound-webhook:{id}`, `outbound-webhook:{id}`, `control:{id}`, `email:{name}`), with the same idempotent legacy migration `SecretMigrator` already does; for `ProtectedUrl` either envelope the column value or state the exception in the shred dialog and the offboarding certificate. Extend the canary scan test to these stores.
- Effort: M
- Schema change: no (the `ProtectedUrl LIKE 'CfDJ8%'` CHECK would change if the column is moved)   - Needs human decision: yes (scope/priority)
- Status vs prior reviews: previously noted in docs/QUESTIONS.md Q-202p (webhook URL vault, outbound signing secrets) still open; the OIDC client secret, inbound secrets, control secrets and email credentials are not listed there

### IDSEC-04: With `Tenancy:RequireTenantContext=true` (what `infra/` sets) the host cannot start, and the cookie pipeline creates unscoped contexts
- Severity: Medium (fails closed; blocks the SaaS configuration, and shows strict mode has never run through the real pipeline)
- Evidence:
  - `infra/modules/region/main.tf:487` and `infra/stack-config/us.json:49`, `eu.json:47` turn it on.
  - `Infra/Persistence/ReleaseDbContext.cs:27` throws `TenantContextMissingException` when a context is created with no tenant, no workspace and no host-wide declaration.
  - Unscoped creations on the start-up and authentication path: `Api/Program.cs:299` (start-up, before the first `HostWide()` at `:315`), `Api/Auth/RequestSecurity.cs:98` (`SessionValidator`, runs in cookie `OnValidatePrincipal`, before `WorkspaceResolution`), `Api/Auth/WorkspaceResolution.cs:58`, `Api/Auth/SessionLifetime.cs:95,124` (sign-out and loading the revocation list), `Api/Auth/UserProvisioner.cs:24`, `Api/Auth/IdpIdentityBinder.cs:25,65` (host OIDC sign-in).
  - Only `tests/ReleaseMgmt.Infrastructure.Tests/TenantScopeTests.cs:148-154` exercises strict mode (a unit test of the factory); no `WebApplicationFactory` test sets the key (`grep RequireTenantContext tests/` → that file only).
- Scenario: the first deployment of the regional stack crashes at start (`Program.cs:299`); if that line is fixed, every cookie-authenticated request then throws in `SessionValidator`/`WorkspaceResolution` (500), sign-out cannot record its revocation, and host OIDC sign-in fails.
- Fix: wrap these lookups in `TenantScope.HostWide()` (they are deliberately cross-tenant account lookups), and add one Api test class that boots the host with `Tenancy:RequireTenantContext=true` and walks sign-in, a request, sign-out, SSO, SCIM, an API token and an ingest key.
- Effort: S-M
- Schema change: no   - Needs human decision: no
- Status vs prior reviews: new (Q-199e describes strict mode but not that the host pipeline was never run in it)

### IDSEC-05: The regional stack gives the key ring and the secret files no persistent or shared home, and leaves out the settings the host refuses to start without
- Severity: Medium
- Evidence: `infra/modules/region/main.tf:469-501`: the task definition has six environment variables, no `volume`/`mountPoints`, no `secrets` block; `:545-550` runs `api_desired_count` (default 2, `variables.tf:44-47`) tasks plus one of the other colour. Not set anywhere in the module: `DataProtection__KeysDirectory`, `DataProtection__Certificate__*` (required outside Development by `Api/Auth/KeyRingEncryption.cs:57-63`), `AllowedHosts` (required by `AllowedHostsGuard`), `Proxy__KnownNetworks`, `Sso__PublicBaseUrl`, `Db__Provider`/connection string. `Secrets__Kms__Provider=Aws` (`:488`) but no `IAwsKmsClient` is registered in the product (design doc: "no cloud SDK … a real client is a human item"), so `KmsProviderCheck` stops the start. `random_password.db_master` (`:156-177`) lives in Terraform state and is never written to `aws_secretsmanager_secret.app` (no `aws_secretsmanager_secret_version`); `manage_master_user_password` is not used.
- Scenario: if the missing settings are added by hand, each Fargate task still has its own ephemeral key ring and `secrets/` directory: a session cookie issued by task 1 is rejected by task 2, a connector/OIDC secret saved through task 1 does not exist on task 2, and every deploy or task restart discards all sessions, all Data-Protection-protected secrets and (with the Local KMS provider) every tenant KEK, i.e. an unplanned crypto-shred of every tenant.
- Fix: decide where the ring and secret files live in the cloud (EFS mount encrypted with the region key and `DataProtection:Certificate` from Secrets Manager; or `PersistKeysToAWSSystemsManager`/S3 + `ProtectKeysWithAwsKms`, and secrets as envelopes in S3/DB), wire the container `secrets` from Secrets Manager, set `AllowedHosts`, `Proxy:KnownNetworks` (the VPC CIDR of the ALB subnets) and `Sso:PublicBaseUrl`, use `manage_master_user_password = true`, and teach `tools/infra_audit.py` to fail when the task definition lacks them.
- Effort: L
- Schema change: no   - Needs human decision: yes
- Status vs prior reviews: previously noted in docs/reviews/REOS-204-finish.md F8 ("volume mounts", open, awaiting decision) still open; the key-ring/secret-file consequences, the missing start-up settings and the DB master password in state are new

### IDSEC-06: Session sign-out, pending SSO state and rate limits are per process, but the stack runs several instances
- Severity: Medium
- Evidence: `Api/Auth/SessionLifetime.cs:35-37,110-130`: `_signedOut` is in memory, loaded from `SessionRevocations` once per process (`_loaded`), never refreshed; `Api/Sso/SsoSignInEndpoints.cs:29-50` `SsoPendingStore` in memory; `Api/Auth/IngestKeyAuthentication.cs:32-35` `IngestLimiter` in memory; `Infra/Secrets/SecretOptions.cs:18` DEK cache 300 s per process (`TenantKeyService.ShredAsync` calls `Forget` locally only). `infra/…/variables.tf:44-47` `api_desired_count = 2`; REOS-201 added a Redis backplane for SignalR only.
- Scenario: a person signs out on a shared machine (or an admin expects sign-out to kill a stolen cookie); the request lands on task 1, which remembers the session id. A copy of the cookie replayed against task 2 is accepted until the 60-minute idle / 12-hour absolute limit, because task 2 loaded the revocation table at its own start and never looks again. Likewise a tenant SSO sign-in started on task 1 and returning to task 2 fails (`state` unknown), every limiter allows N× its budget, and a shredded tenant's data key stays usable for up to 5 minutes on the other tasks.
- Fix: check `SessionRevocations` with a short TTL cache (the pattern `SessionValidator` already uses, `Auth:SessionRecheckSeconds`) or publish revocations/evictions on the existing realtime backplane; move `SsoPendingStore` to a table (the row is tiny, single-use, 10 minutes) or to a protected, time-limited state cookie; publish `Forget(tenant)` on the backplane.
- Effort: M
- Schema change: yes if pending SSO state moves to a table (no for the sign-out fix)   - Needs human decision: no
- Status vs prior reviews: previously noted in docs/QUESTIONS.md Q-SEC-B5 / Q-200g as a single-instance assumption (D3); regression now that infra/ and REOS-201 run more than one instance

### IDSEC-07: The SAML login-CSRF binding is skipped whenever the app does not see the request as https
- Severity: Medium
- Evidence: `Api/Sso/SsoSignInEndpoints.cs:116` the binding cookie is `SameSite=None; Secure` only `if http.Request.IsHttps`, else `Lax` (never sent on the IdP's cross-site POST); `:160` `if ((bound is null && http.Request.IsHttps) || …) throw` → when `IsHttps` is false and no cookie arrives, the check is skipped. `IsHttps` depends on `X-Forwarded-Proto` from a trusted proxy (`Api/Auth/ProxyHeaders.cs:14-22`, loopback only by default); the regional stack terminates TLS at the ALB and sets no `Proxy:KnownNetworks` (IDSEC-05). The OIDC path (`:104-106`) and the session cookie (`Program.cs:249`) both key off `Auth:Cookie:RequireHttps` instead and do not have this hole.
- Scenario: production behind a TLS proxy whose address is not in `Proxy:KnownProxies/KnownNetworks`. An attacker of the same tenant starts a sign-in, captures their own `SAMLResponse` + `RelayState` before the browser posts them, and auto-posts both from a page the victim opens: the victim's browser is signed in as the attacker (login CSRF), and whatever the victim then records lands in the attacker's account.
- Fix: decide "secure" once (`Request.IsHttps || Auth:Cookie:RequireHttps`, default true outside Development) and use it for both the cookie attributes and the "cookie required" rule; outside Development refuse the ACS post when the binding cookie is missing. Also fail start-up (or raise a SyncAlert) when `Sso:PublicBaseUrl` is https but requests arrive as http.
- Effort: S
- Schema change: no   - Needs human decision: no
- Status vs prior reviews: new (Q-200g documents "checked only when present over plain http" for development and tests, not the proxy case)

### IDSEC-08: Per-address failure budgets collapse onto the load balancer's address: 30 bad tokens a minute lock every client out
- Severity: Medium
- Evidence: `Api/PublicApi/PublicApiGateway.cs:71,76-81,87` and `Api/Auth/IngestKeyAuthentication.cs:119-131` key the failure budget on `Connection.RemoteIpAddress`; `IngestLimiter.MayTry` (`IngestKeyAuthentication.cs:94`) refuses **every** request from that address, valid token or not, once `Ingest:FailedKeysPerMinute` (30) is reached. Behind a proxy that is not in `Proxy:KnownNetworks` (the regional stack, IDSEC-05; also any reverse proxy on another host that the operator forgot to list, runbook section 2) `RemoteIpAddress` is the proxy's.
- Scenario: an unauthenticated client sends 30 requests a minute with `Authorization: Bearer rt_xxxxxxxxxxxxxxxxxxxx` to `/api/public/v1/anything` (and `rk_…` to `/api/v1/ingest/…`). Every CI pipeline, deployment tool and integration of every tenant behind that proxy now gets 429 "Too many refused tokens from this address" for as long as the attacker keeps going.
- Fix: do not let failures from an address block requests that present a *valid* credential (look the token up first, charge the failure budget only for the audit/logging and for the lookups of unknown tokens, as REOS-67 did for ICS feeds); additionally refuse to start outside Development when the request's peer is private and no proxy is configured, or log a loud warning on the first forwarded header that is ignored.
- Effort: S
- Schema change: no   - Needs human decision: no
- Status vs prior reviews: new (same class as SEC-D10, which was fixed for the calendar feed only)

### IDSEC-09: Email addresses are one global namespace: a tenant can probe other tenants' users and squat addresses it does not own
- Severity: Medium
- Evidence: `db/schema.sql:41` `Users.Email … UNIQUE COLLATE NOCASE` (host-wide). `Infra/Sso/ScimService.cs:197` answers 409 `"That email address is already in use"` only when the address belongs to **another tenant**; the two other outcomes are distinguishable (`:196` 409 "already been provisioned", `:200-205` 201). `:288` same on change. `Infra/Sso/SsoIdentityResolver.cs:43-44,54-55` → `identity-conflict`. `ScimService.cs:202` creates the `Users` row (inactive) for any address; there is no proof of domain ownership anywhere (no domain table, no verification step), and `ScimService` takes no `IPlanLimits`, so no seat limit applies to inactive rows.
- Scenario: (a) Enumeration: a tenant admin's SCIM token `POST /scim/v2/Users {"userName":"cfo@victim.com"}`: 409 "already in use" means that person is a ReleaseOS user of some other customer; 201 means not (then `DELETE`). (b) Squatting: the same token provisions `*@victim.com` addresses as inactive users of the attacker's tenant. When victim.com later becomes a customer (or adds those people), their SCIM create fails "uniqueness", their SSO sign-in ends on `identity-conflict`, and an admin "add member" hits the unique index; only the operator can untangle it.
- Fix: make the address unique per tenant (`UNIQUE (TenantId, Email)`), which the tenant-scoped lookups already assume, and key the host-wide paths (dev sign-in, host OIDC, `IsEnforcedForEmailAsync`) on tenant + email; or keep it global and add verified email domains per tenant, refusing SCIM/SSO/member creation outside them. Return one indistinguishable 409 either way.
- Effort: M-L
- Schema change: yes   - Needs human decision: yes
- Status vs prior reviews: new (Q-199c records that accounts are host-wide; the cross-tenant consequences are not recorded)

### IDSEC-10: An issuer / entityID can be reserved by any tenant, and a shared issuer serves one tenant only
- Severity: Medium
- Evidence: `db/schema.sql:5234` `UX_TenantIdp_Issuer ON TenantIdentityProviders(Issuer)` (all statuses, host-wide); `Infra/Sso/TenantSsoService.cs:97-98,138` refuse with "That issuer is already used by another organisation's connection" for a row in **any** status, including `Draft`; no proof of control is needed to save a Draft (`:100-106`). `db/schema.sql:52` `UX_Users_IdpIdentity(IdpIssuer, IdpSubject)` is host-wide too.
- Scenario: a tenant admin saves a Draft connection with `https://victim.okta.com` (or the victim's Entra `https://login.microsoftonline.com/<tenant-id>/v2.0`, or a SAML entityID): the victim organisation can never configure its own single sign-on, and the message confirms to anyone who tries an issuer whether a customer already uses it. Identity providers with one issuer for all customers (`https://accounts.google.com`, some SAML IdPs with a fixed entityID) can be used by exactly one tenant on the host.
- Fix: make the uniqueness (issuer, client id) for OIDC and tenant-scoped for SAML; the security property needed ("an assertion is only ever checked against the connection of the tenant in the address") already holds through `SsoSignInEndpoints.Resolve` and the audience check. Scope `UX_Users_IdpIdentity` and `trg_Sso_Identity_Tenant*` by tenant accordingly. At minimum enforce uniqueness only for Active connections and return a neutral message.
- Effort: M
- Schema change: yes   - Needs human decision: yes
- Status vs prior reviews: new

### IDSEC-11: Anyone can exhaust the host-wide pending sign-in store and stop tenant SSO for everybody
- Severity: Medium
- Evidence: `Api/Sso/SsoSignInEndpoints.cs:33,36-42` one process-wide dictionary, `Max = 20_000`, `Put` throws "Too many sign-ins are waiting" when full; `:65-66,88-113` `GET /sso/{tenant}/login` is anonymous, needs no interaction with the IdP for SAML (and only a cached discovery for OIDC) and adds one entry per call; there is no per-address or per-tenant bound, and `Failed` (`:201-210`) raises no alert for `SsoFailure.State`. The WAF rule in `infra/modules/region/main.tf` (`rate-limit`, 2000 per 5 minutes per IP) allows 4000 per TTL per address, so six addresses suffice; a self-hosted install has no WAF.
- Scenario: a script requests `/sso/acme/login` about 34 times a second. After ten minutes at most, and for as long as it runs, every tenant's SSO sign-in is refused; tenants that enforce SSO have no other way in.
- Fix: cap per tenant and per client address (and evict oldest instead of refusing), or make the state stateless: a Data-Protection-protected, time-limited cookie carrying nonce, verifier, request id and return path (the pattern `JiraWritebackEndpoints.cs:59` already uses), which also resolves the multi-instance problem in IDSEC-06. Raise a SyncAlert when the cap is hit.
- Effort: S-M
- Schema change: no   - Needs human decision: no
- Status vs prior reviews: new

### IDSEC-12: Ingest keys keep writing for a suspended tenant
- Severity: Low
- Evidence: `Infra/Services/IngestKeyService.cs:85-88` checks `RevokedAt == null && w.ArchivedAt == null` only; `Api/Auth/WorkspaceResolution.cs:43-44,61,67-72` applies the `TenantSuspended` 403 only to principals with a `uid` claim, which an ingest-key principal does not have (`Api/Auth/IngestKeyAuthentication.cs:139`). Compare `Infra/Sso/ScimService.cs:54` (SCIM tokens are refused for a suspended tenant) and API tokens, which pass through `WorkspaceResolution` as their owner.
- Scenario: a tenant is suspended (non-payment, offboarding in progress, abuse); its CI keeps posting deployments and events to `/api/v1/ingest/*`, growing data the operator believes frozen.
- Fix: join `Tenants` in `IngestKeyService.AuthenticateAsync` and refuse when `Status != 'Active'` (same 401); do the same in `IcsTokenService` and the anonymous signed receivers if suspension is meant to stop them too.
- Effort: S
- Schema change: no   - Needs human decision: yes (what suspension should stop)
- Status vs prior reviews: new

### IDSEC-13: "A removed person stays removed" does not hold for three paths
- Severity: Low
- Evidence:
  - `Infra/Sso/ScimRoleSync.cs:31-34`: `IsActive` is recomputed as `ScimUsers.Active && role != null` on every user, group or mapping change, so an account an administrator deactivated in the app (`PATCH /users/{id}`) is switched back on by the next unrelated SCIM group change.
  - `Infra/Sso/SsoIdentityResolver.cs:58-59,87`: a deactivated account that has a `ScimUsers` row with `Active=true` is reactivated at sign-in.
  - `Api/Auth/UserProvisioner.cs:40`: the host's shared OIDC sign-in reactivates any account (decided, Q-053c); `Api/Auth/IdpIdentityBinder.cs:44-58` lets it adopt and reactivate an **unbound** SCIM-deprovisioned account when the tenant does not enforce SSO.
  - `docs/SSO_SCIM.md:56` and the resolver's own summary (`SsoIdentityResolver.cs:19`) say sign-in "never reactivates".
- Scenario: an admin deactivates a person pending an investigation; the IdP still lists them as active, and the nightly group sync (or their next sign-in) silently restores access.
- Fix: keep a separate "deactivated by an administrator" fact (column or audit-derived) that only an administrator clears, and AND it into `RecomputeAsync` and the resolver; refuse host-OIDC adoption of an account that has a `ScimUsers` row. Correct the document.
- Effort: S-M
- Schema change: yes (one column) or no (derive from `ScimUsers` + a flag in an existing table)   - Needs human decision: yes
- Status vs prior reviews: host-OIDC reactivation previously noted in docs/security/scan-authz.md O-6 / Q-053c (decided); the SCIM paths are new

### IDSEC-14: Idempotency keys: a dropped connection leaves the key "in progress" for 24 hours; storage per token is unbounded
- Severity: Low
- Evidence: `Api/PublicApi/PublicApiGateway.cs:45-51` the catch is skipped when `RequestAborted` is set, so `finish` (which calls `CompleteAsync`/`AbandonAsync`, `:198-203`) never runs; both also take `ctx.RequestAborted` as their token. `Infra/Services/IdempotencyService.cs:50` a row with `StatusCode NULL` is `InProgress` until `ExpiresAt` (24 h, `:21`); nothing ages an unfinished row sooner. `db/schema.sql:951` `ResponseBody` up to 4 MiB per row; no per-token row cap; token bucket 20/s (`Program.cs:186`). `PublicApiGateway.cs:212-216`: a body over 2 MiB + 1 throws from `EnableBuffering`'s limit and becomes a 500, not the intended 413. `:156-161` a replay is answered before any role check, from a response stored when the owner still had the role.
- Scenario: a client's connection drops mid-request (the case the key exists for); its retry with the same key gets `409 IdempotencyInProgress` for a day, whether or not the first write committed, so the integrator retries with a new key and may write twice. Separately, one token can store ~1.7 million rows a day, each up to 4 MiB.
- Fix: finish with `CancellationToken.None`; treat an unfinished row older than a short lease (e.g. 2 minutes) as abandoned; cap live keys per token; catch the buffering `IOException` as 413; on replay re-run the scope **and** membership check (already done) and document that the stored answer is returned as recorded.
- Effort: S
- Schema change: no   - Needs human decision: no
- Status vs prior reviews: new

### IDSEC-15: SAML adopts an existing unbound account on the IdP's word for the email, and group sources are wider than the configured claim
- Severity: Low
- Evidence: `Infra/Sso/SamlResponseValidator.cs:110,113` email = first of several attribute names or the NameID, `EmailVerified: true` always; `Infra/Sso/SsoIdentityResolver.cs:45-51,83` adoption by email keeps the account's memberships in other workspaces. `SamlResponseValidator.cs:112` always also reads the Entra groups attribute, and `Infra/Sso/OidcTenantFlow.cs:184` always also reads the `roles` claim, in addition to the configured `GroupClaim`.
- Scenario: at an IdP where a person can edit the attribute released as `mail`/`email` (self-service profile, B2B guests, the "nOAuth" pattern), a member of the tenant's directory sets it to the address of a pre-created, not yet bound account (e.g. an administrator added "ahead of first sign-in") and signs in as it.
- Fix: for SAML require the NameID itself (persistent or emailAddress format) to equal the account's address, or an explicit verified attribute, before adoption; otherwise create nothing and answer `email-unverified`. Read groups only from the configured claim (make `roles`/Entra groups opt-in values of `GroupClaim`).
- Effort: S
- Schema change: no   - Needs human decision: yes
- Status vs prior reviews: previously noted in docs/QUESTIONS.md Q-200d ("say if SAML should also require an explicit verified attribute") still open; the extra group sources are new

### IDSEC-16: Machine credentials have no lifetime policy, and SCIM has no failed-attempt brake
- Severity: Low
- Evidence: `Infra/Services/ApiTokenService.cs:79-93` and `Infra/Sso/TenantSsoService.cs:360-368`: `ExpiresAt` optional, no maximum; `Infra/Services/IngestKeyService.cs:57-58`: ingest keys have no expiry column at all (`db/schema.sql:905-915`). `Api/Sso/ScimEndpoints.cs:117-134`: every malformed/unknown bearer is a database lookup (for well-formed tokens) and a Warning log line with no per-address budget, unlike the public API and ingest paths. Ingest keys are workspace credentials not tied to a person, so SCIM deprovisioning of the person who created one does not affect it (by design; worth stating on the screen).
- Scenario: a token pasted into a CI system in 2026 still works in 2029; a scanner hammers `/scim/v2/Users` and fills the log.
- Fix: a host setting for a default and a maximum lifetime (`PublicApi:MaxTokenDays`, `Scim:MaxTokenDays`), an "unused for N days" badge from `LastUsedAt` (already stored), expiry for ingest keys, and reuse `IngestLimiter.MayTry/NoteFailure` in the SCIM filter (after fixing IDSEC-08).
- Effort: S-M
- Schema change: yes for ingest-key expiry only   - Needs human decision: yes
- Status vs prior reviews: new (Q-SEC-B6 covers calendar links only)

### IDSEC-17: Tenant names can be enumerated anonymously, and `/sso/{tenant}/login` redirects wherever that tenant says
- Severity: Low
- Evidence: `Api/Sso/SsoSignInEndpoints.cs:172-178` `GET /sso/{tenant}/saml/metadata` answers 404 for an unknown slug and 200 for every existing tenant (any status, with or without a connection); `:117-119` the SAML redirect target is the tenant-configured `SsoUrl` (any public https URL, `TenantSsoService.cs:88-90`).
- Scenario: a competitor walks a word list to learn the customer list; a tenant admin on a shared host uses `https://<product host>/sso/<their slug>/login` as a trusted-looking link that lands on a page they control.
- Fix: serve metadata only for a tenant with a SAML connection (else the same 404), and consider an interstitial ("You are leaving for <host> to sign in") for hosts not seen before; both are inherent to SP-initiated SSO to a degree.
- Effort: S
- Schema change: no   - Needs human decision: no
- Status vs prior reviews: new

### IDSEC-18: `SecretAccessLog` gains a row for every credential read and can never be pruned
- Severity: Low
- Evidence: `Infra/Sync/DataProtectionCredentialStore.cs:74` (`logRead: !tolerant`), `Infra/Slack/SlackCredentials.cs:50`, `Infra/GitHub/GitHubAppCredentials.cs:55`, `Infra/Ai/DataProtectionAiKeyStore.cs:31` → `Infra/Secrets/SecretEnvelope.cs:67`; triggers `trg_Secrets_AccessLogNoUpdate/NoDelete` (`docs/TENANT_SECRETS_DESIGN.md`) forbid deletion; no retention job references the table.
- Scenario: connector polling and every AI call read a credential; the table grows without bound (per tenant, per poll) and the offboarding purge must work around the no-delete trigger.
- Fix: log reads at most once per secret per interval (as `LastUsedAt` does for tokens), or cache the opened credential for the DEK cache TTL; define retention (`Retention:AuditYears`) and a system path that may prune.
- Effort: S
- Schema change: no (unless a pruning exception is added to the trigger)   - Needs human decision: yes (retention)
- Status vs prior reviews: new

### IDSEC-19: Repository hygiene around secrets: `.gitignore` does not cover the files the docs tell operators to create
- Severity: Low
- Evidence: `.gitignore` (17 lines) has no entry for `infra/**/backend.hcl` (the docs say "copy `backend.hcl.example` to `backend.hcl` and fill in"), `*.tfstate*`, `.terraform/`, `*.tfvars`, `*.pfx`/`*.p12`/`*.pem`/`*.key` (the key-ring certificate, runbook section 4), `.env*`, or a `keys/`/`secrets/` directory outside `data/`. `.dockerignore` does exclude them.
- Scenario: an operator following the runbook from a checkout commits a state file (which holds `random_password.db_master`, IDSEC-05) or the key-ring PKCS#12.
- Fix: add those patterns; add a CI step that fails on tracked files matching them.
- Effort: S
- Schema change: no   - Needs human decision: no
- Status vs prior reviews: new

### IDSEC-20: Secret scan of the tracked tree and of the available history: nothing real found (history is shallow)
- Severity: Info
- Evidence: patterns searched over `git ls-files` content and over `git log --all -p`: PEM private keys, `AKIA…/ASIA…`, `ghp_/gho_/ghs_/github_pat_`, `xox[baprs]-`, `sk-ant-`, `sk-…`, `AIza…`, JWTs, `hooks.slack.com/services/`, SendGrid `SG.`, `whsec_`, Stripe live keys, Azure `AccountKey=`, URLs with user-info, `password|client_secret|api_key|token = "<24+ chars>"`, long base64 DER blobs; `strings` over the one tracked database (`tests/reference/fixtures/seed.db`).
  - 33 tree hits, all test canaries or placeholders, e.g. `tests/ReleaseMgmt.Api.Tests/RuntimeSettingsApiTests.cs:20` (`sk-ant…`, a labelled dummy), `tests/ReleaseMgmt.Domain.Tests/AiRedactorTests.cs:9-14` (redactor samples: `sk-ant…`, `ghp_ab…`, `xoxb-1…`, `AKIAAB…`, `eyJhbG…`), `tests/e2e/specs/github.spec.ts:13` (PEM header around the text "fake-key-for-the-spec-only"), `src/ReleaseMgmt.Web/src/github/GitHubApp.tsx:129` (a placeholder attribute), `docs/WEBHOOKS.md` and `docs/samples/webhooks/*` (`whsec_…` documented test vector).
  - CI workflows use `postgresql://postgres:postgres@localhost` for a service container only (`.github/workflows/*postgres*.yml`).
  - `appsettings.json` / `appsettings.Development.json` / `launchSettings.json` / `infra/**`: no credential; `db/schema.sql`: every credential-like column is a hash, a prefix, a version or a Data Protection payload (see "Checked and fine").
- Scenario: n/a
- Fix: none. Limitation: the clone is shallow (`git rev-parse --is-shallow-repository` = true, 182 commits), so commits older than the graft were not searched; the 2026-09-30 scan ran gitleaks on the full history then. Re-run gitleaks on a full clone in CI.
- Effort: S
- Schema change: no   - Needs human decision: no
- Status vs prior reviews: consistent with docs/SECURITY_SCAN.md section 1 (clean)

---

## Checked and fine

- OIDC (tenant): `state` 256-bit, single use, 10-minute TTL, bound to tenant + connection + browser cookie compared in constant time (`SsoSignInEndpoints.cs:130-138`); nonce compared in constant time (`OidcTenantFlow.cs:172-173`); PKCE S256, verifier only to the token endpoint (`:130-146`); `iss` exact, discovery must report the same issuer (`:93`), every endpoint https without user-info (`:79,95`); audience = client id plus `azp` when several (`:175,190`); algorithms pinned to RS/PS/ES (`:72,193`), `RequireSignedTokens`; lifetime with the connection's skew (0-300 s) on the injected clock (`:194`); key refetch once on an unknown key; IdP `error` only honoured after the state check.
- SAML: DTD prohibited, no resolver, 1 MB cap; exactly one Assertion as a direct child; unique `ID/Id/id`; signatures only as direct children of Response/Assertion, single reference to the parent's own ID, enveloped + exc-c14n only, RSA-SHA256+ and SHA-256+ digests, verification against stored certificates only (KeyInfo ignored); Issuer, Recipient, InResponseTo (mandatory at SubjectConfirmationData), audience, NotBefore/NotOnOrAfter, transient NameID refused; replay last, per tenant, primary-key backed. `InnerText` is used for NameID, so the comment-truncation trick does not apply. IdP-initiated responses are refused (single-use RelayState).
- Can tenant A's IdP assert a user of tenant B? No: the tenant comes from the address, the pending entry pins tenant and provider, the account lookup is `TenantId == tenant && issuer && subject`, an address of another tenant is refused, and `trg_Sso_Identity_Tenant*` backs it in the database.
- JIT role escalation by claims: roles only through `TenantGroupRoleMappings` (tenant SSO) or `Auth:RoleMap` (host OIDC; IdP role claims stripped, `RoleMapper.cs:28-38`); no default role unless `Auth:DefaultRole=Viewer`.
- `returnUrl`: `SafeReturn` (`SsoSignInEndpoints.cs:74-75`) admits only a local path (no `//`, no backslash, no control characters, ≤ 500); host OIDC uses a fixed `/`. Failure redirects carry fixed reason codes only.
- Host header: `SsoAddresses.BaseUrl` falls back to the request host, which `AllowedHostsGuard` pins outside Development.
- Session cookie: `__Host-` + Secure outside Development, HttpOnly, Lax, 60 min idle / 12 h absolute, purpose includes the environment name (SEC-B3/B4/B11 still in place); dev sign-in exists only in Development, loopback peer and loopback Host, and honours `EnforceSso`.
- SCIM: bearer only (`AllowAnonymous` + filter; cookie/API token/ingest key open nothing); token = `scim_` + 256 random bits, SHA-256 stored, looked up by hash (no comparison to time), revoked/expired/suspended refused with one 401 body; tenant entered from the token; ids of another tenant answer 404; filter is a single anchored regex with a timeout feeding parameterised LINQ (no injection); `count` clamped to 200; body bounded by the global 1 MiB limit; SCIM cannot name a role, only groups that the admin's table maps.
- Deprovisioning: `Users.IsActive=0` in the transaction, `SessionEvictor` drops the cached check and closes hubs at once in-process, ≤ `Auth:SessionRecheckSeconds` elsewhere; API tokens re-read owner activity, membership and role on **every** request (`ApiTokenService.cs:157-161`), so a deactivated or role-reduced owner takes effect immediately; ICS feeds check activity.
- API tokens: 256 random bits, SHA-256 only, prefix = 8 characters (`rt_` + ~30 bits, not enough to use); create/rotate/revoke Admin-only, the token acts as its creator/rotator with their current role, narrowed by scopes; revoke immediate; `LastUsedAt` throttled to once a minute; denied uses audited with a per-token budget; the catalogue exposes no token, SSO, secret or admin operation; cookies and `X-Workspace` are stripped before forwarding. Unsalted SHA-256 is appropriate for 256-bit random secrets.
- Idempotency isolation: unique `(ApiTokenId, KeyValue)`, lookups by token id inside the token's workspace scope, fingerprint = method + path + sorted query + body; one tenant cannot hit or read another's key; only 2xx results are stored; no public POST returns a secret, so `ResponseBody` holds none.
- Per-tenant envelope (where used): AES-256-GCM, AAD `tenant|secretName`, header tenant check, ambient-tenant check, key lookup behind the tenant filter; Local KMS purpose `ReleaseMgmt.TenantKek.v1:{tenant}:{version}`; DEK zeroed after rewrap; KMS called outside transactions; `ToString()` of key/secret records masked.
- Key ring: `SetApplicationName("ReleaseMgmt")`, persisted to `DataProtection:KeysDirectory` (default `keys/` beside the database), 0700/0600 on Unix, encrypted at rest with a certificate (or DPAPI) outside Development or start is refused unless `AllowUnprotectedKeys`; a certificate password in an appsettings file is refused (`KeyRingEncryption.cs:74-75`). Key loss: sessions end and every stored credential must be re-entered (messages say so); documented in the DR drill.
- No endpoint returns a stored secret: OIDC client secret is write-only (`SecretSet`), SCIM/API/ingest/webhook secrets are returned once at creation/rotation; 409 bodies and audit rows carry names and prefixes only; the offboarding export excludes `ApiTokens`, `IngestKeys`, `IcsTokens`, `ScimTokens`, `TenantKeys`, `IdempotencyKeys`, `SessionRevocations` (`Infra/Offboarding/TenantDataMap.cs:41-46`).
- `db/schema.sql` credential-like columns: `IcsTokens.TokenSha256` (:717), `IngestKeys.KeyPrefix/KeySha256` (:909-910), `ApiTokens.TokenPrefix/TokenSha256` (:926-927), `ScimTokens` (:2049-2050), `WebhookDestinations.ProtectedUrl/UrlHmac` (:595-596, Data Protection payload + keyed hash), `WebhookSubscriptions.ProtectedUrl/SecretVersion` (:1166-1172), `TenantIdentityProviders.SecretSetAt` (:2004, a timestamp), `TenantKeys.WrappedDataKey` (wrapped), `TenantIdpCertificates.CertificatePem` (public; a pasted private key is refused, `SsoSupport.cs:154`), `*CredentialVersion/CredentialsSetAt` (counters/timestamps). No plaintext secret column found.
- Logging: no `ILogger` call logs a token, Authorization header, cookie or request body (grep over all `Log*(` calls); SSO failures log the failure code and exception type, the browser gets a code; token endpoint bodies are never logged; `IcsTokenRedactor` and `LogSanitizer` run as enrichers on every event; `SecurityEvents` logs ids, roles, method and path (no query string). SyncAlert texts built from exceptions use the app's own `ConnectorException`/`SsoException` messages or `ex.GetType().Name`.

## Done well

- The SAML validator is small, ordered, commented check by check, has a negative test per check, and puts replay last so forged responses cannot fill the cache.
- One network seam for sign-in protocols (`ISsoHttp`) through the SSRF-guarded client: no redirects, bounded time and size.
- Tokens of every kind follow one pattern: random 256 bits, shown once, hash only, prefix for recognition, audit rows without material, `LooksLike…` shape check before any hashing or lookup.
- API tokens are re-evaluated against the owner's live activity, membership and role on every request instead of caching a grant.
- Secret stores write atomically (temp + move), read back through the real open path before replacing a legacy file, and the canary scan test greps the database bytes, audit rows, access log and logs.
- Refusals never leak detail to the browser (fixed reason codes, RFC 9457 problems with 5xx text replaced), and failures raise SyncAlerts rather than vanishing.
- Fail-fast start-up guards (key ring unprotected, `AllowedHosts` wildcard, KMS provider without a client, residency) turn misconfiguration into a refused start instead of a weak runtime.

## Unverified / needs runtime check

- IDSEC-04 was established by reading only (no `dotnet`): confirm by starting the host with `Tenancy__RequireTenantContext=true`.
- IDSEC-07/08: the exact `RemoteIpAddress`/`IsHttps` seen behind the ALB depends on the deployed `Proxy:*` values, which the module does not set; confirm on a real stack.
- The WAF's `AWSManagedRulesCommonRuleSet` (`infra/modules/region/main.tf`, rule `aws-common`) includes a body-size rule (8 KB by default) that would likely block SAML `POST /sso/{tenant}/saml/acs`, SCIM group replaces and file uploads; not testable offline.
- ALB access logs (bucket `alb_logs`, SSE-S3) record full request lines; ICS feed tokens are a path segment and the OIDC `code`/`state` and email unsubscribe tokens are in query strings, so they would be stored there. Whether that is acceptable is a retention/handling decision; nothing in the app can redact it.
- `SignedXml` behaviour (ID resolution, transform allow-list) and `JsonWebTokenHandler` defaults (`ShowPII` off, so exception text does not contain token content) are relied on as documented for .NET 10; no live IdP has ever been used (docs/SSO_IDP_CHECKLIST.md is still blank).
- Whether `HttpRequestException` texts that reach `SyncAlerts` from the webhook sender can include a Slack/Teams webhook path was judged from .NET's message formats (host and port only), not observed.
- Git history older than the shallow graft (182 commits available) was not searched.
- `dotnet build` is reported in docs/reviews/REOS-204-finish.md section 6 to raise NU1903 for `Microsoft.Bcl.Cryptography` 10.0.2 (a high-severity advisory in a crypto package this area depends on for X.509 loading); not checked here, belongs to the supply-chain review.
