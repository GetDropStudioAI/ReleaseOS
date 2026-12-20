<!-- Appendix to docs/reviews/FABLE-REVIEW-2026-12.md. Area reviewer's full notes, verbatim apart from path clean-up. Severities here are the area reviewer's first rating; the canonical rating is the table in the main document. -->

# AUTHZ review: authentication, authorisation and isolation across the HTTP surface of src/ReleaseMgmt.Api

Method: static read of the code path for every finding (entry point -> middleware -> endpoint -> service -> store). `dotnet` is not installed, so nothing was executed against a running host; where a conclusion rests on framework behaviour I could not run, it is in "Unverified". Nothing in the repository was changed.

Inputs read: `Program.cs`, `Auth/*`, `Sso/*`, `PublicApi/*`, `Realtime/*`, every file under `Endpoints/`, `RequestBodyLimit.cs`, `AllowedHostsGuard.cs`, `ReleaseDbContext.cs`, `TenantScope.cs`, `WorkspaceScope.cs`, the services named in each finding, `tests/ReleaseMgmt.Api.Tests/EndpointRoleMatrixTests.cs`, `docs/SECURITY_REVIEW.md`, `docs/SECURITY_SCAN.md`, `docs/security/scan-authz.md`, `scan-authn.md`, `docs/TENANCY.md`, `docs/QUESTIONS.md` (Q-199, Q-200, Q-212), `infra/modules/region/*`, `infra/stack-config/*.json`.

Appendix (594 endpoints, scripted): `docs/reviews/FABLE-REVIEW-2026-12-appendix-endpoints.md`. Flag counts there: 42 anonymous, 7 with no policy (4 gate actions decided in the handler, 3 dev-only), 27 writes open to any role (handler or service decides by ownership), 84 modifying writes with no If-Match, 51 tenant-level routes gated by a workspace role, 11 routes that write a host-wide store.

How isolation works (for the reader of the findings):
- Tenant: never from the request. `WorkspaceResolution` (Auth/WorkspaceResolution.cs:44-111) reads `Users.TenantId` for the cookie's `uid`, admits only that tenant's workspaces, replaces the role claims with the role of the membership in the chosen workspace, and runs the rest of the request inside `TenantScope.Enter(tenant)` + `WorkspaceScope.Enter(workspace)`.
- Workspace: `/api/v1/w/{slug}/…`, `X-Workspace`, `?workspace=` (hub only) or the `reos.workspace` cookie, each checked against membership; a foreign or unknown one is 404.
- Data: `ReleaseDbContext` captures both scopes at construction; 138 of 143 entities have a global query filter (the 5 without: `AiAllowancePeriods`, `AiCreditPacks`, `AiUsageLedger`, `SessionRevocations`, `UserSessionState`; every query on them filters by workspace or user explicitly, checked). Writes are checked by `EnforceWorkspaceAsync` / `EnforceTenantAsync` and the `trg_Ws_*` / `trg_Tn_*` triggers.
- "Admin" is not a role. `Policies.Admin` = RTE or ReleaseManager **in the current workspace** (Auth/Policies.cs:24). There is no tenant-administrator or operator role; "operator" is `TenantScope.Current == "default"` plus the Admin policy.

---

### AUTHZ-01: Any tenant's workspace admin can replace the host's mail provider credential and obtain the host's email-events signing secret
- Severity: Critical (multi-tenant edition with email on); Medium on a single-tenant install
- Evidence:
  - src/ReleaseMgmt.Api/Endpoints/EmailEndpoints.cs:43-48 `MapPut("/email/credential" …).RequireAuthorization(Policies.Admin)`, `MapDelete("/email/credential" …)`, `MapPost("/email/events-secret:rotate" …)` returning `new { secret = r.Value, … }`
  - src/ReleaseMgmt.Infrastructure/Email/EmailAdmin.cs:84-106 `await credentials.SetAsync(IEmailCredentials.Provider, value, ct)` / `SetAsync(IEmailCredentials.Events, secret, ct)`: no tenant, no operator check
  - src/ReleaseMgmt.Infrastructure/Email/EmailCore.cs:129-139 `Path.Combine(options.CredentialsDirectory, name + ".secret")`: one `provider.secret` and one `events.secret` for the whole host (every other credential store is per workspace or per tenant: `SecretFileStore.Folder`, `SlackCredentials.PathFor`, `GitHubAppCredentials.PathFor`, `TenantSsoCredentials`)
  - src/ReleaseMgmt.Api/Endpoints/EmailEndpoints.cs:60-88 anonymous `POST /api/v1/email/events` verified only with that secret; src/ReleaseMgmt.Infrastructure/Email/EmailAdmin.cs:129-160 the event is applied host-wide (`WorkspaceScope.HostWide()`), "puts the address on the suppression list of every workspace that mailed it"
  - EmailAdmin.cs:108-114 the audit row is written with `WorkspaceId = null` inside the caller's tenant, so it is visible to nobody but a default-workspace auditor of the attacker's own tenant
