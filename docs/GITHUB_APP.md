# GitHub App (REOS-170, D61)

ReleaseOS reads pull requests, tags and releases from GitHub to build a **release manifest**: the pull requests merged between two tags, linked to a release and included in its evidence pack. The App is **read-only**.

## What it can and cannot do

| | |
|---|---|
| Permissions requested | `metadata: read`, `pull_requests: read`, `contents: read` (contents lets GitHub's compare API list the commits between two tags). **No write or admin permission, anywhere.** |
| Events subscribed | `pull_request`, `push`, `release` |
| Enforced where | the manifest (`GitHubAppDefinition`, asserted by `GitHubAppRulesTests` and `GitHubApiTests`); the registration (an installation that reports a write or admin permission is refused, 422 `GitHubWritePermission`, nothing stored); the REST client (an installation token that carries one is discarded); a database trigger (`trg_GitHub_ReadOnlyOnInsert/Update`); a test that every request the flow sends is a GET (the one POST asks for an installation token). |
| What is kept | repository name, tag names and commit ids, release names, and for a merged pull request its number, title, author login, base branch, merge time and merge commit (OI-12: never a description, comment, diff, reviewer or commit message). |

## Set-up (an administrator: RTE or Release Manager)

1. **Webhooks → Inbound**: make a receiver of source *GitHub* and copy its address and secret.
2. **Integrations → GitHub → Show the App manifest**. On GitHub (the organisation's *Settings → Developer settings → GitHub Apps → New*, or the manifest flow) create the App with exactly those permissions and events; set the webhook URL to the receiver's address and the webhook secret to the receiver's secret. Generate a private key.
3. Integrations → GitHub: enter the **App id** and paste the **private key** (write-only; stored as an ASP.NET Data Protection file `{Sync:Credentials:Directory}/github-app/{workspace}/app.key`; never in SQLite, configuration, an audit row, a log or an answer). Back up `secrets/github-app/` with the rest of `secrets/` (runbook section 7); after a restore without it, enter the key again.
4. Install the App on the organisation or account (only the repositories wanted), then **Register installation** with the installation id (the number at the end of the installation's settings address). ReleaseOS asks GitHub who it belongs to and what it may do, and records it only if every permission is read.
5. **Link repository** (`owner/name`, on that installation's account), then **Read tags and releases**.
6. **Release manifest**: choose the release, the repository and two tags; **Build manifest** (it asks first). The pull requests merged between the tags are stored as a snapshot linked to the release.

One workspace's installation, key, repositories and manifests are invisible to every other workspace. The App's webhook is a per-workspace receiver (Q-170a).

## How a manifest is built

GitHub is asked for (1) the commits from the *from* tag (exclusive) to the *to* tag (inclusive) (`compare`), and (2) the repository's closed pull requests, newest activity first, until a page holds nothing newer than the *from* commit. A pull request is in the manifest when it was **merged** and its **merge commit is one of those commits** (so unmerged pull requests, pull requests merged before the first tag or after the last, and merges into other branches are out). The result is a snapshot (`GitHubManifests` and `GitHubManifestItems`, never changed or deleted: database triggers); a rebuild is a new snapshot and the newest per repository is the one in the evidence pack. Tags in the wrong order, a tag GitHub does not have, or a range over 5,000 commits are refused with a reason.

## The evidence pack

When a release has a manifest the evidence pack carries: section **11 · GitHub release manifest** in the PDF (per repository: the tags and their commits, the pull requests, the hash of the file); `github/{owner}-{repo}.csv` in the ZIP (RFC 4180, formulas defused); and a `GitHubManifest: owner/repo` row in `manifest.csv` with the SHA-256 of exactly those bytes. A release without a manifest has none of it, not even a heading.

## Webhooks

The App's events go to an ordinary inbound GitHub receiver (docs/WEBHOOKS.md): signature `X-Hub-Signature-256`, the delivery id as idempotency key, a body already received under another id refused (409). Mapped: `pull_request` *closed and merged* → a merged pull request is recorded; `push` of `refs/tags/*` → a tag; `release` *published, released, prereleased, edited* (not a draft) → the release on its tag. Everything else (branch pushes, opened pull requests, deleted tags, a release for a tag not seen yet) is acknowledged and ignored. Events for a repository that is not linked are ignored. Replays are also harmless on their own: a pull request is keyed by repository and number, a tag by repository and name, so a replay changes nothing and writes no second row or audit row.

## Rate limits and failures

Primary (`x-ratelimit-remaining: 0`) and secondary limits (403 or 429, `Retry-After`, or the secondary-limit message) are waited out: `Retry-After`, else the reset time plus a second, else a minute doubling; at most `GitHub:MaxRetries` waits (3), each at most `GitHub:MaxWaitSeconds` (900). A 403 that is not a limit is a refusal (AuthFailed), never retried. A 401 on an installation token drops the cached token and asks once more. When it does not clear, the call fails with a readable 422 (`GitHubRateLimited`, `GitHubAuthFailed`, `GitHubUnreachable`, …) and **one alert per installation and class** is raised in Sync health (source *SyncEngine*, kinds AuthFailed, RateLimited, NotFound, ParseError, Unreachable) with the in-app notice and the live push; the next clean call resolves it. Alerts never carry a URL, a token or a body.

Installation tokens are cached in memory only, per workspace and installation, until two minutes before they expire (5,000 requests an hour per installation; more on Enterprise Cloud).

## Settings

| Key | Default | Meaning |
|---|---|---|
| `GitHub:ApiBaseUrl` | `https://api.github.com/` | A GitHub Enterprise Server is `https://ghe.example.com/api/v3/`. |
| `GitHub:AllowedHosts` | `api.github.com` | The host list for it (same rules as `Sync:AllowedHosts`); a start-up check refuses an address that is not on it. The same connect-time address check as every connector applies. |
| `GitHub:MaxRetries` / `MaxWaitSeconds` | 3 / 900 | Rate-limit waits. |
| `GitHub:MaxPages` / `MaxCommits` | 50 / 5000 | Bounds on one listing and one comparison. |
| `GitHub:TimeoutSeconds` | 20 | Per request. |

## Not proven here (human steps)

Every test runs against recorded fakes of the GitHub REST API (`RecordedGitHub`); none talks to GitHub. Before relying on it: install a real App on a test repository, register it, build a manifest between two real tags and compare it with GitHub's own list, redeliver a webhook from the App's *Advanced* tab, and check the permissions GitHub shows on the installation. Marketplace listing prerequisites: `docs/GITHUB_MARKETPLACE.md`.
