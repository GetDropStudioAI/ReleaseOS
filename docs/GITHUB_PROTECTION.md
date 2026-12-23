# GitHub deployment protection rule (REOS-171)

ReleaseOS as an **approval gate for a GitHub Environment**. A deployment to a protected environment waits until the release it belongs to has the gate you named **Certified**; it is rejected with a readable reason if that gate **Failed** (or the release cannot be found); every decision is recorded and audited. The screen is Integrations → **Deployment gate** (RTE and Release Manager only), and it exists only while the workspace's **Deployment gate module** is on.

**The rule that matters: it is read-only on gates.** ReleaseOS reads a gate's status and answers GitHub. It never certifies a gate, waives one or changes any status; a person does that on the release, through the same domain service as before. The code has no write path to a gate (`GitHubProtectionDecider` takes a status in and gives a verdict out), and a database rule (`trg_GitHubProtection_ApprovalNeedsCertifiedGate`) refuses to record an approval unless the gate is Certified or Waived at that moment.

## Known limits (GitHub's, recorded here and on the screen)

| Limit | What it means |
|---|---|
| **Public preview** | Custom deployment protection rules are a public-preview feature of GitHub: the feature, its event and its address can change. |
| **Enterprise for private repositories** | Public repositories can use them on every plan; private and internal repositories need GitHub Enterprise. |
| **At most 6 per environment** | An environment accepts at most 6 custom deployment protection rules, counting every App. ReleaseOS's rule is one of them; GitHub enforces it, ReleaseOS only shows it. |
| **30 days** | GitHub waits for an answer for at most 30 days and then fails the deployment. A held deployment GitHub gave up on is recorded as **Expired** and nothing is sent. |

These come from the story and from GitHub's documentation ("Creating custom deployment protection rules") as known when this was written (2026-12-05); no live check was possible from the build environment, so confirm them against GitHub's current documentation before relying on them in a contract.

## Opt-in, twice

1. **The module.** The workspace's *Deployment gate module* (Teams & settings → Modules → "Enable Deployment gate module", with a confirmation dialog, audited) is off by default. While it is off the tab is absent, every `/api/v1/github-protection` route answers **404** (an empty body, as if the route did not exist) and so does the receiver.
2. **The App.** A protection App starts **Disabled** and decides nothing until an administrator enables it. A Disabled App answers a signed `ping` (so the address can be proven) and says "ignored" to everything else, recording nothing.

## A second GitHub App

The read-only App of REOS-170 (`docs/GITHUB_APP.md`) keeps its promise: no write or admin permission, enforced in its manifest, its REST client and a database trigger. Answering a deployment needs **Deployments: write**, so the rule uses **its own App** with exactly:

- `deployments: write` and `metadata: read`, and nothing else (no contents, actions, pull requests or administration), and
- the `deployment_protection_rule` event.

