<!-- Appendix to docs/reviews/FABLE-REVIEW-2026-12.md. Area reviewer's full notes, verbatim apart from path clean-up. Severities here are the area reviewer's first rating; the canonical rating is the table in the main document. -->

# INTEG: webhooks and external integrations

Reviewed at `0c317c1` (branch as checked out), read-only. Method: every entry point in the area was read from the route to the store (route -> auth filter -> receiver/service -> DB or outbound call). Nothing was executed (`dotnet` is not installed), so every finding is from code reading; anything that depends on runtime or third-party behaviour is in "Unverified".

Prior reviews read: `docs/security/scan-ssrf.md` (SEC-C1..C5, base `c9a1180`, all Fixed and still fixed in code), `docs/SECURITY_REVIEW.md` (F8 webhook URLs now encrypted through `IWebhookUrlVault`, REOS-73), `docs/SECURITY_SCAN.md`, `docs/TENANT_SECRETS_DESIGN.md`, `docs/QUESTIONS.md` Q-202s/Q-202t. The SSRF scan predates outbound webhooks (REOS-164), inbound webhooks (166), Jira/ServiceNow write-back (168/169), GitHub (170/171), M365 (172), Slack (173), email (167) and tenant SSO (200); those are covered here.

## Findings

### INTEG-01: GitHub deployment protection approves on a ref *name* alone; the commit is not required to match the certified manifest
- Severity: High
- Evidence: `src/ReleaseMgmt.Infrastructure/GitHub/Protection/GitHubProtectionDecisionService.cs` `JudgeNewAsync`:
  `var tag = req.Ref is { } rf ? (rf.StartsWith("refs/tags/") ? rf["refs/tags/".Length..] : rf) : null;` then
  `... Where(m => m.RepositoryId == rule.RepositoryId && ((tag != null && m.ToTag == tag) || (sha != null && m.ToSha == sha)))`.
  `req.Ref` is `deployment.ref` from the payload (`src/ReleaseMgmt.Domain/Sync/GitHubProtection.cs:118-120`), which GitHub fills with the bare ref the workflow ran on: a branch name, a tag name or a SHA, with no `refs/heads/` or `refs/tags/` prefix. `docs/GITHUB_PROTECTION.md:47` documents "tag (`ref`) **or** commit (`sha`)".
- Scenario: release R has a manifest ending at tag `v1.2.3` @ `abc…`, and its gate is Certified. A developer with push access to the repository (no ReleaseOS role needed) either (a) creates a **branch** called `v1.2.3` holding different commits and runs the deploy workflow from it, or (b) force-moves the tag `v1.2.3` to another commit. GitHub sends `deployment.ref = "v1.2.3"`, `deployment.sha = <other>`. The name matches `ToTag`, the OR makes the SHA irrelevant, the gate is Certified, and ReleaseOS answers `approved` with a comment naming the certified release. Code that was never in the certified manifest reaches the protected environment with ReleaseOS's approval on record (audit row `Approve`, `Sha` stored but never compared). This defeats the one thing the deployment-gate module exists for.
- Fix: when the payload carries a SHA (it always does for a real deployment), require `m.ToSha == sha`; use the tag name only to choose between manifests, or to produce a clearer rejection ("tag v1.2.3 now points at another commit than the manifest"). Fall back to name-only matching never. Record `Sha` vs `ToSha` in the audit image. Add a test: same ref name, different sha -> Rejected.
- Effort: S
- Schema change: no   - Needs human decision: no (the doc sentence changes with it)
- Status vs prior reviews: new

