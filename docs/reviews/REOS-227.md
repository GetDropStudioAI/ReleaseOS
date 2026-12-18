# REOS-227: the Playwright suite on Postgres

**Switch:** `E2E_DB=postgres` (admin URL `E2E_PG_DSN`, default the local `postgres` superuser). `tests/e2e/run-app.mjs` creates a fresh `reos_e2e` database and starts the host through `start.py` with `Db__Provider=Postgres`. CI: `.github/workflows/e2e-postgres.yml` (Postgres 16 service, chromium, 3 shards, not a required check).

## First full run (local, PostgreSQL 16, chromium, 560 tests, 57 min)

513 passed, 40 failed, 7 skipped (the 7 are skipped on SQLite too). Nothing was fixed beyond wiring.

### 38 failures: SQLite-only features (501 NotSupportedOnProvider), now tagged and skipped with the reason
Every one shows "Analytics (db/analytics.sql) is not available on Postgres yet" in the page or a 501 from the API. Tagged with `sqliteOnly(test, reason)`; on Postgres the run lists them under "skipped on Postgres".

| Spec | Failed | Why |
|---|---|---|
| analytics.spec.ts | 9 | charts cannot load (whole file tagged) |
| analytics-executive.spec.ts | 1 | portfolio report (file tagged) |
| gate-analytics.spec.ts | 5 | Gates tab reads analytics (file tagged) |
| leadership.spec.ts | 13 | the executive dashboard reads analytics (file tagged) |
| cab-minutes-metrics.spec.ts | 2 | 501 on the metrics endpoints (2 tests) |
| exec-digest.spec.ts | 3 | the digest is built from analytics (3 tests) |
| exports.spec.ts | 1 | evidence pack: `ProviderNotSupportedException` in the export row |
| redesign-qa.spec.ts | 1 | the Analytics screen: 16 status regions, charts not drawn |
| report-exports.spec.ts | 3 | Analytics screen has no Export menu |

After tagging, a Postgres re-run of these specs plus audit: 26 passed, 47 skipped (46 tagged, one pre-existing), 2 failed (below).

**Not tested on Postgres, by design:** analytics, tenant export and the built-in backup are the three SQLite-only features. No spec covers the tenant export or backup path in a failing way, so nothing else was tagged.

### 2 failures: a real product difference on Postgres (REOS-226)
`audit.spec.ts:30` (light and dark): after filtering Event type = Holiday and searching "add", the first row is `Remove holiday` (EVT-000398), not `Add holiday`. Passes on SQLite. Likely the audit search or ordering differs between providers (case or collation, or the sort order of equal timestamps). Not investigated further.

## Checks
- `dotnet build`: 0 warnings, 0 errors. `python3 tests/tools/test_workflows.py`: OK.
- SQLite default path, unchanged: overview, audit, leadership, gate-analytics, exports specs: 31 passed.

## Not done
- No CI run of the new workflow (it needs the PR); it is not a required check.
- The `audit` failure is not fixed or diagnosed.
- The analytics, tenant export and backup features still have no Postgres implementation (REOS-198).
