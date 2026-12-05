# Slack app (REOS-173)

Governance in chat without weakening the audit trail. A workspace connects **its own Slack app**; ReleaseOS can then post announcements, a release's status and approval prompts to two channels you choose, answer `/releaseos status`, and take an **Approve** or **Reject** button press. The screen is **Management → Integrations → Slack** (Release Train Engineers and Release Managers; a Viewer or Governance Officer does not see it and the API answers 403).

**The rule that matters: a button in Slack is never a status write, and the Slack message is never the record.** A button calls the same domain service the web app calls (`ApprovalService.DecideAsync`, `ChangeRequestService.DecideAsync`), as the ReleaseOS person the Slack user maps to. Every rule holds exactly as in the web app, because it is the web app's code: only an eligible person decides a seat; nobody decides what they requested (separation of duties); the policy checks (every gate certified or waived, an open window) must pass; a change cannot be approved by its requester; a rejection and a request for changes need their reason; approving over a conflict needs a reason. A refusal is told to the person in Slack in the web app's own words, and nothing changes. Gates are **never** certified from Slack: the only four button ids ReleaseOS puts on its messages are honoured, and anything else is refused and recorded.

## Opt-in at every step

1. **The host**: `Slack:Enabled` (default `false`). While it is off the receiver answers 404, no Slack job runs and the screen says so.
2. **The workspace**: a connection starts **Disabled**. A Disabled (or Revoked) connection sends nothing, answers no command or button (it says "turned off" and records nothing), and a database rule (`trg_Slack_SendNeedsActiveConnection`) refuses to queue a message for it. Slack's own URL check (`url_verification`) is still answered while Disabled, so an administrator can prove the addresses before turning it on.
3. **Every post asks first**: the API refuses (422 `SlackConfirmationRequired`, naming the channel) until the call carries the id of the channel the person confirmed; the screen shows a confirmation dialog stating the channel and the workspace. Turning Slack on or off, replacing the credentials, revoking the connection and revoking a person's link ask too.

## Setting it up

1. Create a Slack app for your workspace (api.slack.com/apps, from scratch).
2. **OAuth & Permissions**: add the bot scopes `chat:write`, `commands`, `users:read`, `users:read.email`; install the app to your workspace; copy the **Bot User OAuth Token** (`xoxb-…`). No scope reads messages, channel history or files.
3. **Basic Information**: copy the **Signing Secret**.
4. In ReleaseOS (Integrations → Slack) paste both. ReleaseOS asks Slack (`auth.test`) who the token belongs to and records the Slack workspace and bot user. They are **write-only**: kept as one envelope file under your organisation's own data key (`{Sync:Credentials:Directory}/slack/{workspace}/{connection id}.cred`, secret name `slack:{connection id}`, REOS-202), never in SQLite, configuration, an audit row, a log or an answer.
5. Back in the Slack app, using the three addresses the screen shows (they carry the connection id, which is not a secret): **Slash Commands** → `/releaseos` (Commands address); **Interactivity** on (Interactions address); **Event Subscriptions** (Events address), subscribe to `app_uninstalled` and `tokens_revoked`.
6. Invite the bot to the channels you will use, enter their ids (C… or G…) and names under Channels, then **Turn Slack on**.

## What Slack sends, and what is checked

Every request to `POST /api/slack/v1/{connectionId}/{events|commands|interactions}` is verified in this order (the same shape as the inbound webhook receiver, `docs/WEBHOOKS.md`): the address is not blocked for repeated failures; the connection exists and is not revoked; the **signature** (`v0=` HMAC-SHA256 of `v0:{timestamp}:{raw body}` with the signing secret, compared in constant time); then the **replay window** (default 5 minutes, `Slack:ToleranceSeconds`), judged only after the MAC matches. A forged or unsigned request is 401 with one answer for every cause; each kind raises one deduplicated `Webhook/AuthFailed` alert whose count rises, and a bounded number of audit rows (never one per request, never the body or the signature). A request from a Slack workspace other than the connected one is refused (`SlackTeamMismatch`).

**De-duplication:** the Slack id of the request (`event_id` for events, `trigger_id` for commands and buttons) is the key of a `SlackEvents` row. A retry (Slack retries events) is answered 200 and dropped with its `DuplicateCount` raised; the same id with another body is 409. A repeated button press is also refused by the service itself (a seat is decided once).

## Who is who

A Slack user is matched to a ReleaseOS person **by the email Slack reports** (needs `users:read.email`) against an active member of the workspace, the first time they use a command or button; that makes a `SlackUserLinks` row (audited). Anyone else is refused in words and nothing changes: no ReleaseOS member with that email, no email from Slack, a bot or deleted account. An administrator can **revoke** a link (final: the person is refused until an administrator links them again) or **link** a Slack member id to a person by hand. A person whose ReleaseOS account is no longer an active member is refused. The Slack workspace's email is trusted as Slack verified it: if your Slack allows members to set unverified addresses, link people by hand and revoke the automatic matching by revoking links.

## The audit trail

Every decision from Slack writes the **same audit rows as the web** (`ApprovalDecision/Approve`, `Approval/Approved`, `ChangeRequest/Decide`…) with the mapped person as the actor, and the row's after-image carries `_via.slack = {connectionId, teamId, slackUserId, action}` (the way an API token's calls carry `_via`). A `SlackEvent` row and its audit row record each request: who in Slack, what, as whom, and the outcome or the refusal in words.

