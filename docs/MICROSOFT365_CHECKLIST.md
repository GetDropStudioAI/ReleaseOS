# Microsoft 365: manual proof against a real tenant (REOS-172)

Status: **not done.** The automated tests prove the behaviour against a recorded fake of Entra's token endpoint and Microsoft Graph (`tests/ReleaseMgmt.Infrastructure.Tests/RecordedMicrosoftGraph.cs`). This list is the human step that proves it against a **Microsoft 365 test tenant** (a Microsoft 365 Developer Program tenant is enough). Items marked **verify** are shapes the fake assumes from Microsoft's documentation that nobody has seen on the wire.

## 0. Before you start
- [ ] A test tenant; a **service account** (a user) with a mailbox, a member of a test team and its channel. Note the team id (`groupId` in the channel link) and the channel id (`19:...@thread.tacv2`, URL-decoded from the same link).
- [ ] In the service account's Outlook, a calendar named for the trial (or use its default calendar).
- [ ] **Entra admin centre > App registrations > New registration**, single tenant, Web redirect `https://<releaseos>/integrations`. API permissions: Microsoft Graph, **Delegated**: `Calendars.ReadWrite`, `ChannelMessage.Send`, `offline_access`. **Nothing else.** Create a client secret; note the directory id and client id.
- [ ] ReleaseOS with `App:PublicBaseUrl` set, a release with a deployment window, a freeze, and (CAB module on) a CAB meeting.

## 1. It is off by default
- [ ] Integrations > Microsoft 365 says write-back is off; "Connect", "Switch write-back on", "Post an announcement" and "Run a pass now" are disabled. In the calendar and the channel **nothing from ReleaseOS exists** and the service account's sign-in log shows no sign-in.

## 2. Connect (consent)
- [ ] Enter the ids, name the calendar and the channel, Save. Enter the client secret: the field empties; `GET /api/v1/connectors/Microsoft365/writeback` says `hasClientSecret: true` and shows no secret.
- [ ] **Connect Microsoft 365**: the dialog lists the three permissions. Microsoft's consent screen lists **exactly** those three (read the screen; **verify** the wording and that no mail permission is listed). Consent. You return to the Microsoft 365 tab, the status says *Connected*, and the address has no `code=`.
- [ ] For a directory where users cannot consent: open the `adminConsentUrl` from `GET .../oauth/authorize` as a Global Administrator; **verify** it grants the same three permissions for the directory.
- [ ] Add `Mail.Read` to the app registration and connect again: ReleaseOS **refuses** it (a sentence naming `Mail.Read`) and stores nothing. Remove it again. **verify** the `scope` Microsoft returns in the token answer lists what the fake lists (and in which form).

## 3. Calendar: create, approve, ICS parity
- [ ] Switch write-back on (the dialog says who sees the events). After a pass the table lists the release's target date, window, the freeze and the CAB meeting as *Waiting for approval*; the calendar still has nothing.
- [ ] Approve (the dialog names the calendar). After a pass each appears **once**, with the same title, times, place and notes as in the ICS feed (open `/api/v1/ics/<token>/all.ics` and compare). **verify** all-day events show on the right days (the end date is exclusive), timed events in the right zone, **no attendee** and **no invitation mail**.
- [ ] Open an event's properties: the extended property `ReleaseOSUid` equals the ICS UID. **verify** the `$filter` on `singleValueExtendedProperties` finds it (run three more passes: still one event each).

## 4. A moved date updates the event once (the story's acceptance case)
- [ ] Move the release's target date. A pass requeues **one** event (*Waiting for approval* when approval is required); approve; the **same** event moves, no second event appears. Run passes: nothing more is sent.
- [ ] Rename the release's title: the events' titles change after approval; **editing a field the event does not show requeues nothing**.
- [ ] Remove the freeze: its event disappears after approval. Cancel the CAB meeting: same. Delete an event by hand in Outlook: ReleaseOS does **not** recreate it; an Update for it shows *Failed* with a NotFound alert.
- [ ] Stop the app right after a create is sent (or block the answer), restart, run a pass: still **one** event (found by UID or refused by `transactionId`).

## 5. Teams
- [ ] Write an announcement about a release. The dialog names the channel. After approval the message appears **once**, with a title, the text, and an "Open in ReleaseOS" link that opens the release. **verify** the message needs no mention or `@` and posts as the service account. Run passes: no second post.
- [ ] Ask for an approval of a release to an environment (after write-back was switched on): a post "Approval requested: ..." appears (after approval) and says it is decided in ReleaseOS. An approval requested **before** write-back was switched on is not posted.
- [ ] Remove the service account from the channel: the next post fails; **verify** the status Microsoft answers (403) and that it raises an alert. Add it back and retry.

## 6. Throttling and revoked consent (each must show an alert on Sync health and arrive live)
- [ ] **Throttling** (if you can provoke it): *RateLimited*, rows wait for `Retry-After`. Note the headers and the numbers Graph really sends for one mailbox.
- [ ] **Revoked consent:** in Entra, delete the service account's grant (Enterprise applications > the app > Permissions) or reset its password / revoke its sessions. After the next pass: an **AuthFailed** alert, the status *Consent withdrawn*, a red notice, nothing written, queued items kept. **verify** the status and error Microsoft answers to the refresh (the fake answers 400 `invalid_grant`; this is the only signal ReleaseOS uses). Connect again: the alert resolves and writing resumes. Repeat with an **expired client secret**: the same, and the message names that cause.
- [ ] **Off means off:** switch write-back off, change a date, run a pass: Microsoft receives nothing.

## 7. Secrets
- [ ] Copy the SQLite file and search it (and the audit log, and Sync health) for the client secret and for a refresh token: **nothing**. The secrets are envelope files under `secrets/` for the tenant.
- [ ] Disconnect: the secret and the sign-in are gone, write-back is off.

## 8. Record
Date, who, tenant, what matched the fake and what did not (status codes, field names, the form of the scopes in the token answer, date formats, rate-limit numbers, whether the admin-consent address behaved). Summarise it in `docs/QUESTIONS.md` under Q-172.