### INTEG-02: The email provider credential and the bounce-events secret are host-wide, but any tenant's RTE/Release Manager can replace, clear or rotate them; bounce events are then applied across every tenant
- Severity: High
- Evidence:
  - Store is one flat file per secret for the whole host, no tenant or workspace in the path or the protector purpose: `src/ReleaseMgmt.Infrastructure/Email/EmailCore.cs:135-141` (`Path.Combine(options.CredentialsDirectory, name + ".secret")`). Every other credential store in the area is scoped (`…/inbound-webhooks/{workspace}/`, `SecretFileStore.Folder(dir, tenant, Workspace)`, `tenant-sso/{tenantId}`, …).
  - Writers are plain `Policies.Admin` (= role RTE or ReleaseManager in the caller's own workspace, `Auth/Policies.cs:24`): `PUT /api/v1/email/credential`, `DELETE /api/v1/email/credential`, `POST /api/v1/email/events-secret:rotate` (`Endpoints/EmailEndpoints.cs:43-49`); the services add no further check (`Email/EmailAdmin.cs:84-106`).
  - `POST /api/v1/email/events` (anonymous, signed with that one secret) calls `EmailEventService.RecordAsync`, which looks up hits under `WorkspaceScope.HostWide()` and then marks messages Bounced and adds a suppression in **each** workspace that mailed the address in the last 90 days (`Email/EmailAdmin.cs:137-165`).
  - `GET /api/v1/email/status` returns the host's SMTP host, port, security and user name to the same role (`EmailAdmin.cs:39`).
- Scenario (multi-tenant host, the REOS-199 model): an RTE of tenant A (a trial sign-up is enough)
  1. calls `POST /email/events-secret:rotate` and receives the new host secret in the response. The real provider's callbacks now fail (bounce handling silently stops for everyone), and A can sign events himself;
  2. posts `{"type":"complaint","address":"cab-chair@tenant-b.example"}`: the address is suppressed in every tenant-B workspace that mailed it, so approval requests, CAB invitations, digests and scheduled reports to that person stop (each tenant sees only a `DeliveryFailed` alert for "a spam complaint");
  3. or calls `PUT /email/credential` with junk / `DELETE /email/credential`: all outgoing mail of every tenant goes Temporary -> dead-letter. With `Provider=SendGrid` the key becomes A's own SendGrid key, i.e. every tenant's mail (digest bodies, report attachments) is handed to an account A controls; delivery then depends only on that account accepting the host's From address.
  The audit rows for these changes land in A's own workspace, so the victims and the operator see nothing.
- Fix: treat the provider credential and the events secret as operator configuration: remove the three routes from tenant reach (config/environment or a real platform-operator policy), and stop returning SMTP host/user name to tenants. If per-tenant email is wanted instead, scope both secrets per tenant through `SecretFileStore`, put a tenant-bound endpoint id in the events URL, and make `RecordAsync` work only inside that tenant. Either way add a dedupe on the event's delivery id.
- Effort: M
- Schema change: no (operator-only) / yes (per-tenant events endpoints)   - Needs human decision: yes
- Status vs prior reviews: root cause previously noted in `docs/QUESTIONS.md` Q-202s / `docs/TENANT_SECRETS_DESIGN.md:61` ("no platform-operator role", still open); this consequence is new. Same pattern, outside this area but seen on the way: `PUT /api/v1/runtime-settings/pdf-licence` and `/ai-provider` write the host settings file (`Settings/RuntimeSettingsStore.cs:25`) under the same `Policies.Admin`.

### INTEG-03: One shared per-address failure counter in front of every anonymous receiver lets anyone lock out GitHub's, Slack's or Atlassian's sender addresses for all tenants
- Severity: Medium
- Evidence: `InboundLimiter` is a singleton (`Webhooks/WebhookRegistration.cs:63`) used by the inbound receiver, the Slack receiver and the GitHub protection receiver. `AddressBlocked(address)` is the first check in all three (`InboundWebhookReceiver.cs:47`, `Slack/SlackReceiver.cs:47`, `GitHubProtection/GitHubProtectionReceiver.cs:42`) and is keyed only by `Connection.RemoteIpAddress` (`"fail:" + address`, `InboundWebhookOptions.cs:61-67`, default 30 failures a minute). A failure is counted for an unknown endpoint id and for a bad signature, i.e. before the caller has proven anything.
- Scenario: the legitimate senders are shared SaaS egress ranges. An outsider points a webhook of their own GitHub repository (or their own Slack app's request URL, or a Jira webhook) at `https://<host>/api/inbound/v1/anything` and generates events. Each lands as a 404 counted against the GitHub/Slack/Atlassian delivery address; after 30 in a minute every request from that address gets 429 for the rest of the minute, for every tenant and all three receivers. GitHub does not redeliver webhooks automatically and, per the code's own comment (`GitHubProtectionEndpoints.cs:42`), "does not retry a protection request", so deployment events are lost and protected deployments hang; Slack button presses fail. No credential, account or tenant is needed, and it can be sustained cheaply. The same lock-out happens by accident when the app sits behind a proxy that is not in `Proxy:KnownProxies` (every sender is then one address and one misconfigured sender blocks the rest).
- Fix: never let unauthenticated failures gate authenticated traffic. Verify first, and only skip *the expensive failure side effects* (alert/audit writes are already budgeted per endpoint) for a noisy address; or key the block on (address, endpoint id) and exempt a request whose signature verifies; or drop the address block and rely on the existing per-endpoint budgets plus the reverse proxy's rate limit. Also answer 401 rather than 429 to a blocked-address request so senders' delivery logs stay truthful.
- Effort: S
- Schema change: no   - Needs human decision: no
- Status vs prior reviews: new

### INTEG-04: Outbound webhook delivery is one sequential loop for the whole host, and `:test` / `:replay` are unbounded: one tenant can stall every tenant's deliveries
- Severity: Medium
- Evidence: `WebhookDeliveryProcessor.ProcessDueAsync` takes up to `Batch` (20) due rows host-wide, ordered by `NextAttemptAt`, and awaits each send in turn (`Webhooks/WebhookDeliveryProcessor.cs:26-45`); each send may take the full `Webhooks:Out:TimeoutSeconds` (10 s). `WebhookDeliveryWorker` is a single loop. `POST /webhooks/deliveries/{id}:replay` inserts a fresh Pending delivery every time it is called on a finished one and `POST /webhooks/{id}:test` likewise (`WebhookSubscriptionService.cs:218-292`); neither has a budget, and the app has no rate limiter at all (`grep AddRateLimiter` over `src`: nothing). Limits that do exist: 20 subscriptions a workspace, 10 attempts a delivery.
- Scenario: an RTE of tenant A subscribes to a public host that accepts the connection and never answers (allowed in `*`/open mode, or any allow-listed host they control), sends one test event and calls `:replay` on it a few thousand times. Every row costs the single worker 10 s per attempt and up to 10 attempts; 1,000 replays are roughly 2.8 hours of worker time per attempt round. Deliveries of every other tenant queue behind them, so their receivers see events hours late (and signed with a fresh timestamp, so nothing flags it). The email loop (`Email/EmailDelivery.cs:25-43`) has the same single-loop shape but its send time is bounded by the operator's own provider.
- Fix: bound in-flight work per tenant (round-robin the due query by workspace, or one small concurrent lane per workspace with a global cap), cap Pending deliveries per subscription (refuse replay/test beyond it with 429), and trip a per-subscription circuit after N consecutive timeouts so a dead receiver costs one probe per backoff step, not one per delivery.
- Effort: M
- Schema change: no   - Needs human decision: no
- Status vs prior reviews: new

### INTEG-05: Slack identities are auto-linked to ReleaseOS members by the email Slack reports, with no check of the kind of Slack account
- Severity: Medium
- Evidence: `src/ReleaseMgmt.Api/Slack/SlackActionRunner.cs` `ResolveAsync`: with no existing link, `api.GetUserAsync` -> `p.Email` -> `Memberships.Members(db).FirstOrDefaultAsync(u => u.Email == email && u.IsActive && u.TenantId == c.TenantId)` -> `connections.AutoLinkAsync(...)`, after which approvals and CAB decisions run as that member. `SlackWebApi.GetUserAsync` reads only `profile.email`, `is_bot`/`is_app_user`, `deleted` (`Infrastructure/Slack/SlackWebApi.cs:68-79`); `is_restricted`, `is_ultra_restricted`, `is_stranger` and the user's own `team_id` are not read. The receiver accepts `team.id ?? user.team_id` and compares it with the connected team (`SlackReceiver.cs:136`, `SlackActionRunner.cs:52`). Documented as designed in `docs/SLACK.md:30`.
- Scenario: the trust anchor for "who may approve a release" silently becomes "whoever controls the email attribute of a Slack account that can press the button". A Slack workspace owner/admin (often IT, not release governance) can set a member's email without that mailbox confirming it (admin console, SCIM); they set an account's email to the Release Manager's, press Approve on the approval message, and the seat is decided under the Release Manager's name (the audit row carries `_via.slack`, so it is traceable but not prevented). Guests, and external members of a Slack Connect shared channel, go down the same path. Only members who have not yet been linked are exposed, which on a new connection is everyone.
- Fix: do not auto-link for decisions. Either require the link to be made from the ReleaseOS side (signed-in member clicks "link my Slack user", or an admin links explicitly, which the service already supports), or keep auto-link only for read-only `/releaseos status` and require an explicit link before any `approval_*`/`change_*` action. In any case refuse `is_restricted`, `is_ultra_restricted`, `is_stranger` and a profile whose `team_id` differs from the connection's.
- Effort: M
- Schema change: no   - Needs human decision: yes (it is a documented product choice)
- Status vs prior reviews: new

### INTEG-06: `Sync:AllowPrivateTargets` is one switch for every caller of the shared `sync-connector` client, including tenant-entered SSO issuers
- Severity: Medium (only on a host that sets the flag; Info otherwise)
- Evidence: the connect-time SSRF check of the named client is `addrs.Where(a => options.AllowPrivateTargets || !policy.IsBlocked(a))` with `options` = `SyncOptions` (`Reminders/SyncRegistration.cs:44-52`). The same client serves Jira/ServiceNow connectors and writers, Jira OAuth, Graph, GitHub (`GitHubRestApi.cs:201`, `GitHubProtectionContracts.cs:169`), Slack (`SlackWebApi.cs:87`) and tenant SSO (`Sso/OidcTenantFlow.cs:29`). Connectors additionally pass `Sync:AllowedHosts`; the tenant OIDC issuer does not: `TenantSsoService.cs:81` only requires https and no user-info, and discovery then follows whatever `token_endpoint`/`jwks_uri` the document names (`OidcTenantFlow.cs:86-96`, https only).
- Scenario: an operator with an on-premises Jira sets `Sync:AllowPrivateTargets=true`. From then on any tenant admin can save `https://10.0.0.5/` (or a name resolving there) as their OIDC issuer; sign-in start performs server-side GETs to it and to the endpoints its JSON names, and the result distinguishes "could not be reached" / "Discovery answered {status}" / "not JSON", i.e. an internal port and status oracle, plus a POST of the tenant's own client secret to an internal address of their choosing.
- Fix: give tenant SSO its own named client (or handler option) whose connect callback never honours `Sync:AllowPrivateTargets`, or add an `Sso:AllowedHosts`/`Sso:AllowPrivateTargets` pair that defaults closed; document in the runbook that the Sync flag is not safe on a multi-tenant host.
- Effort: S
- Schema change: no   - Needs human decision: no
- Status vs prior reviews: new (scan-ssrf predates tenant SSO; it lists OIDC as operator configuration only)

### INTEG-07: Hub-scheme receivers (GitHub, Jira, GitHub protection) have no time bound on replay; protection is the delivery record's retention
- Severity: Low
- Evidence: `InboundSignature.VerifyGitHub` signs the body only (`Domain/Services/InboundWebhooks.cs:54-60`); the replay defence is "same body hash already recorded for this endpoint" (`InboundWebhookReceiver.cs:117-127`) and the record is pruned after `Webhooks:In:RetentionDays` (30). `InboundWebhookOptions.cs:7` calls a later repeat harmless "because the ingest is idempotent". The protection receiver dedupes on `X-GitHub-Delivery`, which is not covered by the MAC (`GitHubProtectionReceiver.cs:78`, `GitHubProtectionDecisionService.DuplicateAsync`).
- Scenario: someone who obtained one signed body (a proxy or WAF log, a sender-side delivery log) can replay it after 30 days, or at once under a new delivery id on the protection endpoint. Deployment events are rank-guarded, but REOS-170 tag/release/merged-PR events are not obviously order-safe (an old "tag pushed" re-applied after the tag legitimately changed), and a replayed protection request makes ReleaseOS post a fresh approve/reject to that run with today's gate state.
- Fix: for GitHub tag/PR/release events compare the event's own timestamp with what is stored and ignore older ones; on the protection endpoint also dedupe on (deployment id, run id, environment) for decided requests, not only Held ones; keep the body-hash record for dead letters' longer retention.
- Effort: S
- Schema change: no   - Needs human decision: no
- Status vs prior reviews: new

### INTEG-08: `POST /api/v1/email/events` lacks the protections the other anonymous receivers have
- Severity: Low
- Evidence: `Endpoints/EmailEndpoints.cs:60-88`: no failure budget of any kind (each bad request does a file read, a Data Protection unprotect and a warning log line), no dedupe on the delivery id (a captured signed event replays for 300 s), the body is read as text and capped at 20,000 chars rather than bytes, and no `BodySizeLimit` metadata as on the other receivers. `EmailProviderEvent.Reason` (up to 400 chars, from the body) is stored in `LastError` and the suppression detail.
- Scenario: log and CPU noise from unauthenticated traffic; a replayed complaint re-suppresses an address an admin just un-suppressed within the window.
- Fix: reuse the receiver pattern (per-endpoint budget for the failure log, delivery-id dedupe, byte cap, strip control characters from `Reason`). Subsumed if INTEG-02 moves this to per-tenant endpoints.
- Effort: S
- Schema change: no   - Needs human decision: no
- Status vs prior reviews: new

### INTEG-09: A provider exception outside the caught set aborts the whole email pass and leaves the row first in line
- Severity: Low
- Evidence: `SmtpEmailProvider.SendAsync` builds `MailMessage`, `new MailAddress(m.To)` and the attachment `ContentType` **before** its `try`, and the `catch` list has no `FormatException`/`ArgumentException` (`Email/EmailProviders.cs:28-66`). `EmailDeliveryProcessor.AttemptAsync` does not catch around `provider.SendAsync` (`Email/EmailDelivery.cs:64`), and the due query is host-wide oldest-first, so a row that throws is retried forever at the head of the queue while later rows of every tenant in that batch wait.
- Scenario: I could not find a reachable input today (addresses go through `EmailGuards.IsAddress`, subjects are stripped of CR/LF, report names are single-line), so this is robustness: the first value that `System.Net.Mail` rejects but the validators accept (an attachment name, a future category) becomes a host-wide email outage instead of one dead letter.
- Fix: catch every non-cancellation exception around the provider call and record it as `Failed` for that row (rule 8 alert), as the outbound webhook sender already does.
- Effort: S
- Schema change: no   - Needs human decision: no
- Status vs prior reviews: new

### INTEG-10: The AI provider's HTTP client is the only outbound client that follows redirects, honours proxy environment variables and reads an unbounded body
- Severity: Low
- Evidence: `Infrastructure/Ai/Providers/AiProviderFactory.cs:21` (`new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = … })`: `AllowAutoRedirect` and `UseProxy` default true); the key travels in `x-api-key` (`AnthropicAiClient.cs:35`), a custom header that .NET keeps on a redirect (only `Authorization` is dropped); responses are parsed straight from the stream with no cap (`AnthropicAiClient.cs:106`, `:121`). The base URL is operator configuration (`Ai:Anthropic:BaseUrl`, residency-checked), not tenant input, and `results_url` is reduced to its path, so this is not SSRF.
- Scenario: defence in depth only: a redirect from the configured endpoint (or a proxy named in `HTTPS_PROXY`) would receive the tenant's provider key.
- Fix: `AllowAutoRedirect = false`, `UseProxy = false` unless a proxy is an explicit decision, and a response size cap like `ConnectorHttp`.
- Effort: S
- Schema change: no   - Needs human decision: no
- Status vs prior reviews: new

### INTEG-11: Inbound, outbound-signing, control, Slack-era SSO and email secrets are plain Data Protection files, not the per-tenant envelopes of REOS-202
- Severity: Info
- Evidence: `Webhooks/InboundSecrets.cs:25-40`, `Webhooks/WebhookSeams.cs:62`, `Sync/DataProtectionControlSecrets.cs:25`, `Sso/TenantSsoCredentials.cs:29`, `Email/EmailCore.cs:129` use `IDataProtectionProvider` with a workspace/endpoint purpose; `docs/TENANT_SECRETS_DESIGN.md:38-41` lists only the connector, AI and GitHub App stores as moved and names only the URL vault as "not moved".
- Scenario: none direct (purposes bind each file to its workspace and endpoint). The consequence is that a tenant key shred (offboarding) does not make these unreadable, and the design doc's "not moved" list is incomplete.
- Fix: move them behind `SecretFileStore`, or list them in the design doc and the offboarding checklist so shred also deletes the files.
- Effort: M
- Schema change: no   - Needs human decision: yes
- Status vs prior reviews: partly noted (`TENANT_SECRETS_DESIGN.md` "Not moved" names the URL vault only)

## HttpClient inventory (every server-side outbound call found by grep for `HttpClient|IHttpClientFactory|CreateClient|SendAsync|SmtpClient|TcpClient|Dns.`)

| Caller | Client | URL comes from | Save-time guard | Connect-time guard | Redirects | Body read |
|---|---|---|---|---|---|---|
| Jira / ServiceNow read connectors, "Test", sync | `sync-connector` | tenant admin (`PUT /connectors/{source}`) | `ConnectorUrlPolicy` + `Sync:AllowedHosts` | `ConnectCallback` + `OutboundAddressPolicy` | off | capped 1 MB |
| Jira writer (ApiToken site, or `api.atlassian.com/ex/jira/{cloudId}`), Jira OAuth | same | fixed hosts, or config override held to the URL policy | yes | yes | off | capped |
| ServiceNow writer + OAuth token | same | connector base URL | yes | yes | off | capped |
| Microsoft Graph + login | same | fixed hosts / config override | yes | yes | off | capped |
| GitHub App REST, GitHub protection callback | same | `GitHub:ApiBaseUrl` (operator), `GitHub:AllowedHosts`; callback URL built by ReleaseOS, never the payload's | start-up | yes | off | capped 8 MB |
| Slack Web API, `response_url` | same | `Slack:ApiBaseUrl` (operator); `response_url` must be https on `Slack:ResponseHosts` | yes | yes | off | not read / capped |
| Tenant SSO (discovery, JWKS, token) | same | **tenant admin** (issuer) and the discovery document | https only, **no host list** | yes (see INTEG-06) | off | capped 1 MB |
| Outbound webhooks | `outbound-webhook` | tenant admin | `WebhookUrlPolicy` + `Webhooks:Out:AllowedHosts` (closed by default outside Development) | pre-send resolve + `ConnectCallback` | off | never read |
| Team, comm and control webhooks | `team-webhook`, `comm-webhook`, control client | tenant admin (allow-listed destinations) | yes | yes | off | never read |
| SendGrid | `email-sendgrid` | `Notifications:Email:ApiBase` (operator) | residency audit | none (operator config) | off | not read |
| SMTP | `SmtpClient` | `Notifications:Email:Smtp:*` (operator) | n/a | n/a | n/a | n/a |
| AI provider | ad-hoc `HttpClient` | `Ai:Anthropic:BaseUrl` (operator) | residency check | none | **on** (INTEG-10) | unbounded |

No attachment/URL fetcher, ICS subscription fetch, image proxy or metadata-URL import exists (SAML metadata is uploaded as text, not fetched).

## Checked and fine
- Inbound signature: HMAC-SHA256 over the **raw bytes** read from the request (never a re-serialised body), `CryptographicOperations.FixedTimeEquals`, format checked before compare; no secret -> 503 and an alert (fails closed, never open); timestamp window judged only after the MAC matches (`InboundWebhooks.cs:63-75`).
- Inbound tenant routing: the endpoint id in the path selects the row, its own workspace is entered, and the secret file path and protector purpose include workspace + endpoint; a sender for endpoint A cannot write into B without B's secret. Admin routes read through workspace query filters.
- Inbound replay (signed scheme): ±300 s, delivery id is inside the MAC, same id + other body is 409, unique-violation race handled.
- Inbound body limits: `Content-Length` and streamed read both capped at `Webhooks:In:MaxBodyBytes` (256 KB, max 1 MB); JSON depth 32; delivery id, event type and all mapped strings are character-class and length limited; control characters stripped (`InboundMapper.Clean`).
- Flood handling: alert and audit writes are budgeted per endpoint per minute; one deduplicated alert whose count rises; limiter dictionaries are bounded.
- Dead-letter body is shown only to Admin, in a `<pre>` text node (`Web/src/webhooks/Webhooks.tsx:339`); no `dangerouslySetInnerHTML` anywhere in `src/ReleaseMgmt.Web/src`.
- Outbound webhooks: https only, no user-info, host allow-list re-checked at send time, private ranges blocked before send **and** at connect (resolved addresses are the ones connected to, so no rebinding), `UseProxy=false`, no redirects, 10 s timeout, status-only result (blind), URL never logged or returned, payload signed `v1=HMAC(secret, "{ts}.{id}.{body}")` with a per-subscription secret shown once.
- `OutboundAddressPolicy`/`WebhookAddressPolicy` unchanged since SEC-C1 (NAT64, 6to4, IPv4-mapped/compatible, CGNAT, 0/8, link-local, ULA all blocked; operator NAT64 prefixes added by REOS-77).
- `ConnectorHttp` refuses any request whose scheme/host/port leaves the base URL; error messages carry status class only.
- Write-back injection: Jira issue keys match `^[A-Z][A-Z0-9_]{1,19}-[0-9]{1,9}$` and are escaped; fix-version names, comments and properties travel in JSON bodies; ServiceNow `sys_id`s are validated, the `sysparm_query` value is `releaseos:{trainId}` (server-made) and escaped; change type is an enum. No JQL is built anywhere.
- Write-back authz and idempotency: enable, approve, retry and run are `Policies.Admin`; comment-once by marker, ServiceNow create is find-by-correlation-id first; failures go to `SyncAlerts` through `RaiseAsync` (rule 8).
- GitHub App: BYO App per workspace, key in the per-tenant envelope store, JWT `iat-60s / exp+9min`, installation tokens cached per (workspace, installation) and discarded if they carry a write permission; an installation id can only be registered if the workspace's own App key can read it, so another org's installation cannot be bound.
- GitHub protection receiver: `X-Hub-Signature-256` constant-time, module-off and unknown App are the same 404, the payload's callback URL is parsed for the run id only and never called, App permissions are verified to be exactly Deployments:write + Metadata:read at connect.
- Slack: `v0` signature over `v0:{ts}:{raw body}`, constant-time, 5-minute window after the MAC; team id checked for events, commands and interactions; only eight fixed action ids are honoured; decisions go through `ApprovalService`/`ChangeRequestService` as the mapped member with the web app's own eligibility rules; `url_verification` echo is JSON (no HTML); `response_url` restricted to `Slack:ResponseHosts` and sent through the guarded client; credentials in the per-tenant store.
- Microsoft 365: no Graph change-notification endpoint exists (no `validationToken` echo to attack); OAuth state is a time-limited Data Protection blob bound to user **and** workspace; tenant/client/team ids must be GUIDs before they reach a URL; granted scopes are compared with the requested set and extra ones refused.
- Jira OAuth: state is time-limited and bound to the user (not the workspace; the same person would have to be Admin in both, so no finding).
- Email: recipients pass `EmailGuards.IsAddress` (no `<>,;"` or whitespace, `MailAddress` round-trip); subjects are single-line; every HTML value is `WebUtility.HtmlEncode`d; the test message goes only to the caller's own address; unsubscribe is a signed token, GET asks and POST acts, output encoded.
- Host header use in `/github/app-manifest` and `/slack` request URLs is bounded by the enforced `AllowedHosts` (REOS-68).

## Done well
- One address policy, enforced at connect time inside `SocketsHttpHandler.ConnectCallback`, shared by every tenant-influenced client; the earlier SSRF fixes have real-socket tests.
- Receivers are written to an explicit, documented order (find -> verify -> budget -> dedupe -> apply -> record), fail closed without a secret, and never log or store a signature or an unverified body.
- Secrets are returned once, never read back, and stored outside the database with workspace/endpoint-bound purposes.
- External decisions (Slack buttons, GitHub protection) have no status write of their own: they call the same domain services, and a trigger backs the "approved only when Certified/Waived" rule.
- Outbound closed-by-default allow-list outside Development; write-backs are opt-in with a host kill switch and approval by default.

## Unverified / needs runtime check
- INTEG-01: that `deployment.ref` for a branch run is the bare branch name is from GitHub's documented payload shape, not from a captured delivery here; confirm with one real `deployment_protection_rule` delivery from a branch whose name equals a release tag.
- INTEG-03: which GitHub/Slack egress address a given third-party webhook leaves from, and how many addresses the pool has, decides how complete the lock-out is; not measurable offline.
- INTEG-05: whether Slack's `users.info` returns an unconfirmed admin-set email, and what `team.id` an interaction from a Slack Connect external member carries, need a real workspace.
- INTEG-02 step 3 (SendGrid key swap): whether mail is delivered through the substituted account depends on that account's sender verification.
- Postgres track: the inbound receiver enters `WorkspaceScope` but not `TenantScope` (Slack and GitHub-protection receivers enter both). On SQLite the workspace filter is sufficient; I did not trace how the Postgres RLS tenant setting is derived for this path.
- Nothing was run: no test, no build (`dotnet` unavailable). Line numbers are from the files as read at `0c317c1`.