- Scenario: a customer who is RTE or Release Manager of any workspace of any tenant (1) `PUT /api/v1/email/credential {"value":"<their own SendGrid API key>"}`: from then on every tenant's notifications, executive digests and scheduled-report attachments are submitted through the attacker's provider account, where they can read them (with the SMTP provider the result is an outage instead); (2) `DELETE /api/v1/email/credential`: mail stops for every tenant; (3) `POST /api/v1/email/events-secret:rotate`: the response body is the new host-wide secret, which breaks the real provider's event signing and lets the attacker post forged `bounce`/`complaint` events for any address, suppressing mail (approval requests, escalations) to chosen people in every tenant.
- Fix: make these three routes operator-only (the same `IsOperator` guard as `/tenants` and legal holds, but see AUTHZ-03 for what "operator" should mean), or move the credential and the events secret per tenant like the AI key. File the audit rows where the operator reads them. Add a `TenantIsolationTests` case: an admin of tenant B gets 403 on all three.
- Effort: S (operator-only) / M (per-tenant credentials)
- Schema change: no   - Needs human decision: yes (operator-only or per-tenant mail)
- Status vs prior reviews: new

### AUTHZ-02: Saving the AI key from a non-default tenant overwrites the default tenant's key; the PDF licence tier is host-wide and writable by any tenant's admin
- Severity: High
- Evidence:
  - src/ReleaseMgmt.Infrastructure/Settings/RuntimeSettingsService.cs:155-161 `using var _ = WorkspaceScope.HostWide(); … undo = await apply();`: the write runs with no tenant and no workspace
  - RuntimeSettingsService.cs:95-110 the `apply` of `SaveAiKeyAsync` calls `keys.GetKeyAsync(ct)` then `keys.SetKeyAsync(key, ct)` inside that scope
  - src/ReleaseMgmt.Infrastructure/Secrets/SecretSupport.cs:78-79 `if (TenantScope.Current is { } t) return t; if (WorkspaceScope.Current is not { } ws) return TenantIds.Default;`: with both scopes cleared the secret's tenant resolves to `default`
  - src/ReleaseMgmt.Infrastructure/Ai/DataProtectionAiKeyStore.cs:23-45 the path and envelope follow that resolved tenant
  - Reached from src/ReleaseMgmt.Api/Endpoints/AiEndpoints.cs:50-64 (`PUT`/`DELETE /ai/key`) and RuntimeSettingsEndpoints.cs:21-33 (`/runtime-settings/*`), all `Policies.Admin` only
  - RuntimeSettingsService.cs:63-79 `SetPdfLicenseAsync` writes the single host settings file (`RuntimeSettingsStore`); Q-212 in docs/QUESTIONS.md:1852 calls it "a host settings file"
