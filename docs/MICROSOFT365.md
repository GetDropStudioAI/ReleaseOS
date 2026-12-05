# Microsoft 365: Outlook calendar and Teams (REOS-172, D61, upgrade 032)

Release target dates, deployment windows, freezes and CAB meetings appear in **one shared Outlook calendar**; announcements and approval requests appear in **one Teams channel**, with deep links back. Approvals are decided in ReleaseOS, never in Teams. It is a destination only: nothing is read back, so a mismatch has nothing to block (D9), and no release or gate status is touched.

It is modelled on the Jira, ServiceNow and GitHub connectors: settings per workspace, **off by default**, **approval by default**, a ledger that is also the approval and retry queue, idempotent replays, failures raised as alerts and over SignalR, a recorded fake in the tests (no live calls).

## What the Entra app asks for (and why it is delegated)

| | |
|---|---|
| Permission type | **Delegated** (a service account the customer owns signs in once; ReleaseOS holds its refresh token) |
| Scopes, in this order | `offline_access`, `Calendars.ReadWrite`, `ChannelMessage.Send` |
| Application permissions | **None.** The client-credentials grant is never used |
| Never requested | any `Mail.*`, any `*.All`, directory, files, chat history, people. A consent that carries a scope outside the list (an administrator added `Mail.Read` to the registration) is **refused and nothing is stored**; a renewed sign-in that carries one is treated as withdrawn |
| Asserted by | `Microsoft365RulesTests` (the exact list, no application permission, no mail, no `.All`, no `.default`), `Microsoft365ApiTests` (the authorize address requests exactly the list), `Microsoft365Tests` (a consent with `Mail.Read` is refused; one missing `ChannelMessage.Send` is refused), `GET /api/v1/connectors/Microsoft365/writeback` (`app.delegatedScopes`) and the screen (the list is on the tab) |

**Why not application permissions:** Microsoft Graph does not allow an app-only token to post a Teams channel message outside migration, so channel posts are delegated by Microsoft's design. The same service account owns the shared calendar, so the calendar needs nothing wider than `Calendars.ReadWrite`. The account must be a member of the channel and own (or be delegated write access to) the calendar. The team and channel ids are typed by the administrator from the links Teams gives (`Team.ReadBasic.All` and `Channel.ReadBasic.All` would be two more scopes for a picker; not worth them).

**Per-tenant admin consent.** `GET /connectors/Microsoft365/oauth/authorize` returns two addresses: the sign-in-and-consent address (`/oauth2/v2.0/authorize`, `prompt=consent`) and the **admin-consent** address (`/v2.0/adminconsent`) for a directory where users may not consent: a Global Administrator grants the three permissions once for the directory. Each customer registers their own app in their own directory (a single-tenant registration, one codebase for both editions, D66); the registered web redirect address is `<your ReleaseOS address>/integrations`.

## Set-up (an administrator: RTE or Release Manager)

1. In **Microsoft Entra admin centre > App registrations > New registration** (single tenant). Redirect URI: Web, `https://<releaseos>/integrations`. Add the three delegated permissions (Microsoft Graph) and nothing else. Create a client secret. Copy the directory (tenant) id and the application (client) id.
2. **Integrations > Microsoft 365**: enter the directory id and client id, name the calendar (a label people know it by) and, if posting, the team id, channel id and channel label; **Save settings**. Enter the client secret (write-only). It is stored in the **per-tenant secrets store** (`docs/TENANT_SECRETS_DESIGN.md`), envelope-encrypted under the tenant's key: never in SQLite, configuration, an audit row or a log.
3. **Connect Microsoft 365** (a dialog asks first and lists the three permissions). Sign in as the service account and consent. Microsoft sends you back to `/integrations?code=...&state=...`; the page finishes the connection (the state is a protected, 10-minute token that names you and the workspace) and takes the code out of the address.
4. **Switch write-back on** (a dialog asks first and says who sees what). The first pass queues the events; **Approve** them (a dialog states who gets them); the next pass sends them. Back up `secrets/` with the rest of `secrets/` (runbook section 7); after a restore without it, enter the secret and connect again.

