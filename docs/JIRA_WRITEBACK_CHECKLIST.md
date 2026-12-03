# Jira write-back: manual proof against a real Jira Cloud site (REOS-168)

Status: **not done**. The automated tests prove the behaviour against a recorded fake Jira. This list is the human step that proves it against one real site. Use a **test project** and a **test release**, not production data. About one hour.

Why it matters: the fake follows Atlassian's documented response shapes; only a real site proves the OAuth consent, the scopes, the fix-version rule, the issue property, the comment format and the 429 behaviour. Record what you saw at the bottom.

## 0. Before you start
- [ ] A Jira Cloud site and a test project (for example `RTEST`) where you can create issues and versions.
- [ ] In the Atlassian developer console, an **OAuth 2.0 (3LO)** app with the scopes `read:jira-work`, `write:jira-work` and `offline_access`, and the callback URL of your ReleaseOS (`https://<your host>/…`, whatever page will call `oauth:exchange`). Note its client id and secret.
- [ ] ReleaseOS with `App:PublicBaseUrl` set (the comment links back) and these settings (the secret as an environment variable, **never** in a committed file):
  `Connectors__Jira__Writeback__ClientId`, `Connectors__Jira__Writeback__ClientSecret`; `Connectors:Jira:Writeback:Auth` stays `OAuth3LO` (or `ApiToken` to test that mode instead).
- [ ] The Jira connector configured and tested (`PUT /api/v1/connectors/Jira`, base URL `https://<site>.atlassian.net`, API-token credentials, `POST /api/v1/connectors/Jira:test` is OK).
- [ ] Two issues in the test project (`RTEST-1`, `RTEST-2`), a version `4.5.0` in the project, and in ReleaseOS a release in a product version named `4.5.0` (a release type is needed) with both issues linked (`POST /api/v1/trains/{id}/links`, `sourceSystem` `Jira`, `entityType` `Train`).

## 1. It is off by default
- [ ] `GET /api/v1/connectors/Jira/writeback` says `writeEnabled: false`, `requireApproval: true`.
- [ ] Wait 2 minutes, or `POST /api/v1/connectors/Jira/writeback:run` as an admin. **Both issues in Jira are unchanged** (no property, no comment, no fix version). `GET /api/v1/jira-writebacks` is empty.

## 2. Connect (OAuth 3LO)
- [ ] `GET /api/v1/connectors/Jira/oauth/authorize?redirectUri=<your callback>` returns a `url`. Open it as the admin who asked; consent to the right site.
- [ ] Atlassian redirects to your callback with `code` and `state`. `POST /api/v1/connectors/Jira/oauth:exchange` with `{code, redirectUri, state, siteUrl}` answers 200.
- [ ] `GET …/writeback` shows `hasWriteCredentials: true`. The audit trail shows `ConnectorCredentials` / `JiraWrite` / `Connected` with the kind and cloud id and **no token**.
- [ ] Start the consent as one admin and send the exchange as another: it is refused (422, "someone else").

## 3. Opt in, approval first
- [ ] `PUT …/writeback {"writeEnabled": true}` (a confirmation, as the screen will do). Audit shows `JiraWritebackSettings` Create/Update.
- [ ] Run a pass. `GET /api/v1/jira-writebacks` shows six rows `Pending` (status, fix version and comment for two issues). **Jira is still unchanged.**
- [ ] `POST /api/v1/jira-writebacks:approve {}`; run a pass.

## 4. What Jira now holds
For each issue:
- [ ] A **comment** "ReleaseOS: release RLS-n "title" is now <status>. <link>" ending with `ReleaseOS ref …`; the link opens the release.
- [ ] The **fix version** 4.5.0 is on the issue.
- [ ] The **issue property** is there: `GET /rest/api/3/issue/RTEST-1/properties/releaseos.release` returns `{"source":"ReleaseOS","releaseKey":…,"status":…}`.
- [ ] `GET /api/v1/jira-writebacks` shows six rows `Applied`, `upToDate: true`; the audit trail has six `Applied` rows and no secret.

## 5. Once, and a replay changes nothing
- [ ] Run three more passes. **No** new comment, property change or request in Jira's audit log.
- [ ] Move the release one step in ReleaseOS (for example Planning to Gated through the normal screen). After the next pass each issue has exactly **one** new comment and the property shows the new status; the fix version is not sent again. (Approve first unless you switched approval off.)
- [ ] Restart ReleaseOS and run a pass: still nothing new.

## 6. Failure paths (each must show an alert on the Alerts screen and arrive live)
- [ ] **Unknown fix version:** rename the release's product version to one that does not exist in Jira, move the release, approve. That row is `Failed` with a `Mismatch` alert and a message with the status class only (no response body). Create the version in Jira, `POST /api/v1/jira-writebacks/{id}:retry`, it becomes `Applied` and the alert resolves.
- [ ] **Revoked token:** in the Atlassian account (Connected apps) revoke ReleaseOS's access. The next pass raises `AuthFailed` ("connect Jira again"), nothing is marked applied, rows stay `Approved`. Connect again (section 2); the held rows go out within the pause (15 minutes at most) and the alert resolves.
- [ ] **Rate limit (if you can provoke it):** a burst of writes (many issues) until Jira answers 429. A `RateLimited` alert appears, the rows wait for `Retry-After`, then go out. Note the response headers Atlassian actually sends (`Retry-After`, any `X-RateLimit-*`/`RateLimit-*`).
- [ ] **Off means off:** `PUT …/writeback {"writeEnabled": false}`, move the release, run a pass. Jira receives **nothing** and no rows are queued. Turn it on again and a pass queues the current state only.

## 7. Inbound webhook
- [ ] In ReleaseOS create a receiver with source `Jira` (`POST /api/v1/inbound-webhooks`) and keep its secret.
- [ ] In Jira (System > WebHooks) register `https://<your host>/api/inbound/v1/<id>` with that secret, events *Issue: created, updated*.
- [ ] Change the status of `RTEST-1` in Jira. Within seconds the link's `lastSyncedStatus` in ReleaseOS changes (`GET /api/v1/trains/{id}/links`), with one `ExternalLink` / `Synced` audit row, **without** waiting for the 5-minute poll.
- [ ] The Jira delivery shows 200 in Jira's webhook log. Resend the same delivery from Jira: answered 200 `duplicate`, nothing changes.
- [ ] Note which headers Jira really sends (`X-Hub-Signature`, `X-Atlassian-Webhook-Identifier`); if either differs from `docs/WEBHOOKS.md`, that is a bug to fix.

## 8. Record
Date, who, Jira site type, what matched the fake, what did not (headers, status codes, response shapes, scopes that were needed), and any rate-limit numbers seen. Put a summary in `docs/QUESTIONS.md` under Q-168 and update open item 15 in `docs/DECISIONS.md` if the Forge/3LO decision should change.
