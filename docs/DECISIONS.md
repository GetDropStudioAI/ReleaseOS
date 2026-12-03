# Decisions — Release Management App

Status as of 2026-09-28. **Confirmed** decisions are not to be revisited in build sessions. Open items carry a provisional default so work is never blocked; build to the default behind the named config key.

## Confirmed decisions

| ID | Decision | Tradeoff accepted |
|---|---|---|
| D1 | **.NET 10 LTS** (supported to Nov 2028), ASP.NET Core minimal APIs, EF Core 10. The source spec said .NET 8, which reaches end of support on 10 Nov 2026. | None material |
| D2 | SQLite, WAL, `busy_timeout=5000`, `foreign_keys=ON` on every connection | One writer at a time: fine for tens of concurrent editors, wrong for hundreds or horizontal scale |
| D3 | Single app instance on local disk (never NFS/SMB). SQLite online backup every 15 min plus nightly, 30-day retention; restore drill in M0 | No high availability; host loss = restore from last backup (≤15 min data loss) |
| D4 | Provider-neutral EF model. SQLite-specific SQL only in the trigger migration and the analytics queries | Triggers and window-function queries are ported by hand if you ever move to MySQL |
| D5 | Timestamps UTC ISO-8601 TEXT via value converter; no `DateTimeOffset`/`decimal` in entities; metrics `double`/`long` | Time-zone display is entirely a UI concern |
| D6 | React + TypeScript + Vite served by the .NET host | Two languages; Blazor's dense-grid ecosystem is thinner |
| D7 | SignalR live updates; clients refetch on `TrainChanged{id,version}` rather than trusting pushed payloads | One persistent connection per tab |
| D8 | Optimistic concurrency: integer `Version` on every mutable table; `If-Match` header; stale write → 409 with current row | Occasional conflicts the user re-applies |
| D9 | Gate offsets are **business days** before `TargetReleaseDate`, using the `Holidays` table | One more table to maintain |
| D10 | Gate waiver needs a written reason (≥20 chars) and a **second** Governance Officer; Waived ≠ Certified in every report | Slower emergency path |
| D11 | ITSM is **read-only** in v1, polled every 5 min (1 min while a deployment window is open) | Up to 5 min staleness; no inbound firewall rules |
| D12 | Integration credentials in ASP.NET Data Protection / OS secret store | Key backup is part of the DR runbook |
| D13 | Webhook dispatch only to admin-allowlisted HTTPS URLs | Admin step before a new channel works |
| D14 | Roles: Viewer, ReleaseManager, RTE, GovernanceOfficer. Only Governance Officers certify or waive Compliance-class gates; in v1 RTE is also admin | Small orgs need ≥2 Governance Officers |
| D15 | Baseline captured automatically when the first gate named "*Freeze*" certifies; immutable rows. Manual "capture baseline" action for trains without a freeze gate | Second copy of planning data |
| D16 | Analytics computed live in SQLite (window functions via `SqlQuery<T>`); `MetricSnapshots` written only when an evidence pack is generated | No pre-aggregation |
| D17 | PDF via **QuestPDF**; charts embedded as SVG from the same ECharts instance | Community licence only under USD 1M revenue and not public/government. See open item 2 |
| D18 | CSV via **Sep** with explicit row→DTO mappers collecting `(row, column, message)`; imports are preview-then-commit, all-or-nothing | Hand-written mapper per import kind |
| D19 | XLSX export via **ClosedXML**; no Excel import | — |
| D20 | Charts via **Apache ECharts 6**, `echarts/core` selective imports, SVG renderer | Heavier than Recharts for a few charts; required for screen/PDF parity |
| D21 | ICS via **Ical.Net 5**, stable UIDs per gate/window, per-user revocable URL token | NodaTime transitive dependency |
| D22 | Audit rows retained 7 years; trains archived, never hard-deleted | Unbounded growth (MBs/year) |
| D23 | Theme: macOS look (system fonts, soft greys, translucent sidebar/toolbar, hairlines, system-blue accent, dark mode) **keeping** the no checkboxes/toggles/pills/boxes rule. Must work identically on Windows | Built against macOS 26 conventions; macOS 27 specifics unverified |
| D24 | Display time zone from config `Display:TimeZone` (default `America/Chicago`); storage and API are UTC; the API returns UTC and the client formats | Per-user time zones deferred to v2 |
| D25 | Exactly **one deployment window and one baseline per train** in v1 (UNIQUE in schema). Re-baselining is not in v1 | A moved release keeps its original baseline, which is the point of on-time % |
| D26 | Gate transitions: Pending→InProgress; InProgress→Certified/Failed/Waived; Failed→InProgress; Certified→InProgress (decertify). Certified→Failed is illegal (reopen first); Waived is terminal | A wrongly waived gate needs a new gate, not an edit |
| D27 | Audit: one `AuditEvents` row per service write; triggers write their own rows for cascaded effects (decertify, evidence lock, baseline capture, PIR creation) with the actor from `LastChangedByUserId` and time from `LastChangedAt` | Services must always set those two columns |
| D28 | Runs: Live uses absolute planned times; Rehearsal shifts every planned time by (run `StartedAt` − earliest planned start of non-Rollback steps) | Rehearsal lateness is relative to when the rehearsal began |
| D29 | Go/No-Go conditions: an open condition past `ExpiresAt` blocks Gated→Executing (trigger) and notifies its owner and the Release Manager; once Executing it only alerts. Freeze overrides are immutable and renew by inserting a new row | The expiry trigger compares against the train's `LastChangedAt` (service clock), falling back to SQLite's clock only if unset |
| D30 | `SyncAlerts` is the alert table for **every** background failure: sources Jira, ServiceNow, SyncEngine (stall), Backup, Export, Webhook, Notifications | Name kept for continuity |
| D31 | CI runs on `windows-latest` and `macos-latest` (build, test, `test_schema.py`; use `python` on Windows). Light and dark mode are required on every screen from M0, with a user override (`data-theme`) | Linux not in CI; server still documented for Windows Server and Linux |
| D32 | Release Manager can do everything an RTE can (including v1 admin, audit and evidence reads); RTE or Release Manager may request a freeze override; approval stays with a different Release Manager or Governance Officer | Role separation between RTE and RM is weaker; SoD is unaffected |
| D33 | The `Team` branch is retired (2026-09-29, John: its branch protection blocked pushes). Work happens on `main`; `start.py reset` pulls `origin/main`; CI runs on pushes to `main` and on pull requests | `main` has no PR gate unless a rule is added later |
| D34 | Viewers keep seeing every user's email in `GET /users` (2026-09-30, John; REOS-71, Q-SEC-A5 b) | Email addresses are visible to every signed-in role |
| D35 | Generated export files of every kind (evidence packs and ZIPs included) are kept 365 days (`Exports:RetentionDays`), then deleted by the export worker; the job row, its SHA-256 and audit trail stay and the download answers 410 (2026-09-30, John; REOS-72, Q-050c, SEC-D8) | A pack older than a year must be regenerated, and shows today's data, not the original |
| D36 | Webhook URLs are stored encrypted with Data Protection (`WebhookDestinations.ProtectedUrl`, purpose per table), unique by an HMAC column (`UrlHmac`), decrypted only by the senders; existing rows are converted at start-up (2026-09-30, John; REOS-73, Q-053e). Schema change | Losing the key ring (or `secrets/webhook-url.hmackey` and the ring) means re-entering every webhook |
| D37 | The Data Protection key ring is encrypted at rest: a certificate when configured, else DPAPI user scope on Windows; outside Development the app refuses to start without one unless `DataProtection:AllowUnprotectedKeys=true` (warned at every start) (2026-09-30, John; REOS-74, Q-052e) | DPAPI ties the ring to one account on one machine: a DR restore elsewhere needs the certificate |
| D38 | Outside Development connectors may reach only `*.atlassian.net` and `*.service-now.com` on 443 unless `Sync:AllowedHosts` says otherwise (explicit value replaces the default; `*` = any public host) (2026-09-30, John; REOS-75, Q-SEC-C3) | On-prem Jira or a custom ServiceNow domain must be listed before it works |
| D39 | No Dependabot; GitHub Action SHA pins are updated by hand from a CI run log (runbook section 13) (2026-09-30, John; REOS-76, Q-SEC-E2) | Pins go stale unless someone checks |
| D40 | Operator NAT64 /96 prefixes (`Sync:Nat64Prefixes`) are judged by their embedded IPv4 like `64:ff9b::/96`, for connectors and webhooks; a bad value stops the start (2026-09-30, John; REOS-77, Q-SEC-C1) | One more key for IPv6-only deployments to set |
| D41 | **The Figma redesign replaces the UI rules** (REOS-90, [Figma uxMlQ7LTNoW8sIKWSIeY98](https://www.figma.com/design/uxMlQ7LTNoW8sIKWSIeY98)): status chips (dot + label), count badges, bordered panels and metric cards, filled primary and outlined secondary buttons, dark panels, a 216 px sidebar with a 64 px utility bar, and confirmation dialogs for destructive or irreversible actions are allowed. Status is still never colour alone (a label always), tokens only (no hard-coded colours), focus always visible. Supersedes D23's "keeping the no checkboxes/toggles/pills/badges/boxes" and the rejected alternative "Modals; pills, badges" (2026-10-23, John; REOS-91, Q-090a) | Every existing screen is restyled to match; UI.md and `tokens.css` are rewritten |
| D42 | **ReleaseOS tracks deployments and their telemetry**: environments, a service catalog, deployments (service × environment × version × strategy, linked to a train and run), rollout state and events, and metric samples (error rate, latency, availability, traffic) with thresholds and SLOs. Telemetry arrives through an authenticated **push ingest API**, not by polling a vendor. **Pause, promote and rollback** call a per-environment **outbound webhook** (HTTPS, allowlisted as D13, signed, audited); ReleaseOS never holds deployment-tool credentials (2026-10-23, John; REOS-91, Q-090b) | New domain and tables; the deployment tool must push events and accept the webhook; automatic rollback depends on the pushed metrics |
| D43 | **Dark mode stays.** It is designed in Figma first (variables with Light and Dark modes, dark versions of the seven frames), then built (2026-10-23, John; REOS-92, Q-090c) | Figma work before the foundation story can finish |
| D44 | **UTC is the standard time** on every screen, labelled UTC; the signed-in person's own time zone (from the browser) and current local time are shown alongside (utility bar clock; local equivalent on timestamps). Supersedes D24's display zone for screens; `Display:TimeZone` stays for business-day maths, PDFs and ICS until decided otherwise (2026-10-23, John; REOS-91, Q-090d) | Two times on screen; business days still count in the configured zone |
| D45 | **Multiple workspaces (tenants)** on one host: every train, template, team, freeze, holiday calendar, connector, webhook, comm template, environment, service and deployment belongs to a workspace; people are members of one or more workspaces with a role in each; every query and permission is scoped to the current workspace (2026-10-23, John; REOS-91, Q-090e) | Schema change across most tables, a migration of existing data into a default workspace, and per-workspace authorization; the largest change since M1 |
| D46 | **Release types are a per-workspace list** (Beta, CERT, PenTest Cert, Production to start), each with its own default template of gates and milestones; what exactly CERT is beyond a type is defined later (2026-10-23, John; release-types proposal, question 1) | One more column on a release and a type list per workspace; the CERT question stays open |
| D47 | **Two client segments: Standard and On-Demand.** On-Demand clients have a CERT environment; Standard clients do not. On-Demand clients are scheduled by us but may choose another date than the one offered; their production release is usually about 7 days after Standard's (2026-10-23, John) | Clients become a record per workspace; a production (and CERT) release carries per-client dates, offered and chosen |
| D48 | **Beta 1, 2 and 3 (for some products) are separate releases before the CERT release; PenTest Cert is a separate cyber-review release, apart from the CERT release.** The releases of one version are linked (2026-10-23, John). Reverses "cross-train dependencies out of v1" for these version links only | A version groups its releases; each keeps its own gates, dates and runbook |
| D49 | **VP- and Director-level analytics read across the workspaces the person belongs to**; no new role (2026-10-23, John) | Analytics take a set of workspaces; a VP is a member of more of them |
| D50 | **Releases is a full-width table page with filters** (status, team, environment, type); the 272 px Stream goes (2026-10-23, John, recommendation taken) | Built with REOS-125 (G3), Q-1119: the Stream, its filter box and the freeze footer are gone; `/` is the table |
| D51 | **PDFs show times in UTC with the display zone beside them**; ICS files stay UTC (2026-10-23, John, recommendation taken) | Built with REOS-137 (G15) |
| D52 | **Notifications and webhooks link back into the app** through a configured public base URL, `App:PublicBaseUrl`; no link when unset (2026-10-23, John, recommendation taken) | Built with REOS-139 (G17) |
| D53 | **Complete and Abort use confirmation dialogs**, not inline forms (D41 allows them for irreversible actions) (2026-10-23, John, recommendation taken) | Built with REOS-127 (G5) |
| D54 | **Light-theme `text/tertiary` (#8C97A8, 2.75:1) is kept for decoration only**; no informative text uses it, and a spec fails if one does. Not darkened (2026-11-25, John, recommendation taken; resolves Q-102b) | Option (b); `status/warning` text on four tinted grounds (4.41:1) must not be used until a screen needs it and the colour is revisited |
| D55 | **The app keeps the token shell sizes (216 px sidebar, 64 px utility bar); the Figma frames are to be updated to match**, not the other way round (2026-11-25, John, recommendation taken; resolves Q-102c) | Option (b); updating the Figma frames needs the Figma tools and is a follow-up |
| D56 | **Complexity budget (product rule).** Every configurable concept needs a default that works untouched, a test and an owner-approved reason. No scripting, form designer, user-defined state machines or generic workflow engine; automation is a fixed catalogue of rules. No CMDB. Add-on modules live in their own tables and services, are off by default, and the core must work without them (2026-11-25, John, recommendation taken) | `docs/proposals/servicenow-comparison.md` sections 5 and 11 |
| D57 | **Pricing shape: platform tier per workspace with included builder seats, unlimited approvers and viewers, and add-on modules (CAB, AI).** Prices published; core features never metered; no per-release pricing (2026-11-25, John, recommendation taken) | Price points are hypotheses; customer interviews first. `docs/proposals/pricing-and-infrastructure.md` |
| D58 | **AI is advisory only and never approves or changes a status.** Every AI-assisted action is audited with model, version, inputs and the human decision. A small included AI allowance per tenant, then credit packs; mostly small models, chat capped first; scheduled work uses batch and caching (2026-11-25, John, recommendation taken) | Status changes still only through domain services |
| D59 | **Database direction: Postgres for the SaaS offering.** Porting and re-proving the 152 rules (and their error order) is a prerequisite and a milestone of its own; nothing is migrated before the plan is written and approved (2026-11-25, John, recommendation taken) | Self-hosted edition question still open; SQLite stays for the current build |
| D60 | **Deployments are orchestrated through integrations** (GitHub Actions, Argo CD, Jenkins, Harness and similar), not built as native deployers (2026-11-25, John, recommendation taken) | ReleaseOS records and gates; it does not deploy |
| D61 | **Order for pulling out-of-v1 items forward: public API with signed webhooks first, then email delivery, then Jira write-back** (ServiceNow write-back and GitHub App follow). Each behind its own plan and tests (2026-11-25, John, recommendation taken) | Reverses "out of v1" only for these items, one at a time |
| D62 | **SOC 2 preparation waits unless a prospect requires it**; revisit when the first design partner is named (2026-11-25, John, recommendation taken) | Long lead time noted; first-year cost about $25k to $200k+ (third-party ranges) |
| D63 | **The CAB module is enabled by an "Enable CAB module" button with a confirmation dialog** (plan-controlled, audited), not a toggle switch, keeping `CLAUDE.md` rule 9 (2026-11-25, John, recommendation taken) | Scope in `docs/proposals/servicenow-comparison.md` section 11 |
| D64 | **Target customers are both** organisations that already run ServiceNow (integrate, write back later) and those that do not (CAB module) (2026-11-25, John) | Q-SAAS-2 |
| D65 | **Cross-browser gate (REOS-153):** Chrome stays the per-PR gate. Edge (Windows), Firefox and WebKit (macOS) run the full suite on every push to `main` and nightly, not on every PR (30 to 60 minutes each). A red cross-browser run on `main` is fixed like any other failure. Supersedes Q-102a (2026-11-29, John) | Q-XB-1 |
| D66 | **Self-hosted edition continues (REOS-193):** one codebase. Self-hosted stays on SQLite and keeps shipping; the SaaS adds Postgres and tenancy on the same code. Revisit after the Postgres port proves out (REOS-196 to 198) (2026-11-29, John) | Q-XB-1 |

## Rejected alternatives (do not reintroduce)

| Alternative | Why rejected |
|---|---|
| Buy Cutover / Digital.ai / Plutora | $1,850/mo starter to six figures/yr; none has sync health, DB-enforced lockout, or hydrated RTE comms |
| .NET 8 | EOL 10 Nov 2026 |
| Boolean `IsCertified` | Can't represent Failed, Waived, decertified |
| Lockout only in UI or service | Any other client bypasses it; triggers are the backstop |
| One `UserSessionState` row per user | Tabs overwrite each other's drafts |
| Stored rollup columns | Drift; compute in SQL |
| Calendar-day gate offsets | Land on weekends/holidays |
| Actuals written onto plan rows | Destroys the baseline |
| Inbound Jira/ServiceNow webhooks in v1 | Firewall + signature work; polling suffices |
| Write-back to ServiceNow in v1 | Makes this app a system of record for change |
| CSV "replace all" mode | Loses content |
| Toggles, checkboxes | Spec and UI rule (modals, pills and badges were allowed by D41 on 2026-10-23) |
| Pre-aggregated metric tables / nightly jobs | Unneeded at this volume |
| DuckDB | ~100 MB native package, no gain at ~100k rows |
| Headless Chromium PDFs | ~281 MB browser + OS deps |
| EPPlus | Commercial licence for business use |
| CsvHelper | No net10 target, no release since June 2025 |
| Recharts / Nivo / Observable Plot | No SVG export API, or 16–19 months without a release |
| Blazor | Thinner dense-grid ecosystem |
| Bundling SF Pro | Apple licence restricts it to Apple platforms |

## Open items — build to the provisional default

| # | Question | Provisional default (build this) | Config key | Needed by |
|---|---|---|---|---|
| 1 | Is this the Internal Release Management Platform (existing ~45-decision record) or a separate product? | Separate product. **Confirmed by John 2026-09-29: build as a new project.** | — | Before M0 |
| 2 | Deployer's revenue / public status (QuestPDF licence) | Code against QuestPDF; set `QuestPDF.Settings.License` from config; do not commit a licence choice. REOS-212: an administrator can also choose the tier on the Runtime settings screen (no default, confirmation that eligibility was checked, audited); `Pdf:QuestPdfLicense`, when set, still wins (Q-212) | `Pdf:QuestPdfLicense` | M7 |
| 3 | ServiceNow instance, tables, service account, auth | Build connector against `change_request` + `change_task` Table API, OAuth client-credentials with basic-auth fallback; integration tests use a recorded fake | `Connectors:ServiceNow:*` | M5 |
| 4 | Jira Cloud or DC; products ↔ Fix Versions? | Jira Cloud REST v3, API-token auth; products map to Fix Versions by `ProjectCode` + `VersionTag` | `Connectors:Jira:*` | M5 |
| 5 | Identity provider and group→role mapping | Generic OIDC (Entra ID shaped); roles from a configurable group-claim map; dev mode uses a fake login | `Auth:Oidc:*`, `Auth:RoleMap` | M0 |
| 6 | Windows Server or Linux container? | Support both servers; CI builds on Windows and macOS (see D31); file permissions documented for each | — | M0 |
| 7 | Internal SMTP relay? | No email in v1: in-app inbox + team Teams/Slack webhooks | `Notifications:Smtp:Enabled=false` | M4 |
| 8 | 7-year retention right? PDF/A needed? | 7 years; PDF/A off, spike QuestPDF PDF/A support in M7 and report | `Retention:AuditYears=7` | M7 |
| 9 | Should an open ServiceNow mismatch block Gated→Executing? | No. Mismatch is shown, never blocks | `Governance:BlockOnChgMismatch=false` | M5 |
| 10 | Default gates, classes and offsets | Code Freeze T-5 Standard (before Gated); QA Sign-off T-3 Standard (before Gated); Compliance Sign-off T-2 Compliance (before Executing); CAB Approval T-1 Compliance (before Executing) | seed template | M1 |
| 11 | Client communications application | Not integrated; `mailto:` and copy only | — | M6 |
| 12 | May ticket summaries contain customer/card data? | Assume yes: store keys, states and dates only, never summaries/descriptions | — | M5 |
| 13 | Holiday calendar source | Maintained in-app with CSV import (US federal holidays seeded for 2026–2027) | — | M1 |
| 14 | Can a gate with zero tasks certify? | Compliance-class gates need ≥1 task; Standard gates may be empty. Already in `schema.sql` as `trg_Gate_ComplianceNeedsTask` with tests; **confirmed by John 2026-09-29** | — (schema rule) | M1 |
| 15 | **Jira write-back (REOS-168, D61): Forge app or OAuth 2.0 (3LO) app?** Both can write issues; Data Center is out of scope. **Forge**: runs on Atlassian, nothing to host, but it is a per-site installed app with its own runtime, so a self-hosted ReleaseOS needs a second codebase (a Forge app that calls back into ReleaseOS), Forge's own quotas and a Marketplace-or-private-distribution step; it would make the SaaS edition and the self-hosted edition two products (against D66). **OAuth 3LO**: one app registration; ReleaseOS holds a refresh token per workspace's Jira site and calls `api.atlassian.com/ex/jira/{cloudId}`; works from a self-hosted or SaaS install with the same code. Cost: the app is a third-party app for Atlassian's rate limits (the story names Atlassian's 2026 points-based rate limits, which are per app and tenant; the exact point costs were not verified from Atlassian's current documentation in this session, so the code relies only on the documented 429 + `Retry-After` behaviour), and a public listing is subject to Marketplace/security review (also not verified); a private, non-listed 3LO app is assumed to need none, and each customer registers their own client id/secret | **OAuth 3LO**, one codebase for both editions (D66), credentials only in Data Protection (rule 11). Writes are off until a workspace's administrator turns on `JiraWritebackSettings.WriteEnabled`, and then queue for approval first (`RequireApproval` defaults to on); an API-token (Basic) credential also works for a site that cannot use 3LO. Rate limits: every write goes through one throttled client that honours `Retry-After` and backs off, never loops | `Connectors:Jira:Writeback:Auth` (`OAuth3LO` default, or `ApiToken`), `Connectors:Jira:Writeback:ClientId` (the secret comes from the environment, never from committed config), `Connectors:Jira:Writeback:Enabled` (host kill switch, default true). Revisit if a customer needs the Marketplace listing or Atlassian lowers the 3LO limits below the story's need. See Q-168 |