## Posting

`POST /api/v1/slack/messages` (RTE, Release Manager) queues a `SlackMessages` row with its audit row in one transaction and enqueues one `slack.send` job (idempotent on the message id; the durable queue, `docs/JOB_QUEUE.md`). The handler posts once; a restart, a retry or a second host never posts it twice.

* **Announcement**: text you write, made safe for Slack's control sequences (`<!channel>`, links and `@` mentions are shown as typed, never acted on; links are not unfurled).
* **Release status**: built by ReleaseOS from the release (key, title, status, risk, target date, gates certified or waived, what is open); the text you send, if any, is ignored.
* **Approval prompt**: a message about one approval or one change waiting for a decision, with the buttons **Approve** / **Request changes** (approval) or **Approve** / **Reject** (change). Buttons are labelled; nothing depends on colour. Buttons that need words (a reason or a note) open a Slack form; the web app's refusal is shown inside the form.
* A rate limit (HTTP 429) is retried after at least Slack's `Retry-After`; a bad token or a channel the bot cannot reach is permanent and raises an alert (`Notifications/AuthFailed` or `NotFound`, with the live push) that resolves itself on the next success; a dead letter marks the message Failed and raises the queue's own alert. A dead letter requeued from Integrations → Background jobs posts the message and marks it Sent.

## `/releaseos status`

`/releaseos status` lists up to ten open releases (key, title, status, risk, target date, gates certified or waived, what is open); `/releaseos status R26.10` shows the one with that key or a title containing the text. Read-only, any role, but only for a mapped person; times are dates or UTC and say so.

## Rate limits and the Marketplace

ReleaseOS makes few, small calls: `chat.postMessage` (about one message a second per channel is allowed; a workspace posting a few announcements a day is far below it), `users.info` once per new person, `views.open` per form, `auth.test` when credentials are saved or Slack is turned on. None of these is among the methods Slack restricts for apps that are not listed in the Slack Marketplace (the history and replies methods, which ReleaseOS never calls). Prerequisites for a Marketplace listing, recorded for whoever does it (check Slack's current requirements first; they change): a distributed app with the **OAuth v2 install flow** (client id and secret, a public HTTPS redirect URL, state checking) which this build does **not** have (see below), a security review, public privacy-policy and support URLs, an app description and icon, least-privilege scopes (the four above), and request URLs that answer the signature check within three seconds.

## Operator settings

| Key | Default | Meaning |
|---|---|---|
| `Slack:Enabled` | `false` | The host's opt-in. Also turns the job queue's worker on by default (`Jobs:Worker:Enabled` overrides). |
| `Slack:ApiBaseUrl` | `https://slack.com/api/` | The Web API. A test points a fake at it; production leaves it. |
| `Slack:ResponseHosts` | `hooks.slack.com` | The only hosts a `response_url` may name. |
| `Slack:ToleranceSeconds` | `300` | The replay window (30 to 3,600). |
| `Slack:MaxBodyBytes` | `262144` | Larger requests are 413, unread. |

The connection's own credentials directory is `Sync:Credentials:Directory`; keep it with the rest of the credentials directory (`docs/RUNBOOK_OPERATIONS.md`: it is not part of the database backup, and is useless without the key ring and the tenant's KMS key). A data-key rotation re-seals the Slack credentials with the sweep (`POST /tenant-secrets/keys:sweep`).

## A human trial in a real Slack workspace (not done, and cannot be by a test)

No test opens a socket: every Slack call in the suite is a recorded fake (`FakeSlackWebApi`, and `SlackWebApiTests` against recorded HTTP answers). Before relying on it, someone should, in a throwaway Slack workspace:

1. Create the app from the steps above and store the credentials; confirm `auth.test` accepts the token and the screen shows the right Slack workspace.
2. Prove the three addresses with Slack (the Events URL shows Verified), over the real public HTTPS name.
3. Run `/releaseos status` as a person whose Slack email is a ReleaseOS member, and as one whose is not (refused, in words).
4. Post an announcement (the dialog names the channel; `<!channel>` does not ping) and a release status; post an approval prompt and press **Approve** as an eligible person, then as the requester (refused), then as a Viewer (refused); press **Request changes** and send the form empty (refused inside the form) and with a note.
5. Approve a CAB change that has a conflict (the form asks for a reason and shows the conflict) and one that has none.
6. Confirm Slack's 3-second limit holds on the real host (the first press of a new person makes one extra Slack call).
7. Remove the app in Slack and confirm the connection becomes Revoked and the credentials are gone.
8. Watch the rate behaviour with a burst of announcements to one channel.

## Not built

* **The OAuth v2 distributed install** (an "Add to Slack" button, client id and secret, the redirect, `state`): the administrator pastes the bot token and signing secret of an app they own. Needed for a Marketplace listing and for installs by people who are not the app's owner.
* **Prompts posted automatically** when an approval is requested (a person posts the prompt for now); direct messages; thread replies; updating the original message after a decision (the person is told in an ephemeral reply; the web app is the record); Enterprise Grid orgs; scheduled Slack messages.
* **Per-user notification preferences for Slack**, and email-style quiet hours.
