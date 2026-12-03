# Email delivery (REOS-167, D61)

Approvals and escalations can reach people by email. It is **off by default**: with the flag off nothing is queued, nothing is sent and nothing is reported.

## Turn it on

Configuration (environment variables use `__` for `:`; none of these is a secret):

| Key | Default | Meaning |
|---|---|---|
| `Notifications:Smtp:Enabled` | `false` | The switch. |
| `Notifications:Email:Provider` | `Smtp` | `Smtp` or `SendGrid`. |
| `Notifications:Email:From:Address` | (required) | One plain address, e.g. `releaseos@example.com`. |
| `Notifications:Email:From:Name` | `ReleaseOS` | |
| `Notifications:Email:Smtp:Host` / `Port` | (required) / `587` | |
| `Notifications:Email:Smtp:Security` | `StartTls` | `StartTls` or `None`. Implicit TLS (port 465) is not supported. `None` with a user name is accepted only for a local relay. |
| `Notifications:Email:Smtp:UserName` | none | Set it if the relay needs a login; then store the password (below). |
| `Notifications:Email:ApiBase` | `https://api.sendgrid.com` | SendGrid only; https. |
| `Notifications:Email:MaxAttempts` | `6` | Attempts before a message is given up on. |
| `Notifications:Email:BackoffBaseSeconds` / `BackoffCapSeconds` | `60` / `21600` | Wait doubles from the base up to the cap. |
| `Notifications:Email:RetentionDays` | `90` | Finished messages are removed after this. |
| `Notifications:Email:DigestHourUtc` | `7` | The daily digest goes out after this hour (UTC). |
| `Notifications:Email:CredentialsDirectory` | `data/email` | Where the encrypted credential files live (back it up with the Data Protection key ring). |
| `App:PublicBaseUrl` | unset | Without it mail has no link (D52). |

An enabled configuration that cannot work stops the start with the reason.

**Credentials** (the SMTP password or the SendGrid API key) are never in configuration: store them on **Integrations > Email > Provider credential** (RTE or Release Manager). They are encrypted with ASP.NET Data Protection, never shown again, never in SQLite or an audit row (CLAUDE.md rule 11, D12).

## Who gets what

Four kinds are mailed: approval requested, decision made, escalation level 1, escalation level 2. Each person chooses, under **Notification settings** (from the Inbox, or Jump to), for email: Off, Immediately or In the daily digest; and for the team webhook: Off or Immediately. The inbox always has everything. The default with no choice made is email immediately.

