# ServiceNow write-back: manual proof against a real developer instance (REOS-169)

Status: **not done.** The automated tests prove the behaviour against a recorded fake of the Change Management REST API (`sn_chg_rest`, `tests/ReleaseMgmt.Infrastructure.Tests/RecordedServiceNow.cs`). This list is the human step that proves it against one real instance. Use a **personal developer instance** (developer.servicenow.com) and a **test release**. About one hour. The fake follows the documented response shapes; only a real instance proves the points marked **verify**.

## 0. Before you start
- [ ] A developer instance with the Change Management application, and its base URL (`https://<name>.service-now.com`).
- [ ] In the instance, **System OAuth > Application Registry > Create an OAuth API endpoint for external clients**: note the client id and secret; enable the **client credentials** grant (needs a recent release; **verify** the release and the user the grant runs as, which needs the `sn_change_write` role).
- [ ] A change model: copy the **sys_id** of one record in `chg_model` (for example Normal). For a standard change, the sys_id of a standard change template.
- [ ] ReleaseOS with `App:PublicBaseUrl` set, the ServiceNow connector configured (`PUT /api/v1/connectors/ServiceNow`, base URL as above; add the instance to `Sync:AllowedHosts` if it is not `*.service-now.com`), and a release (not Complete, not Aborted) with a gate named `CAB`.

## 1. It is off by default
- [ ] Integrations > ServiceNow says write-back is off. "Ask for a change request" and "Switch write-back on" are disabled. In the instance **no change request exists** and the System Log shows no request from ReleaseOS.

## 2. Explicit model, then the client
- [ ] Choose the type, paste the model sys_id, name the gate `CAB`, Save. Switch write-back on (a dialog asks first).
- [ ] Enter the client id and secret. The secret field empties; nothing shows it again; `GET /api/v1/connectors/ServiceNow/writeback` says `hasWriteCredentials: true` and nothing else.
- [ ] A wrong secret: a pass raises an **AuthFailed** alert ("ServiceNow refused the OAuth client"), nothing is created. **verify** the status code the token endpoint answers (the fake answers 401).

## 3. Create (approval first)
- [ ] Ask for a change request for the release (dialog). The row is *Waiting for approval*; the instance still has nothing.
- [ ] Approve, then "Run a pass now". A change request appears on the chosen type with the **model you named**, `short_description` "ReleaseOS: RLS-n ...", the description with the link back, the planned start and end (if the release has a deployment window) and `correlation_id` `releaseos:<release id>`. **verify** that `chg_model`, `correlation_id`, `start_date` and `end_date` are accepted on create, the date format, and which fields the model makes mandatory (a refusal shows as *Failed* with HTTP 400 and a Mismatch alert).
- [ ] The row says *Sent* with the CHG number; the release's Activity tab lists the link (the poller now reads its state).

## 4. Replays and updates
- [ ] Run three more passes: no new request in the instance, no second change request.
- [ ] Rename the release; after the next pass the short description changes, **the state does not**. Approve first.
- [ ] Stop the app right after a create is sent (or block the answer), restart, run a pass: still **one** change request (found by `correlation_id`). **verify** that `GET /api/sn_chg_rest/change?sysparm_query=correlation_id=...` works for this account.

## 5. CAB approval as a gate input
- [ ] Move the change request through Assess and Authorize in ServiceNow and approve it in the CAB. Within five minutes (or a manual pass) the release's **Approvals** tab shows *CAB approved*, the time, the SHA-256 and the `CAB` gate beside it. **verify** the value of the change's `approval` field (the code reads "not requested", "requested", "approved", "rejected" and their labels; anything else raises a ParseError alert and records nothing).
- [ ] **The `CAB` gate is exactly as it was** (not certified). Only a person certifies it.
- [ ] Reject a second change: shown as *CAB rejected*, no alert, nothing blocks.

## 6. Close
- [ ] Complete the release in ReleaseOS (the gates and the normal screens as usual). A Close is queued; approve it; the change request ends **Closed** with the close code and notes. **verify** that closing from the state it is in is allowed (ServiceNow's workflow may refuse closing before Review: the row is then *Failed* with a Mismatch alert; move the change request on in ServiceNow and Retry).
- [ ] Abort another release the same way: closed as unsuccessful.

## 7. Failure paths (each must show an alert on the Alerts screen and arrive live)
- [ ] **Rate limit** (if you can provoke it): *RateLimited*, rows wait for `Retry-After`. Note the headers the instance really sends.
- [ ] **Off means off:** switch write-back off, change the release, run a pass: the instance receives nothing and nothing is read.

## 8. Record
Date, who, release family, what matched the fake and what did not (status codes, field names, date formats, role needed, rate-limit numbers). Summarise it in `docs/QUESTIONS.md` under Q-169.