- Scenario: an RTE of tenant B calls `PUT /api/v1/ai/key`. The key is written to the default tenant's `provider.key`, replacing the operator tenant's key: the default tenant's AI calls now run on (and are billed to, and visible in the usage console of) the attacker's provider account, or fail if the key is junk. Tenant B itself still shows "no key" (`HasKeyAsync` at RuntimeSettingsService.cs:56 runs in B's scope), so a tenant can never set its own key by this route. Separately any tenant admin can `PUT /runtime-settings/pdf-licence` and change the QuestPDF licence tier the whole host declares.
- Fix: resolve the tenant before entering `HostWide()` and pass it explicitly (or enter `SecretScope.ForTenant(tenant)` for the key write); make `pdf-licence` and `ai-provider` operator-only. Add a tenant-B test for `/ai/key` and `/runtime-settings/*`.
- Effort: S
- Schema change: no   - Needs human decision: no (the licence tier: yes, who may set it)
- Status vs prior reviews: new

### AUTHZ-03: Tenant-level and operator-level administration is gated only by a workspace role
- Severity: High
- Evidence:
  - src/ReleaseMgmt.Api/Auth/Policies.cs:24 `o.AddPolicy(Admin, p => p.RequireRole(Roles.RTE, Roles.ReleaseManager))`; the role claim is the membership role of the *current workspace* (WorkspaceResolution.cs:108, 121-134)
  - Tenant-wide actions behind that policy alone: SSO connection, certificates, group-to-role mappings, enforce, SCIM tokens (Endpoints/SsoAdminEndpoints.cs:40-62); tenant key rotate / rewrap / **shred** (Endpoints/TenantSecretsEndpoints.cs:28-49, shred has no If-Match); offboarding, tenant export download and the deletion request (Endpoints/OffboardingEndpoints.cs:29-48); plan, seats, add-ons, credit packs (Endpoints/BillingEndpoints.cs:29-42); the tenant's job queue requeue/discard (Endpoints/JobEndpoints.cs:18-26; `Jobs` is filtered by tenant only, ReleaseDbContext.cs:72)
  - Operator actions: `private static bool IsOperator => TenantScope.Current == TenantIds.Default;` (Endpoints/ProvisioningEndpoints.cs:18, OffboardingEndpoints.cs:25, Observability/ObservabilityEndpoints.cs:70): create tenants, list every tenant, place and release legal holds on any tenant, read every tenant's SLO report
  - Anyone with Admin in one workspace can also create further workspaces and becomes their admin (Infrastructure/Services/WorkspaceMembersService.cs:62-94)
  - docs/QUESTIONS.md Q-202s records "the most restrictive role the app has" as the reason; no decision records that a sandbox workspace's RTE should hold these powers
- Scenario: in a tenant with a production workspace and a sandbox workspace, a contractor made RTE of the sandbox only can: configure the tenant's single sign-on to an identity provider they control, map a group to ReleaseManager, activate it, then sign in as any colleague whose account is not yet bound to an IdP subject by asserting that colleague's email as verified (Infrastructure/Sso/SsoIdentityResolver.cs:39-51 binds by email); or crypto-shred every secret of the tenant; or file the tenant's deletion request and download its full export; or change the plan. In the default tenant the same person is "the operator" for every customer.
- Fix: introduce a tenant-administrator flag (and an operator flag for the default tenant) held on the account or a tenant-membership row, and require it on the routes above; keep the workspace Admin policy for workspace things. Until then, at minimum restrict these routes to admins of the tenant's sign-in/default workspace.
- Effort: L
- Schema change: yes   - Needs human decision: yes
- Status vs prior reviews: new (the role model itself is D14/D32; the tenant-level consequence is not recorded in any review)

### AUTHZ-04: A workspace admin can pull any account of the tenant into their workspace and deactivate or reactivate it for the whole tenant
- Severity: High
- Evidence:
  - src/ReleaseMgmt.Infrastructure/Services/UserCreationService.cs:45-54 an email that already has an account "is added as a member rather than refused" (`WorkspaceService.Join(db, existing, ws, role, Now)`), with no consent and no notice to the person
  - src/ReleaseMgmt.Infrastructure/Services/AdminService.cs:37-50 `Memberships.Members(db).SingleOrDefaultAsync(x => x.Id == userId)` then `if (isActive is bool a) u.IsActive = a;`: the only condition is membership of the caller's workspace; `IsActive` is the account, not the membership; no last-administrator guard (that guard exists only for role change and removal, WorkspaceMembersService.cs:179-190)
  - src/ReleaseMgmt.Api/Endpoints/AdminEndpoints.cs:22-27 `PATCH /users/{id}` is `Policies.Admin`; `GET /users` (line 21, any role) returns the `Users.Version` needed for If-Match
  - AdminService.cs:48 the audit row is `WorkspaceId = null`: it is read from the default workspace only, not by the workspaces the victim worked in
- Scenario: the RTE of workspace A posts `/workspace/members {email: rm@customer, role: Viewer}`, then `PATCH /users/{id} {isActive:false}`. The Release Manager's sessions end within ten seconds in every workspace, their API tokens and calendar feeds stop, and the last administrator of another workspace can be removed this way. The reverse also works: an account that another workspace's admin (or SCIM, when SSO is not enforced) deactivated can be re-added and set active again, which revives the API tokens it owns.
- Fix: deactivation and reactivation of an account belong to the tenant administrator (AUTHZ-03); a workspace admin removes the membership instead. Refuse `isActive` when the person has memberships outside the caller's workspace, apply the last-holder rule per workspace, and write the audit row to each affected workspace.
- Effort: M
- Schema change: no   - Needs human decision: yes
- Status vs prior reviews: partly noted in docs/security/scan-authz.md O-6 ("An RTE may deactivate any user", written before workspaces and tenants existed); the cross-workspace reach is new

### AUTHZ-05: Sign-out revocation is held per process, and the SaaS stack runs two or more
- Severity: Medium
- Evidence:
  - src/ReleaseMgmt.Api/Auth/SessionLifetime.cs:37, 109-128 `if (!_loaded) await LoadAsync(ct); return _signedOut.TryGetValue(sid, …)`: the table is read once per process; after that only this process's own sign-outs are known (line 89)
  - infra/modules/region/variables.tf:44-47 `api_desired_count` default 2; main.tf:550 the idle colour also runs 1 during blue/green
  - Same pattern, same consequence: `SsoPendingStore` (Sso/SsoSignInEndpoints.cs:29-50, noted in docs/QUESTIONS.md:2374), `IngestLimiter` buckets (docs/QUESTIONS.md:1413), `HubConnections.AbortSession` (local connections only)
- Scenario: a person signs out on a shared machine; the request lands on instance A. A copy of the cookie (the reason SEC-B5 exists) presented to instance B is accepted until the 12-hour absolute lifetime, and B's hub monitor never closes that session's sockets. Tenant SSO sign-ins fail whenever the callback lands on a different instance than the login.
- Fix: check `SessionRevocations` on a short TTL (as `SessionValidator` does for `IsActive`) or publish sign-outs on the existing Redis backplane; move the SSO pending state to a table or the cache.
- Effort: M
- Schema change: no (a table for pending SSO state would be one)   - Needs human decision: no
- Status vs prior reviews: previously noted as a single-instance assumption (docs/QUESTIONS.md:706, :2374), still open and now contradicted by infra/

### AUTHZ-06: An anonymous caller can block single sign-on for every tenant by filling the pending-sign-in store
- Severity: Medium
- Evidence: src/ReleaseMgmt.Api/Sso/SsoSignInEndpoints.cs:33-42 `private const int Max = 20_000; … if (_pending.Count >= Max) throw new SsoException(SsoFailure.State, "Too many sign-ins are waiting");`; lines 110-113 every anonymous `GET /sso/{tenant}/login` on a SAML connection adds an entry with no network call; one store for the whole host; `SsoFailure.State` raises no alert (lines 201-209)
- Scenario: about 34 requests a second to `/sso/<any tenant with SAML>/login` keep 20,000 unexpired entries in the store; every other tenant's sign-in then redirects back with a failure code, with only Warning log lines to show for it. There is no rate limit on the route.
- Fix: cap per tenant and per client address, evict oldest instead of refusing, raise a `SyncAlerts` row when the cap is hit; better, keep the state in a signed cookie so the server stores nothing before the response returns.
- Effort: S
- Schema change: no   - Needs human decision: no
- Status vs prior reviews: new

### AUTHZ-07: The per-address failure budget locks out valid API tokens and ingest keys; behind a proxy that is not listed, every caller shares one address
- Severity: Medium
- Evidence:
  - src/ReleaseMgmt.Api/PublicApi/PublicApiGateway.cs:71-81 `var address = http.Connection.RemoteIpAddress…; if (!limiter.MayTry(address)) { … 429 … }` runs before the token is looked at; Auth/IngestKeyAuthentication.cs:120 the same for ingest keys; IngestKeyAuthentication.cs:92 `b.Failures < FailureBudget` (default 30 a minute, shared bucket `a:<address>` for both APIs)
  - Auth/ProxyHeaders.cs:14-22 X-Forwarded-For is honoured only from loopback or `Proxy:KnownProxies` / `KnownNetworks`; neither key appears in infra/stack-config/us.json, eu.json or infra/modules/region/main.tf (nor does `AllowedHosts`, which `AllowedHostsGuard` requires outside Development)
- Scenario: with the load balancer not listed, the client address of every request is the balancer's. Thirty requests a minute with a made-up `Bearer rt_…` make `/api/public/v1` and `/api/v1/ingest/*` answer 429 to every tenant's valid tokens. Even with the proxy listed, a tool behind the same NAT as a customer's CI can do it to that customer.
- Fix: count failures per address but refuse only requests whose token is also unknown (authenticate first, then decide), and set `Proxy:KnownNetworks` and `AllowedHosts` in the stack configuration. Fail fast at start when Residency/strict mode is on and no proxy is configured.
- Effort: S
- Schema change: no   - Needs human decision: no
- Status vs prior reviews: previously noted in docs/SECURITY_SCAN.md (SEC-D10, the feed brake "behind an address-less proxy") still open; the lock-out of valid credentials is new

### AUTHZ-08: Strict tenant mode, which the SaaS infrastructure turns on, is not satisfied by the start-up and sign-in paths
- Severity: Medium
- Evidence:
  - infra/modules/region/main.tf:487 `{ name = "Tenancy__RequireTenantContext", value = "true" }`; infra/stack-config/us.json:48-50
  - src/ReleaseMgmt.Infrastructure/Persistence/ReleaseDbContext.cs:23-30 a context built with no tenant, no workspace and no host-wide declaration throws `TenantContextMissingException`
  - src/ReleaseMgmt.Api/Program.cs:297-299 the start-up scope creates a context before any `HostWide()` (the two `HostWide()` blocks are at 315 and 323)
  - Before `WorkspaceResolution` enters a scope: Auth/SessionLifetime.cs:119-124 (`LoadAsync`), Auth/RequestSecurity.cs:98-99 (`SessionValidator`), Auth/WorkspaceResolution.cs:60 (its own lookup), Realtime/HubConnections.cs:103 (`HubSessionMonitor`, a background service), Auth/UserProvisioner.cs:24, Sso/SsoSignInEndpoints.cs:82
  - The only test of strict mode is a unit test (tests/ReleaseMgmt.Infrastructure.Tests/TenantScopeTests.cs:148); no API test starts the host with the key on
- Scenario: read as written, a host started with the shipped stack configuration throws at Program.cs:299; once that is fixed, the first cookie-authenticated request throws in `OnValidatePrincipal`. The likely operational answer is to turn the key off, which removes the one backstop that makes a forgotten scope fail instead of reading across tenants.
- Fix: declare those lookups host-wide explicitly, and add one `WebApplicationFactory` run of the role-matrix and tenant-isolation suites with `Tenancy:RequireTenantContext=true`.
- Effort: M
- Schema change: no   - Needs human decision: no
- Status vs prior reviews: "strict mode on by default" is listed as not done in docs/QUESTIONS.md:2349; that the shipped infra enables it without the app passing in it is new. Not executed here (see Unverified).

### AUTHZ-09: On Postgres the application runs without row-level security; tenant isolation is the EF filters alone
- Severity: Medium
- Evidence: no `set_config('app.tenant_id'…)`, `app_tenant` or RLS statement anywhere under src/ (grep); src/ReleaseMgmt.Infrastructure/Persistence/DbRegistration.cs:16-20 registers only `PgGlobRewriter`; PgSchemaMigrator.cs:23-37 applies `gen_pg_schema.py` output without `--rls`; docs/TENANCY.md:30 says "Isolation that does not depend on the application being right is the Postgres edition"
- Scenario: any query that bypasses a filter (the 60-odd `IgnoreQueryFilters()` and `HostWide()` call sites, raw SQL in `AuditChainService`, `AnalyticsService`, `TenantArchive`) has nothing behind it on the SaaS database. AUTHZ-02 is an example of a scope slip that a second layer would not have caught for files, but would for rows.
- Fix: the interceptor and the two database roles described in docs/TENANCY.md "How it is wired"; apply the `--rls` schema at start.
- Effort: L
- Schema change: no (generated policies)   - Needs human decision: no
- Status vs prior reviews: previously noted in docs/QUESTIONS.md Q-199f / :2347 as not built, still open

### AUTHZ-10: An RTE can give themselves, or a second account, any role, which empties the Release Manager and Governance Officer separations
- Severity: Medium
- Evidence: src/ReleaseMgmt.Api/Endpoints/WorkspaceAdminEndpoints.cs:31-36 member add / role change are `Policies.Admin`; Infrastructure/Services/WorkspaceMembersService.cs:124-150 `ChangeRoleAsync` has no rule about the caller's own row or about granting a role above one's own; UserCreationService.cs:35 any role may be given to a new account. The separations it defeats: Go/No-Go is `Policies.ReleaseManager`, waive / waiver approval `Policies.GovernanceOfficer`, Compliance certify (LifecycleEndpoints.cs:115-116), freeze-override approval `FreezeApprove`.
- Scenario: an RTE sets their own role to ReleaseManager, records Go, and sets it back; or adds a second address as GovernanceOfficer and certifies a Compliance gate. Each step is audited, none is refused.
- Fix: a role change that grants ReleaseManager or GovernanceOfficer needs a holder of that role (or the tenant administrator of AUTHZ-03); nobody changes their own role.
- Effort: S
- Schema change: no   - Needs human decision: yes (D14/D32 made RTE an admin in v1)
- Status vs prior reviews: previously noted in docs/security/scan-authz.md O-6 as decided, still open

### AUTHZ-11: No request rate limit on the session API, SCIM or the anonymous receivers
- Severity: Medium
- Evidence: no `AddRateLimiter` / `UseRateLimiter` / `RequireRateLimiting` in src/ (grep). Limits exist only in `PublicApiGateway`, the ingest handler, and the inbound-webhook, Slack and GitHub-protection receivers. Unlimited and costly: `GET /audit/integrity?recheck=true` re-verifies the whole chain per call (Endpoints/AuditEndpoints.cs:39-40, AuditChainService.cs:279-293); `/analytics/*`, `/reports/*`, `/exports/*.xlsx`, `cab/meetings/{id}/minutes.pdf` render in the request; `/scim/v2/*` does a hash and a database lookup per unauthenticated request with no failure budget (Sso/ScimEndpoints.cs:117-134); `/api/billing/v1/events` writes a `SyncAlerts` row for every badly signed request (Endpoints/BillingEndpoints.cs:62-66)
- Scenario: one Viewer session, or one anonymous client on the SCIM and billing routes, can hold the single SQLite writer or the Postgres pool busy for everyone.
- Fix: the framework rate limiter with a per-user (cookie) and per-address (anonymous) partition; a failure budget on SCIM like the one on API tokens (after AUTHZ-07's correction).
- Effort: M
- Schema change: no   - Needs human decision: no
- Status vs prior reviews: previously noted in docs/security/scan-authz.md O-1 ("No per-user limits on repeatable flows"), still open (the export queue now has a per-user cap, ExportService.cs:83)

### AUTHZ-12: Writes that change security-relevant state without If-Match, and a global switch that makes If-Match optional
- Severity: Low
- Evidence: appendix, flag NO-IF-MATCH (84 rows). The ones that matter: `POST /tenant-secrets/keys:shred`, `:rewrap`, `:sweep` (TenantSecretsEndpoints.cs:40-49); `PUT /sso/mappings`, `PUT`/`DELETE /sso/oidc-secret`, `POST /sso/provider:import-metadata` (SsoAdminEndpoints.cs:49-61); `POST /billing/add-ons/{key}:add|:cancel`, `/billing:reconcile`; `POST /ai/workspace:pause|:resume|:opt-out|:opt-in`; `POST /freezes/{id}/override-requests:decline` (ApprovalEndpoints.cs:76); `POST /jira-writebacks:approve`, `/servicenow-changes:approve`, `/microsoft365-items:approve`; `DELETE /attachments/{id}`, `/holidays/{day}`, `/trains/{id}/cis/{ciId}`, `/milestone-dependencies/{id}`; every `PUT …/credentials`. Endpoints/Results.cs:32-37 `Api:RequireIfMatch=false` turns a missing header into "no check" for every route (`VersionMismatch(null, …)` is false, ServiceBase.cs:80).
- Scenario: two administrators edit the SSO group mapping at once and the second silently replaces the first; an approval of a queued write-back is applied to an item that changed after it was read.
- Fix: carry the version on the routes above (CLAUDE.md rule 3); refuse `Api:RequireIfMatch=false` outside Development.
- Effort: M
- Schema change: no   - Needs human decision: no
- Status vs prior reviews: new

### AUTHZ-13: Cross-site guard compares host only (not port or scheme), and the hub's WebSocket upgrade is not origin-checked
- Severity: Low
- Evidence: src/ReleaseMgmt.Api/Auth/RequestSecurity.cs:46-48 `string.Equals(o.Host, host.Host, …) && (host.Port is null || host.Port == o.Port)`; the scheme of `Origin` is not compared; lines 26-27 the guard covers only non-GET, so the WebSocket upgrade (a GET to `/hub/trains`) is never checked, and no CORS policy exists to make SignalR check it
- Scenario: a page served from another port of the same host name (or from a sibling sub-domain, for the socket) sends a same-site request, to which the browser attaches the Lax session cookie. For writes this needs a second service on the same host name; for the socket a sibling sub-domain can open the hub as the victim and receive the id-only hints of the victim's workspace (train, deployment and notification ids). The hub has no client-callable methods.
- Fix: compare scheme and effective port; reject a hub handshake whose `Origin` is not this origin or in `Security:AllowedOrigins`.
- Effort: S
- Schema change: no   - Needs human decision: no
- Status vs prior reviews: the socket was listed as not verified in docs/SECURITY_REVIEW.md:46, still open; the port and scheme comparison is new

### AUTHZ-14: The SSO browser-binding cookies depend on the app seeing https, with a different default than the session cookie
- Severity: Low
- Evidence: src/ReleaseMgmt.Api/Sso/SsoSignInEndpoints.cs:106 `Secure = http.Request.IsHttps || config.GetValue("Auth:Cookie:RequireHttps", false)` (the session cookie's default is `!IsDevelopment`, Program.cs:249); line 116 the SAML cookie is `SameSite=None; Secure` only when `IsHttps`; line 160 `(bound is null && http.Request.IsHttps)`: without https the missing cookie is accepted
- Scenario: behind a TLS proxy that is not in `Proxy:KnownProxies` (see AUTHZ-07: the stack configuration lists none) `IsHttps` is false, the SAML binding cookie is Lax and not sent on the IdP's cross-site POST, and the check that ties the response to the browser that started the sign-in (login CSRF) is skipped silently.
- Fix: use the same `httpsCookie` value as the session cookie for both cookies and for the enforcement decision.
- Effort: S
- Schema change: no   - Needs human decision: no
- Status vs prior reviews: new

### AUTHZ-15: An API token of one workspace can read analytics of its owner's other workspaces
- Severity: Low
- Evidence: src/ReleaseMgmt.Api/PublicApi/PublicApiCatalog.cs:55-56 `getAnalyticsMetric` documents `workspaces` ("only those the token's person belongs to"); Auth/AnalyticsScope.cs:35-50 resolves it from the person's memberships, not the token's workspace; PublicApiGateway.cs:176-177 pins only the *current* workspace
- Scenario: a token made in a sandbox workspace and handed to a dashboard reads `GET /api/public/v1/analytics/M3?workspaces=all` for every workspace its owner belongs to.
- Fix: when `ApiCallContext.Current` is set, limit `workspaces` to the token's workspace (or add an explicit scope for it).
- Effort: S
- Schema change: no   - Needs human decision: yes
- Status vs prior reviews: new

### AUTHZ-16: Plan features on the price list are not enforced by the API
- Severity: Low
- Evidence: src/ReleaseMgmt.Api/appsettings.json plans list `executive-analytics`, `audit-export`, `sso`, `scim`, `siem-streaming`; the only `CheckFeatureAsync` callers are Infrastructure/Sso/TenantSsoService.cs:72 and :363 (saving a connection, creating a SCIM token). Nothing checks `executive-analytics` (`/analytics/*`, `/leadership`, `/exec-digest`) or `audit-export` (`/audit.csv`, `/exports/audit.*`); the web client only prints the labels (src/ReleaseMgmt.Web/src/billing/billingLogic.ts:168). SSO and SCIM keep working after a downgrade because the check is at configuration time only. Modules (cab, ai, observability, deployment-gate) are enforced correctly by `RequireModule` and `IModuleEntitlements`.
- Scenario: a Team-plan tenant uses the Business-plan features by calling the API (or simply the UI).
- Fix: decide whether these are entitlements; if so a `RequireFeature` filter like `RequireModule`.
- Effort: M
- Schema change: no   - Needs human decision: yes
- Status vs prior reviews: new

### AUTHZ-17: `GET /users` returns the whole account row to every role
- Severity: Low
- Evidence: src/ReleaseMgmt.Api/Endpoints/AdminEndpoints.cs:21 returns `List<Users>` (the entity); Domain/Entities `Users` now carries `IdpIssuer`, `IdpSubject`, `TenantId`, `Version` beside email, role and active flag
- Scenario: a Viewer reads every member's identity-provider subject and the row version needed for the If-Match of AUTHZ-04.
- Fix: a view record (id, name, handle, active) for non-admins.
- Effort: S
- Schema change: no   - Needs human decision: no
- Status vs prior reviews: previously noted in docs/security/scan-authz.md O-2, still open; the IdP fields were added since

### AUTHZ-18: Host-wide alert hints are pushed to every connection of every tenant
- Severity: Info
- Evidence: src/ReleaseMgmt.Api/Realtime/TrainsHub.cs:83-84 `fanout.SendAsync(workspaceId is null ? null : …, SyncAlertRaised, [alertId])`; Realtime/RealtimeBackplane.cs:7 "null for everyone"
- Scenario: every signed-in browser of every tenant learns that a host-wide alert was raised, and its id. The row itself is not readable by them (query filter).
- Fix: send host-wide alerts to the default tenant's groups only.
- Effort: S
- Schema change: no   - Needs human decision: no
- Status vs prior reviews: new

---

## Checked and fine

Role matrix and gating
- Every mapped endpoint is classified in `EndpointRoleMatrixTests`; the classes agree with the policies the script found (appendix), apart from the semantic issues above.
- The 4 gate actions with no policy (`/gates/{id}:start|:certify|:fail|:reopen`) are decided in the handler by owner, planner or Governance Officer (LifecycleEndpoints.cs:100-118); a signed-in person with no membership runs in workspace `~none`, finds no gate and gets 404.
- The 27 writes open to any role each have an owner or seat check in the handler or service (tasks, PIR actions, conditions, milestones, run steps, approval seats, CAB response, AI draft decisions, own notifications, own ICS tokens, own session state).
- No PATCH or PUT body has a Status field (CLAUDE.md rule 2); state changes are `:action` routes.
- `RequireModule` runs after authorisation and answers 404; CAB data outside `/cab` (evidence pack, calendar, ICS, analytics M25-M28, reports) is read only while the module is on.
- Dev sign-in and `/api/v1/dev/*` are mapped only when `DevSignIn.Enabled`: Development environment only, whatever `Auth:DevLogin:Enabled` says; no key in appsettings.json; the sign-in also needs a loopback peer and a loopback Host.
- `/api/public/v1`: bearer token first, catalog-only operations (anything else 404), scope, then the internal endpoint with the owner's current workspace role; cookies, `Authorization` and `X-Workspace` are stripped; a suspended tenant and a removed or deactivated owner stop the token.
- SCIM: tenant from the token only; suspended tenant refused.
- Operator-only routes do check the tenant (`IsOperator`) in addition to the policy.

By-id endpoints checked for another workspace's or tenant's id (all go through a scoped `ReleaseDbContext` and answer 404 unless stated): `GET`/`DELETE /attachments/{id}`; `GET /export-jobs/{id}` and `/file`; `GET /imports/{jobId}`, `/rows`, `:commit` (also uploader-only); `POST /jobs/{id}:requeue|:discard` (tenant filter); `POST /api-tokens/{id}:rotate|:revoke`; `POST /inbound-webhooks/deliveries/{id}:replay`; `GET /cab/changes/{id}`; `GET /cab/meetings/{id}`, `/minutes.pdf`, `/presence`; `GET /ai/actions/{id}` and `:decide` (requester or admin); `GET /drafts/{id}` and `:decide`; `POST /notifications/{id}:read` (owner); `POST /me/ics-tokens/{id}:rotate|:revoke` (owner); `GET /email/messages/{id}`; `GET /deployments/{id}`; `GET /offboarding/exports/{exportId}/file` (tenant scope, path confined to the tenant's folder); `…/operator/tenants/{tenantId}/legal-holds` (operator only); `GET /audit/{id}`; `PATCH`/`DELETE /workspace/members/{userId}` (explicit workspace predicate beside `IgnoreQueryFilters`); `PATCH /users/{id}` (members only: but see AUTHZ-04); `POST /billing/credit-packs` (body `workspaceId` checked against the tenant); `GET /analytics/{metric}?workspaces=` (memberships only); `/trains/{id}/…` lists (`TrainInRoute` 404); `POST /gates/{id}:*`; `POST /tasks/{id}:*`; `PUT /me/session/{clientId}` (keyed by the caller's uid). That is 30 routes.

Isolation mechanics
- The 43 files that use `IgnoreQueryFilters()` were read: each either adds the workspace or tenant predicate by hand, or runs before the tenant is known (sign-in, token lookup), or is an operator/background path.
- Raw SQL: `AuditQueryService`, `AnalyticsService` (`:ws` parameters from the checked scope), `AuditChainService` (own chain only from the endpoint), `ReleaseModelService`; none takes a tenant or workspace from the request.
- Writes that reference a row of another workspace are refused by `EnforceWorkspaceAsync`; a row never changes tenant.
- SignalR: no client-callable hub method; groups are `ws:{id}` and `ws:{id}:u:{uid}` from the server-resolved claim; the `workspace` query value is checked against membership; the monitor closes sockets of removed members, deactivated users and ended sessions (per instance: AUTHZ-05).

Cookies, sessions, CSRF, headers
- Session cookie: `__Host-` prefix, Secure, HttpOnly, SameSite=Lax outside Development; 60-minute idle and 12-hour absolute lifetime; a new session id at every sign-in (no fixation); deactivation re-checked every 10 seconds; role and workspace read from the membership on every request.
- CSRF: `CrossSiteRequestGuard` on every non-GET under `/api/`, `/auth/`, `/hub`; no state-changing GET found (the two unsubscribe GETs only render a confirmation form; the POST carries the token).
- No CORS policy is registered (same-origin only). CSP on HTML (`script-src 'self'`, `frame-ancestors 'none'`), `nosniff`, `X-Frame-Options: DENY`, `no-referrer`; downloads add `default-src 'none'; sandbox`.
- Forwarded headers: only `X-Forwarded-For` and `-Proto`, one hop, from loopback or listed proxies; `X-Forwarded-Host` is never honoured; the tenant never comes from the host name.
- `AllowedHosts` must be named outside Development or the host does not start.
- Body limits: 1 MiB default with per-route exceptions that enforce their own cap; per-field limits on every `/api/v1` and public JSON body.
- List endpoints with a `limit`/`take` clamp it (audit 1..max, deployments 500, jobs 200, AI actions 500, email 500, imports rows 1000, SCIM `MaxCount`, public API 200).
- Open redirect: `/auth/login` has a fixed `RedirectUri`; `/sso/{tenant}/login?returnUrl=` accepts only a local path.

## Done well

- The tenant is never a request input, and a foreign workspace is indistinguishable from a missing one.
- Role claims are replaced per request from the membership, so a role change or removal takes effect on the next call with no token to revoke.
- The role matrix is a test that fails the build when an endpoint is added without a classification.
- Public API tokens act as a person with that person's current role, are hashed at rest, and die with the person's membership.
- Dev sign-in cannot exist outside Development and is bound to the local machine by peer address and Host.
- Operator and tenant-secret responses never carry a secret; key-shaped inputs are refused before any lookup.
- Refusals are specific (`guard` codes), never a 500, and security events are logged with who and what.

## Unverified

- AUTHZ-02 and AUTHZ-08 were derived from the code, not run (`dotnet` is not available). AUTHZ-02 rests on `AsyncLocal` flowing from `WriteAsync` into the awaited `apply` delegate, which is how the rest of the code base uses these scopes. AUTHZ-08 rests on the property initialiser at ReleaseDbContext.cs:23 running for the context created at Program.cs:299.
- AUTHZ-01: whether the SendGrid account of the attacker can read message content depends on that provider's activity features; the redirection of all mail through the attacker's account, the outage and the forged events do not.
- `PublicApiGateway.FingerprintAsync` (PublicApiGateway.cs:210-216) calls `EnableBuffering(MaxBufferedBody + 1)` and then copies the body; I believe a body over 2 MB makes the buffering stream throw, which the gateway turns into a 500 rather than the intended 413, and that this runs before `RequestBodyLimit` (so Kestrel's own limit is the cap). Token holders only. Needs a run.
- A request carrying both a session cookie and an ingest key: `WorkspaceResolution` enters the cookie user's workspace, then the `Ingest` policy replaces the principal with the key's. I did not trace whether `DeploymentService` re-enters the key's workspace; the caller would need both credentials anyway.
- Host sign-in (`Auth:Oidc:Authority`) reactivates a deactivated account (Auth/UserProvisioner.cs:40, decided in Q-053c). With SCIM deprovisioning in a tenant that does not enforce its own SSO this may undo a deprovision; it belongs to the authentication review and I did not trace `IdpIdentityBinder`.
- The `reos.workspace` cookie is not `__Host-` prefixed; a sibling sub-domain could set it and steer header-less requests (links, downloads) to another of the victim's own workspaces. Not traced further.
- Webhook, Slack, GitHub and billing receivers: I confirmed each is anonymous by design and checks a signature before acting, not the signature schemes themselves.
