# REOS-170 independent review: GitHub App (read PRs, tags, releases → release manifest)

Reviewed 2026-12-14 against the merged build (4028329, 8b12253). Jira status not touched.

## Acceptance lines

| Line | Proof |
|---|---|
| Between two tags the manifest lists exactly the merged pull requests | `GitHubApiTests.For_a_test_repository_the_manifest_between_two_tags_lists_exactly_the_merged_pull_requests`; `GitHubAppTests.The_manifest_between_two_tags_lists_exactly_the_merged_pull_requests`; rule in `GitHubManifestRules.Select` (merge commit ∈ compare range) |
| A replayed webhook creates no duplicates | `GitHubApiTests.A_replayed_webhook_creates_no_duplicates` (same delivery id → duplicate; same body, new id → 409; PK by repo+number); `GitHubAppTests.A_replayed_pull_request_event_creates_no_duplicate_and_no_second_audit_row` |
| The app requests no write permission | `The_app_manifest_requests_no_write_permission_and_the_app_is_read_only_end_to_end`, `GitHubAppRulesTests`, write-install refused (422 `GitHubWritePermission`), token carrying write discarded, DB trigger backstop, "every request is a GET" test |
| Rate limits 403/429 with backoff; failures raise alerts | `GitHubAppTests` secondary / 429 / primary-reset / cap / retries-exhausted → one `SyncAlerts` row + live push; clean call resolves it; `A_revoked_app_raises_one_alert...` |
| Installation tokens, per workspace | cached in memory keyed (workspace, installation); `The_whole_flow_sends_only_reads_with_a_valid_jwt_and_one_cached_token` |
| Webhooks push / pull_request / release | `InboundMapper.GitHubSource` + `GitHubEventSync`; `GitHubAppTests` mapper and idempotency cases |
| Evidence pack | `The_evidence_pack_carries_the_manifest_...`, `A_rebuild_replaces_the_manifest_...` |
| Marketplace prerequisites recorded | `docs/GITHUB_MARKETPLACE.md` |

Cross-cutting: UI uses ConfirmDialog for every action, status chips with words, `Time` (UTC + local), no checkbox/switch, tokens only (grep and axe light/dark clean); audit rows in the same transaction (manifest row carries the release id and actor); `TimeProvider` everywhere; no secret in log/alert/answer (tested); webhook signature is the REOS-166 receiver's constant-time check.

## Findings and changes

1. **Fixed.** Alert text named the owner twice (`GitHub (acme/acme/shop): …`) because `c.Account + "/" + c.FullName` was used and `FullName` is already `owner/name`. Now `c.FullName`. Asserted in `A_revoked_app_raises_one_alert...`.
2. **Test gap, added.** A forged or unsigned App event (`pull_request`) is 401 and stores nothing (`A_forged_or_unsigned_app_event_is_refused_and_stores_nothing`).
3. **Test gap, added.** A stale `If-Match` on removing an installation or unlinking a repository is 409 and changes nothing; the current version succeeds and writes an audit row (`A_stale_if_match_on_removing_an_installation_or_unlinking_a_repository_is_409_and_changes_nothing`).

## Judgement calls (say if wrong)

- Built to leave `SyncRepositoryAsync` not bumping `Version` on the repository and installation rows (it only stamps `LastSyncedAt`; a sync is bookkeeping, and bumping would 409 an administrator's open dialog on every poll). Say if wrong.
- Built to leave an "installation id registered by another workspace" path as is (covered by the workspace-isolation tests); not changed.

## Not done / human

- Nothing talks to real GitHub: the acceptance's "test repository" is proven against `RecordedGitHub` fakes only. Still a human step: install the App on a real repository, build a manifest between two real tags and compare with GitHub's own list, redeliver a webhook from the App's Advanced tab (already noted in docs/GITHUB_APP.md).
- Not run here: the full regression (`tools/regress.sh`), Postgres parity tests. No schema was touched.

## Verified locally

`dotnet build` (14 warnings, all pre-existing NU1903 on `Microsoft.Bcl.Cryptography`, none in story code); Infrastructure `GitHub*` 41, Api `GitHubApi|EndpointRoleMatrix|InboundWebhook` 52 and `GitHubApiTests` 11 (2 new), Domain `GitHub*` 60 passed; web `npx tsc -b` clean, `npm test` 448 passed; Playwright `github.spec.ts` + `integrations.spec.ts` 19 passed.
