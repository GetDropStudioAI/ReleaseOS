# Outbound webhooks (REOS-164, D61)

ReleaseOS posts signed events to addresses an administrator adds. This page is for the people who build the receiver (the whole path from a token to a verified webhook is in [`DEVELOPERS.md`](DEVELOPERS.md)); the settings an operator needs are at the end. The screen is **Management → Integrations → Webhooks** (Release Train Engineers and Release Managers; a Viewer or Governance Officer does not see it and the API answers 403).

## What is sent

One HTTP `POST` per event per webhook, `Content-Type: application/json`, to the https address you gave. The body is compact JSON:

```json
{
  "id": "evt_4182",
  "type": "gate.failed",
  "occurredAt": "2026-11-26T12:00:00Z",
  "workspaceId": "default",
  "data": {
    "entityType": "StageGate", "entityId": "g1", "action": "Fail",
    "releaseId": "t1", "actorUserId": "9f0c…",
    "before": { "status": "InProgress", "version": 2 },
    "after":  { "status": "Failed", "version": 3 }
  }
}
```

* `id` is the **event** id (`evt_` and the audit row's number). It is the same for every webhook that gets the event and for a replay.
* `data.before` / `data.after` are what the audit log recorded (they never hold a secret). A body over 60 000 bytes keeps the identifying members and drops them, with `"truncated": true`.
* Times are UTC.

### Headers

| Header | Meaning |
|---|---|
| `X-ReleaseOS-Delivery` | The **delivery** id. Stable across retries of the same delivery; a replay is a new delivery with a new id. |
| `X-ReleaseOS-Timestamp` | Unix seconds when **this attempt** was signed. A retry is signed afresh. |
| `X-ReleaseOS-Signature` | `v1=` and the hex HMAC-SHA256 of `"{timestamp}.{delivery id}.{raw body}"` with the webhook's secret. |
| `X-ReleaseOS-Event` | The event type, e.g. `gate.failed`. |
| `X-ReleaseOS-Secret-Version` | Which of the webhook's secrets signed it (1 for the first, +1 at each rotation). |

(The same scheme signs the deployment control webhooks, so one verifier serves both.)

### Event catalogue

`release.created`, `release.status_changed`, `gate.certified`, `gate.failed`, `approval.requested`, `approval.decided`, `gonogo.recorded`, `freeze.override_requested`, `freeze.override_granted`, `deployment.created`, `deployment.state_changed`, `deployment.events_appended`, `pir.created`, `sync_alert.raised`. A webhook asks for any set, or for all. **Send test event** posts `webhook.ping`, which is never offered as something to subscribe to. The catalogue is code: a new event is a code change with a test and a line here.

An event is an audit row. It is queued in the same database transaction as the audit row, so nothing is sent for a change that rolled back, and the rows that database triggers write (the post-implementation review of an unsuccessful release) are events too.

## Verifying a delivery

1. Take the **raw** body, exactly as received. Do not parse and re-serialise it.
2. Refuse the request if `X-ReleaseOS-Timestamp` is more than **5 minutes** from your own clock (the replay window).
3. Compute `v1=` + hex HMAC-SHA256 over `timestamp + "." + deliveryId + "." + body` with the secret, and compare it with `X-ReleaseOS-Signature` **in constant time**.
4. Answer `2xx` quickly. Anything else (or no answer within the timeout) is a failed attempt and is retried.
5. **Delivery is at least once.** Remember the delivery ids you have handled (for a day or more) and answer `200` without acting when you see one again; remember event ids too if a replay must not act twice.

Samples (each runs a self-test against the vector below; `tests/tools/test_webhook_samples.py` runs all three):

* C#: [`docs/samples/webhooks/Verify.cs`](samples/webhooks/Verify.cs), `dotnet run docs/samples/webhooks/Verify.cs -- --selftest`
* JavaScript: [`docs/samples/webhooks/verify.mjs`](samples/webhooks/verify.mjs), `node docs/samples/webhooks/verify.mjs --selftest`
* Python: [`docs/samples/webhooks/verify.py`](samples/webhooks/verify.py), `python3 docs/samples/webhooks/verify.py --selftest`

**Test vector.** Secret `whsec_test_secret`, timestamp `1792504800`, delivery id `7d1c0a52-8d3e-4f5e-9d3b-0c1b6f6e2a11`, body `{"id":"evt_1","type":"gate.failed"}` give
`v1=ac276cd9bebb669b711a37e14b70c1398c4d7b8f6a6ed3f563b8813fb4f43dff`.

## The secret

The secret (`whsec_` and 43 characters) is made when the webhook is added and again when it is rotated. It is **shown once**, on screen, with a Copy button; it is not in the database, in configuration or in any log. ReleaseOS keeps it only in a Data Protection file under the credentials directory (`secrets/outbound-webhooks/{workspace}/{webhook id}.secret`), readable only with the host's key ring. **Rotate secret** asks first: the old secret stops verifying at once, so give the receiver the new one before, or accept refused deliveries until it has it (they are retried; see below). A lost secret is replaced, never recovered.

## Delivery, retries, dead letters

* Each event is a `WebhookDeliveries` row, `Pending` until a `2xx` answer. A failed attempt (any other status, a refused connection, no answer within 10 s, an address that is no longer allowed) schedules the next one: 60 s, 120 s, 240 s… doubling to at most 6 h; after **10 attempts** (about 8½ hours) the delivery is a **Dead letter**. Redirects are not followed and the response body is never read.
* Every attempt is a row in the log (time, status, how long, a short reason). The reason never contains your address.
* **Persistent failure raises one alert, not one per attempt.** When a delivery is dead-lettered, one `Webhook / DeliveryFailed` row appears in Sync health for that webhook (and in the live bell), and its count and text say how many deliveries were dead-lettered since the last good one. It resolves by itself when a delivery succeeds again.
* **Replay** (Delivery log → a delivery → Replay) sends a delivered or dead-lettered event again as a *new* delivery (new delivery id, same event id and body). The original stays as it was. Every replay is audited with who did it.
* A **paused** webhook queues nothing new and holds what is queued; resume releases it. Finished deliveries older than 30 days are deleted.

## Addresses

https only, no user name or password in the address, and the host (and port, 443 when none) must be on the administrator's list. Private, loopback and link-local addresses are refused when the webhook is saved, before each send, and again when the socket connects (so a DNS change cannot slip past). The address is stored encrypted and only its host is shown.

## Operator settings

| Key | Default | Meaning |
|---|---|---|
| `Webhooks:Out:AllowedHosts` | none | Hosts that may receive events, separated by commas, semicolons or spaces: `hooks.example.com`, `*.example.com`, optionally `:port`. **Outside Development an empty list refuses every address.** In Development an empty list allows any public host. `*` alone allows any public host, by explicit choice. |
| `Webhooks:Out:AllowPrivateTargets` | false | Lets an address resolve to a private network (a receiver on the same network). |
| `Webhooks:Out:TimeoutSeconds` | 10 | Per attempt. |
| `Webhooks:Out:MaxAttempts` | 10 | Attempts before a dead letter. |
| `Webhooks:Out:BackoffBaseSeconds` / `BackoffCapSeconds` | 60 / 21600 | First wait, and the longest wait. |
| `Webhooks:Out:PollSeconds` | 5 | How often the sender looks for due deliveries. |
| `Webhooks:Out:Batch` | 20 | Deliveries per pass. |
| `Webhooks:Out:RetentionDays` | 30 | Finished deliveries are pruned after this. |
| `Webhooks:Out:MaxPerWorkspace` | 20 | Webhooks per workspace. |
| `Webhooks:Out:Worker:Enabled` | true | false stops the sender (events still queue). |

Back up `secrets/outbound-webhooks/` with the rest of `secrets/` (runbook section 7): a restore without it leaves webhooks that cannot sign; rotate their secrets to recover.


---

# Inbound webhooks (REOS-166, D61)

CI/CD and source-control tools push events to ReleaseOS instead of being polled. An administrator (RTE, Release Manager) makes one **receiver** per tool in Admin > Inbound webhooks, copies its address and its secret into the tool, and from then on a signed event becomes a deployment record. A receiver is not part of the public API (`docs/API_VERSIONING.md`): no person's cookie, no API token and no ingest key opens it, and it is not in `public-v1.openapi.json`.

```
POST https://<your host>/api/inbound/v1/{endpointId}
```

The id is an address, not a secret; the signing secret is the credential. The secret (`whsec_…`) is shown **once**, when the receiver is made or its secret rotated, and is stored only as an ASP.NET Data Protection file under `{Sync:Credentials:Directory}/inbound-webhooks/{workspace}/` (never in SQLite, configuration, an audit row or a log). Rotating stops the old secret at once.

## Sources

| Source | Signature | Delivery id | Event | What it maps to |
|---|---|---|---|---|
| **GitHub** | `X-Hub-Signature-256: sha256=hex(HMAC-SHA256(secret, rawBody))` (GitHub's own scheme) | `X-GitHub-Delivery` | `X-GitHub-Event` | `deployment` creates a Queued deployment; `deployment_status` moves it (`queued`/`pending` Queued, `in_progress` Running, `success` Successful, `failure`/`error` Failed; `inactive` is ignored) and appends one event. `pull_request` (closed and merged), `push` of a tag and `release` (published) are recorded for a **linked repository** of the read-only GitHub App (REOS-170, `docs/GITHUB_APP.md`); `ping` and every other event are acknowledged and ignored. |
| **Jenkins** | the signed scheme below | `X-ReleaseOS-Delivery` | optional | The [Notification plugin](https://plugins.jenkins.io/notification/) body: `build.phase` `QUEUED`/`STARTED` and `COMPLETED`/`FINALIZED` with `build.status` `SUCCESS` (Successful) or `FAILURE`/`UNSTABLE`/`ABORTED` (Failed). The build needs the parameter `ENVIRONMENT`; `SERVICE_KEY` (default the job name), `RELEASE_VERSION` (default `build-N`) and `RELEASE_KEY` are optional. |
| **Argo CD** | the signed scheme below | `X-ReleaseOS-Delivery` | optional | A notification template posting `{"app","environment","phase","operationId","revision","message"}` with `phase` `Running`, `Succeeded`, `Failed` or `Error` (optional `serviceKey`, `releaseVersion`, `releaseKey`). |
| **Generic** | the signed scheme below | `X-ReleaseOS-Delivery` | optional | The ingest API's own bodies: `{"deployment": {…as POST /api/v1/ingest/deployments…}, "deploymentExternalId": "…", "events": [{…as POST /api/v1/ingest/events…}]}`; either part alone is fine. |
| **Jira** (REOS-168) | `X-Hub-Signature: sha256=hex(HMAC-SHA256(secret, rawBody))` (Jira Cloud's secured webhook: the same MAC as GitHub's, another header) | `X-Atlassian-Webhook-Identifier` | the body's `webhookEvent` | `jira:issue_created` and `jira:issue_updated` with `issue.key` and `issue.fields.status.name`: the status is applied to the ExternalLinks of that issue with the poller's own rules (InSync or Mismatch, expected status, one audit row on a change, Mismatch alerts). Other events and issues nobody linked are *ignored*. Only the key and the status name are read and kept (OI-12); a push never touches the connector's cycle bookkeeping, so a stalled poller stays visible, and **polling stays on as the fallback** (silence from Jira cannot be told from a broken webhook). Register it in Jira (System > WebHooks, or the REST API) with the receiver's address and the secret, for the events *Issue: created, updated*. |

The deployment's `externalId` is `github:{deployment.id}`, `jenkins:{job}#{build}`, `argocd:{app}:{operationId}`, or what a generic sender gives. The service is named by the catalog key (GitHub: the repository name, or `deployment.payload.serviceKey`); the environment by its name. A GitHub pipeline can put `serviceKey`, `releaseVersion` and `releaseKey` in the deployment's `payload` to override the defaults.

**The signed scheme** is the one the outbound webhooks use: headers `X-ReleaseOS-Delivery` (any 1 to 128 characters of letters, digits and `. _ : @ / = + -`; stable across your retries), `X-ReleaseOS-Timestamp` (Unix seconds) and `X-ReleaseOS-Signature: v1=hex(HMAC-SHA256(secret, "{timestamp}.{deliveryId}.{body}"))`. The body must be UTF-8 and at most 256 KB.

```bash
body='{"deployment":{"externalId":"ci-100","serviceKey":"payments-api","environment":"Production","releaseVersion":"4.5.0","state":"Running"}}'
ts=$(date +%s); id=ci-100-$ts
sig="v1=$(printf '%s.%s.%s' "$ts" "$id" "$body" | openssl dgst -sha256 -hmac "$SECRET" -hex | sed 's/^.* //')"
curl -sS -X POST "$URL" -H "Content-Type: application/json" -H "X-ReleaseOS-Delivery: $id" -H "X-ReleaseOS-Timestamp: $ts" -H "X-ReleaseOS-Signature: $sig" --data-binary "$body"
```

## What the receiver does, in order

1. An address that has failed more than `FailuresPerMinutePerAddress` times this minute gets **429** with no database work.
2. An unknown or malformed id is **404** (and counts against the address). A paused receiver is **423** and records nothing.
3. The signature is checked with a **constant-time compare**. For the signed scheme the **timestamp window** (±300 s) is checked *after* the MAC matches, so "too old" is only said to a holder of the secret. A missing, malformed or wrong signature is **401** `InboundSignatureInvalid` (one answer for every cause); a correct signature on a request outside the window is **401** `InboundTimestampOutsideWindow`.
4. **A refusal is counted, not stored per request:** one `SyncAlerts` row (`Webhook` / `AuthFailed`, one per receiver and cause) whose occurrence count rises with each refused request, a live push on its first occurrence, and a bounded number of audit rows (`AuditRejectionsPerMinute` a minute). No body, signature or secret is written anywhere, and none is logged.
5. **Idempotent delivery ids.** The sender's delivery id is recorded with the body's SHA-256. The same id with the same body again is **200** `duplicate` and changes nothing. The same id with another body is **409** `InboundDeliveryConflict`. GitHub and Jira do not sign their delivery id, so for those two a body already received under *another* id is refused (409) too: the body is what a replay repeats.
6. The event is **mapped** onto the deployment ingest service, the same two calls the ingest API makes (`UpsertAsync`, `AddEventsAsync`), so a valid event creates the same records and audit rows as `POST /api/v1/ingest/*` (a parity test compares them), and nothing here can set a status except through `DeploymentService` (rule 2). A deployment that reports Successful before anyone said Running passes through Running; an older event arriving after a newer state is acknowledged and changes nothing.
7. A **verified event that cannot be applied** (unknown service or environment, a body the mapper cannot read) is a **dead letter**: **422** to the sender, the body kept, one deduplicated alert (`ParseError`, `NotFound` or `Mismatch`) and a live push. The sender's own retry of the same delivery id tries again; Admin > Inbound webhooks > Dead letters can **Replay** it once the cause is fixed. The alert resolves when no dead letter is left on that receiver.

Delivery is at-least-once with an idempotent effect: the deployment is keyed by its external id, so a retry after a timeout is harmless. A 5xx means "send it again".

## Limits and settings

| Key | Default | Meaning |
|---|---|---|
| `Webhooks:In:MaxBodyBytes` | 262144 | Larger is 413, unread beyond the limit. |
| `Webhooks:In:ToleranceSeconds` | 300 | The replay window of the signed scheme. |
| `Webhooks:In:RequestsPerSecond` / `Burst` | 50 / 100 | Accepted events per receiver (429 with `Retry-After` beyond). 3,000 a minute at the default; 1,000 a minute is tested. |
| `Webhooks:In:FailuresPerMinutePerAddress` | 30 | Refused requests per caller address before 429. |
| `Webhooks:In:AlertWritesPerMinute` / `AuditRejectionsPerMinute` | 20 / 10 | Bounds on what a flood of forged requests can write per receiver. |
| `Webhooks:In:RetentionDays` | 30 | Handled deliveries (the idempotency record) are pruned after this. A GitHub event repeated after it is processed again, harmlessly. |
| `Webhooks:In:DeadLetterRetentionDays` | 90 | Dead letters are pruned after this (an audit row says how many). |
| `Webhooks:In:MaxPerWorkspace` | 20 | Receivers per workspace. |
| `Webhooks:In:Worker:Enabled` | true | false stops the hourly pruning (a failed pass is an alert). |

Back up `secrets/inbound-webhooks/` with the rest of `secrets/` (runbook section 7); after a restore without it, rotate each receiver's secret.