When the credentials are saved, ReleaseOS asks GitHub (`GET /app`, with the App's JWT) what the App holds and **refuses** an App with any permission beyond those two, one without Deployments write, one not subscribed to the event, or a key that belongs to another App than the id entered. Nothing is stored for a refused App.

## Setting it up

1. On GitHub create a new GitHub App for your organisation with the two permissions above, subscribed to **Deployment protection rule**. Generate a private key (`.pem`), note the App id and choose a webhook secret of your own (16 characters or more). The webhook address can be anything for now.
2. In ReleaseOS (Integrations → Deployment gate) paste the App id, the private key and the webhook secret. They are **write-only**: kept as one envelope file under your organisation's own data key (`{Sync:Credentials:Directory}/github-protection/{workspace}/{app row id}.cred`, name `github-protection:{id}` in the AAD), never in the database, an audit row, a log or an answer.
3. Paste the address the screen then shows (`/api/github-protection/v1/{app row id}`, which is not a secret) into the App's webhook setting; install the App on the repository.
4. **Turn the gate on.**
5. On GitHub, open the environment → *Deployment protection rules* and enable this App.
6. In ReleaseOS add a **rule**: the repository (one linked under Integrations → GitHub), the environment name exactly as GitHub shows it (case does not matter), and the **name of the gate** that must be Certified (for example the Code Freeze gate of your template).

## How a deployment is decided

GitHub sends `deployment_protection_rule` (action `requested`) to the receiver. In order:

1. **Verified.** The address is not blocked for repeated failures; the App exists, is not revoked and its workspace's module is on (else 404); the delivery's **`X-Hub-Signature-256`** (HMAC-SHA256 of the raw body under the webhook secret from the secret store) is compared in constant time. A missing or wrong signature is 401, with one deduplicated alert whose count rises and a bounded number of audit rows. Nothing about the body is trusted before this.
2. **Idempotent.** `X-GitHub-Delivery` is the key: GitHub redelivers, a repeat is answered 200, counted and never decided or sent twice. A held deployment asked about again under a new delivery id is the same wait.
3. **Placed, on the commit (REOS-237).** The repository and environment select the **rule** (none: rejected, "no active protection rule"). The deployment's **commit SHA** (`deployment.sha`) must equal the commit (`ToSha`) at which the release's **newest** manifest of that repository ends (REOS-170); a tag or branch name (`deployment.ref`, with or without `refs/tags/`) is used only to find the manifests worth reading and to say why a commit is refused, and **never approves on its own**. Fail closed: a request with **no or a malformed SHA** is rejected ("carries no commit SHA"); a ref that names a manifest's tag while the commit is another (a moved tag, or a branch named like the tag) is rejected ("points at a different commit", both short SHAs named); a commit in no manifest is rejected ("build a release manifest"); more than one release at that commit is rejected as ambiguous. Only a release's newest manifest counts, so an older build of the same release does not vouch for its older commit; an archived release is not considered. A match is stated in the decision's reason, the GitHub comment and the audit row ("Commit abc1234 is the commit in the release manifest"); a mismatch records the deployed SHA and names the certified one. The payload shape is the documented `deployment_protection_rule` one (`deployment.ref`, `deployment.sha`); see Q-237a in `docs/QUESTIONS.md`.
4. **Judged** by the rule's gate, by name, on that release: **Certified** (or **Waived**, which the app treats as satisfied everywhere) approves; **Failed** rejects ("Gate … of release … Failed"); **Pending** or **In progress** **holds**; a release that was **aborted** rejects; a release without that gate rejects. Every case that cannot be placed rejects: a deployment ReleaseOS cannot vouch for is not approved.
5. **Recorded** in `GitHubProtectionDecisions` and one `AuditEvents` row in the same transaction (entity `GitHubProtectionDecision`, action Hold, Approve, Reject, Expire, Recheck, Delivered or DeliveryFailed; actor: the system; filed under the release when there is one). The workspace's decision list is the audit trail and is never deleted (a database rule).
6. **Answered.** Approve and Reject are sent to GitHub (`POST /repos/{repo}/actions/runs/{run}/deployment_protection_rule` with `environment_name`, `state`, `comment`), the comment being the readable reason plus a link back to the release (`{App:PublicBaseUrl}/trains/{id}`, D52; without the base address the comment names the release and has no link). The callback address inside the request body is **never called**: the answer goes to an address ReleaseOS builds itself from the repository and the run id.

### Held deployments

A hold sends nothing: GitHub keeps the deployment waiting. A background pass (`GitHubProtection:IntervalSeconds`, default 30) looks at every held deployment again; when the gate is Certified the deployment is approved and the answer sent, when it Failed it is rejected. *Check held deployments now* on the screen runs the same pass on request. The pass only reads gates.

### When GitHub does not take the answer

The decision stands; the answer is retried by the pass up to `GitHubProtection:MaxCallbackAttempts` (5) and each failure is a **SyncAlerts** row (never silent), resolved by the next success. A request GitHub no longer waits for (HTTP 404 or 422: answered by someone else, timed out, or the run is gone) is not retried and the alert says so. The decision row shows *Not delivered* with the reason.

## Configuration

| Key | Default | |
|---|---|---|
| `GitHubProtection:IntervalSeconds` | 30 | how often held deployments are looked at again |
| `GitHubProtection:MaxCallbackAttempts` | 5 | tries to give GitHub an answer before it is left Not delivered |
| `GitHubProtection:MaxBodyBytes` | 262144 | the largest delivery the receiver reads (413 above it) |
| `GitHub:ApiBaseUrl`, `GitHub:AllowedHosts` | api.github.com | shared with the read-only App; GitHub Enterprise Server uses `https://host/api/v3/` and must be on the allow-list |
| `App:PublicBaseUrl` | unset | the link back in the comment (D52) |

## Not covered

A human trial against a real GitHub organisation (no test makes a live call: every GitHub call is behind `IGitHubProtectionApi`, replaced by a recorded fake in the tests and by recorded HTTP answers for the REST client); waking a held deployment the moment its gate is certified (the pass is a poll); gate lists (one gate per rule); a Marketplace listing. See the REOS-171 entries in `docs/QUESTIONS.md`.