A message holds **structure only**: the workspace, the release key, the kind of notification, a time (UTC, with the host's display zone beside it) and a link. Never ticket text, notes, release titles or customer data (D12).

### CAB meeting invitations (REOS-178)

An invitation to a CAB meeting, a change of it and its cancellation are one more kind of mail (`CabInvitation`). They follow the Email channel being on (there is no per-person choice for them), carry the meeting's time in UTC with the local time beside it and **no title**, and come with an iCalendar file (`METHOD:REQUEST`, or `METHOD:CANCEL`) built when the message is sent, so it is always the meeting as it is then. The file's UID is the one the calendar and the ICS feeds use, so the event shows once. A recurring series is one mail whose file holds every planned meeting. Answers are given in ReleaseOS, not by replying. See Q-178a.

### The executive weekly digest (REOS-214)

A short, readable report of where the releases stand, mailed once a week to the executive and leadership team. It is **opt-in per workspace** and off by default: configure it under **Integrations > Executive digest** (RTE and Release Manager). It needs the Email channel on **and** `App:PublicBaseUrl` set (the portfolio link and every recipient's unsubscribe link are absolute addresses); the screen says in words when either is missing and offers no send.

| Key | Default | Meaning |
|---|---|---|
| `Notifications:ExecDigest:MaxAttempts` | `3` | Builds of one digest before it is given up on (and alerted). |
| `Notifications:ExecDigest:RetryMinutes` | `5` | The wait before a retry; it doubles each time. |
| `Notifications:ExecDigest:LeaseMinutes` | `10` | How long a host that claimed a digest keeps it; after that any host may take it over. |
| `Notifications:ExecDigest:CatchUpHours` | `12` | A scheduled digest not started within this long of its time is recorded as missed (and alerted), never sent late. |
| `Notifications:ExecDigest:PollSeconds` | `30` | How often the clock looks. |
| `Notifications:ExecDigest:Worker:Enabled` | `true` | `false` for tests that drive it with a frozen clock. |

* **Content** (one screen, plain words, all times UTC): releases in flight with On track, At risk and Off track and the change since the last digest; per release due in the next 30 days its name, target date, status, health (a word and a shape, never colour alone), the one reason in a sentence and its owner; gates (passed this week, due next week, overdue, waivers granted); milestones (hit, slipped by days, due next week); delivery health (change failure rate, rollbacks and deployments against the four weeks before); decisions needed; a link to the live portfolio. **Health is the release risk score (REOS-187) in three words**, never a new score; every figure comes from an existing definition (the overview's attention list, analytics M10 and M23) and one that cannot be computed is a dash with the reason, never zero. Questions and calls: Q-214.
* **Who may read what.** The digest reads only what its sender can read: this workspace, or every workspace the sender belongs to when it is built. The sender is the person who last saved or switched on the settings (for the schedule), or the person who asks for a preview, a test or a send now.
* **The schedule** is a day and a time in a chosen zone (default Monday 08:00, the host's display zone). It fires **exactly once** across a restart or two hosts: a claim row with a unique key per period decides who builds it, a lease lets another host take over from one that died, and every recipient's message has a dedup key. Switching the digest on does not send the time that has already passed.
* **Delivery** is the email feature's own: each recipient's copy is an ordinary outbox row (category `ExecDigest`), so retries with backoff, hard bounces, the suppression list and the per-address alerts apply. A digest that cannot be *built* is retried (3 attempts, doubling waits) and then given up on; every failure raises one `Notifications/DeliveryFailed` alert (and its live push) that resolves on the next success.
* **Preview equals what is sent.** The preview, the stored copy and every message come from the same render. A recipient's copy differs only where its own unsubscribe address is; the SHA-256 in the preview, the log and the audit row is of the stored copy (which carries a placeholder address there).
* **Unsubscribe.** Every copy has a signed link (Data Protection; nothing secret in the database). Opening it asks; pressing Unsubscribe does it, so a mail scanner that opens links unsubscribes nobody. The recipient row is kept (so an administrator does not add them again by mistake: the API says so).
* **Audit and copy.** Every send writes an audit row (who asked, the scope, the workspaces read, every recipient and the body's SHA-256) in the same transaction as the log row, and the copy is kept on the send (Integrations > Executive digest > Send log > Show copy).
* **Nothing to report** (no release in flight and nothing happened this week) is recorded as such and not mailed to the team; a test to yourself is still sent so you can see it.

## Delivery, retries, bounces

* The sender picks up queued mail every few seconds and sends it, retrying a temporary failure with growing waits and giving up after the last attempt (`DeadLetter`).
* A provider that says the recipient can never be reached (a hard bounce) puts the address on the **suppression list** at once; nothing more is mailed to it from that workspace until an administrator removes the entry.
* An undeliverable address or a message given up on raises **one alert per address** on Sync health (`Notifications/DeliveryFailed`); it resolves when a later send to the address succeeds or the suppression is lifted.
* Every message is a row in the send log (Integrations > Email) with its state, attempts and last error; every way a message ends is an audit row.

### Bounce and complaint events from the provider

For bounces that arrive after the provider accepted a message, make an **events secret** on the Email tab (shown once) and have the provider, or a small relay, `POST /api/v1/email/events` with the JSON body

```json
{ "type": "bounce", "address": "person@example.com", "messageId": "…", "reason": "550 mailbox unavailable" }
```

(`type` is `bounce` or `complaint`; `messageId` is the id the provider returned when it accepted the message, `address` is used when it is absent). Sign it like a webhook: `X-ReleaseOS-Timestamp` (Unix seconds, within 5 minutes), `X-ReleaseOS-Delivery` (a unique id) and `X-ReleaseOS-Signature: v1=hex(HMAC-SHA256(secret, "{timestamp}.{id}.{body}"))`. Answers: 202 `{matched}`, 401 bad or stale signature, 404 no events secret yet, 422 malformed.

## Operating notes

* Upgrade script: `db/upgrades/019_email_delivery.sql` (see `RUNBOOK_OPERATIONS.md` section 8). The tables start empty.
* If the Data Protection key ring changes, the stored credential reads as absent: store it again.
* Tests send no mail: a fake provider, a loopback fake SMTP server and a stub HTTP handler.