## What is written, and what the ICS feed has to do with it

The Outlook events **are the ICS feed's events** (`Microsoft365Planner` reads the all-trains feed's own text): the same UID, title (`<workspace> · <release>: deployment window`), times, place, notes and release type, so a calendar subscribed to the feed and the Outlook calendar agree (`The_outlook_events_say_what_the_ics_feed_says` compares them event by event). Four kinds are written: a release's **target date**, its **deployment window**, **freezes and chill windows**, **CAB meetings** (only while the CAB module is on). Gates, milestones, client dates and runbook steps stay ICS-only. The feeds remain the fallback and the feed itself is unchanged.

- The UID is written to the event as a single-value extended property **and** as the create's `transactionId`: a Create whose answer was lost finds the event by its UID instead of making a second.
- A **moved date is an Update of the same event** (a PATCH by its Graph id), never a second event. The ICS `SEQUENCE` (which counts every edit of a release) is *not* part of what is compared, so editing an unrelated field does not requeue the calendar.
- A removed freeze or a cancelled CAB meeting is **deleted** from Outlook (the feed keeps a cancelled meeting as `STATUS:CANCELLED`; Outlook gets it removed). A subject that vanishes before its event was made is dropped without a call. An event a person deleted in Outlook is not recreated.
- Events have **no attendees**, so Outlook mails nobody. Who sees an event is whoever can see the calendar; every confirmation says so by the calendar's own label.
- **Teams posts**: an announcement is written by a person (title, text, optional release with a deep link); an **approval request** is queued for each approval requested *since write-back was switched on* (an older one is not posted; one decided before it was posted is dropped). The body says the approval is decided in ReleaseOS. All text is HTML-encoded; a link is only http or https. A post is made **once**.

## Idempotency, approval and the ledger (`Microsoft365Items`)

One row per event or post: `Pending` (waits for a person) → `Approved` (to be sent; retried with `NextAttemptAt`) → `Applied`, or `Failed` (a person can retry). `DesiredHash` is the hash of what Microsoft should hold; `AppliedHash` what it was last given. A write already applied is never sent again: a replay sends **nothing, not even a read** (`A_replay_changes_nothing`). Changing what should be held (a moved date) requeues the row: Pending again when approval is required. Every state change writes an audit row in the same transaction. Database triggers back the service up (15 of them: workspace and tenant boundary, identity fixed, closed is final, approval when required, sent only after approved, not without consent, not to a target that is off, not while write-back is off).

**A post cannot be read back** (that would need `ChannelMessage.Read.All`), so a post is marked `Sending` before the request. If the process dies, or the answer is an error that does not say the post was refused, the row ends **Failed** with "it may have been made: look in the channel, then retry only if it is not there" and an alert. The system never posts twice by itself.

## Throttling, failures and alerts

- A **token bucket** (`Connectors:Microsoft365:Burst` 8, `RequestsPerSecond` 4) spends tokens before each Graph request, on the injected clock. A **429** is honoured on top of it: the item is held until `Retry-After` (at least the doubling backoff, at most an hour), the pass pauses, one **RateLimited** alert is raised, and the next clean pass resolves it.
- A **revoked consent** (Microsoft refuses the refresh token: consent withdrawn, account disabled, password reset, app secret expired): `ConsentStatus` becomes **Revoked**, every write stops (the database refuses it too), one **AuthFailed** alert is raised with the live push, queued items keep their place, the screen shows a red notice and **Connect again**. Connecting again resolves the alert and writing resumes. This is the story's acceptance case (`A_withdrawn_consent_raises_an_alert_...`).
- Unreachable Microsoft: **Unreachable**; a value Microsoft refuses (400, 409, 422): **Mismatch**, the item is Failed (a person can retry); an event that no longer exists when updated: **NotFound**, Failed. Alerts are filed under the existing **SyncEngine** source (Q-172b), one per connector (`m365:connector`) or per item, never carry a URL, token or body.
- A pass that throws is a host-wide `SyncEngine/Stalled` alert (`microsoft365-writeback`); a clean pass resolves it.

## Operating it

| Key | Default | Meaning |
|---|---|---|
| `Connectors:Microsoft365:Writeback:Enabled` | `true` | The host kill switch: `false` stops every write in every workspace whatever a workspace's setting says |
| `Connectors:Microsoft365:Writeback:IntervalSeconds` | 30 | The pass |
| `Connectors:Microsoft365:Writeback:MaxAttempts` | 5 | Tries before a write is Failed |
| `Connectors:Microsoft365:Burst` / `RequestsPerSecond` | 8 / 4 | The token bucket in front of Graph |
| `Connectors:Microsoft365:SendingGraceMinutes` | 10 | How long a post may stay `Sending` before it is taken to be lost |
| `Connectors:Microsoft365:GraphBaseUrl` / `LoginBaseUrl` | `https://graph.microsoft.com/v1.0` / `https://login.microsoftonline.com` | Override for a sovereign cloud or a test double; held to the connector URL rules (`Sync:AllowedHosts`) |
| `Jobs:Queue:Microsoft365` | `false` | Run the pass on the durable queue (`m365.pass`, one job per interval slot for the default tenant, ceiling one) instead of the in-process loop; the loop then does not start. At-least-once is harmless: the pass is idempotent. See `docs/JOB_QUEUE.md` |

Routes (`/api/v1`): `GET|PUT /connectors/Microsoft365/writeback` (settings and state; PUT is `If-Match`), `PUT|DELETE /connectors/Microsoft365/writeback/credentials` (the client secret; DELETE disconnects: removes secret and sign-in, switches write-back off), `GET /connectors/Microsoft365/oauth/authorize`, `POST /connectors/Microsoft365/oauth:exchange`, `GET /microsoft365-items`, `POST /microsoft365-items:announce|:approve`, `POST /microsoft365-items/{id}:retry`, `POST /connectors/Microsoft365/writeback:run`. Reads are every role; changes are Admin (RTE and Release Manager). Nothing returns a credential. One workspace's settings, items and sign-in are invisible to every other (`WorkspaceIsolationTests`).

## AppSource prerequisites (recorded, nothing built)

What Microsoft requires before a listing; check the current Partner Center documentation before acting (not verified from Microsoft's site in this session):

| Prerequisite | Notes |
|---|---|
| A **Partner Center** account enrolled in the commercial marketplace programme | the publisher of record |
| **Publisher verification** (a verified Microsoft Partner Network ID attached to the app registration) | shows the verified-publisher badge on the consent screen; without it, many organisations block user consent |
| An **Entra SSO** app that works multi-tenant with **minimal consent** | ReleaseOS asks for three delegated scopes and no `.All`; the registration would become multi-tenant (a Microsoft-owned `client_id` per publisher, not per customer) |
| A privacy statement, terms, a support address and a tested sign-in flow | the product has `docs/SECURITY_REVIEW.md` and `docs/SECURITY_SCAN.md` as evidence |
| A **technical certification / review** for a Teams or Microsoft 365 app | not started |

Not decided: whether to list at all (the per-customer registration described above needs no listing), and how a single multi-tenant registration would hold per-tenant client secrets (today each tenant holds its own, which a multi-tenant registration would replace with one publisher secret in the host's store).

## Not proven here (human steps)

Every test runs against a recorded fake of Entra's token endpoint and Microsoft Graph (`RecordedMicrosoftGraph`); none talks to Microsoft. The trial against a real Microsoft 365 tenant is `docs/MICROSOFT365_CHECKLIST.md`.
