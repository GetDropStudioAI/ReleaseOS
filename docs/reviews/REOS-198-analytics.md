# REOS-198, the last two items: four unproven triggers and the analytics port

**Written:** 2026-12-19, branch `reos-s14-198b`, draft PR #123. **Evidence marks:** [V] ran in this session.

## A. The four triggers (decision: removed by upgrade 038)
`trg_Ws_AiCreditPacks_Update`, `trg_Ws_GitHubManifests_Update`, `trg_Ws_GitHubManifestItems_Update`, `trg_Ws_ServiceNowCabObservations_Update`. Each is shadowed by a BEFORE UPDATE rule with no column list that refuses every update of the table and fires first on both engines, so no case can reach it. A proving case is impossible, so the rules went (`db/upgrades/038_drop_dead_rules.sql`, delimited block `>>> UPGRADE 038` in `db/schema.sql`; behaviour identical). Now 143 tables, **573 triggers**, 120 indexes. `test_parity.py`: **573 of 573 proven, 0 listed** [V]. Oracle still 1855 cases [V]; `test_upgrades.py` 0 failures [V]. Declared in `CONTRACT_SCRIPTS` (dropping a trigger is a contract step by the blue/green rule); see Q-198d.

## B. Analytics on Postgres
`tools/gen_pg_analytics.py` generates `db/analytics.pg.sql` from `db/analytics.sql` (committed, embedded, `--check` in CI). `AnalyticsService` picks the file by provider (`IAnalyticsConnectionFactory.Dialect`); `PostgresAnalyticsConnectionFactory` is read-only (`default_transaction_read_only`). Division by zero becomes NULL as on SQLite. See Q-198e for the portable edits to `db/analytics.sql`.
- **Parity track, section 4** (`tests/reference/test_analytics_parity.py`): 116 metric runs on Postgres (classic 15, executive 5 cases x 9, gates 2 x 8, CAB 4, and all 36 on an empty database) equal SQLite's figures, columns and order: **0 differences** [V]. A first run found 37; the causes are in the generator's header.

## Postgres counts [V] (Postgres 16, `max_connections=3000`, `fsync=off`)
| Suite | Result |
|---|---|
| Infrastructure | 1004 passed, 53 skipped (by design), **0 failed** (before the 5 new `AnalyticsPortTests`, which pass on both providers) |
| Api, six slices of whole classes | 1672 passed, 24 skipped, 7 failed on the first pass. All 7 fixed or shown flaky: 3 asserted the old 501 (McpQuery, PublicApi, CabQa), 2 were `RawSql` rewriting ` is ` inside a string literal (CommDispatch; fixed in `tests/Shared/RawSql.cs`), `RealtimeTests` and `AuditChainApiTests` failed under load and pass alone. The 9 affected classes re-run: **141 passed, 0 failed** |
| Playwright, `E2E_DB=postgres`, 3 shards, 561 specs | 555 passed, 3 skipped, 3 failed: `analytics-executive.spec.ts:46` fails on SQLite too in this sandbox (the portfolio PDF answers 422, the QuestPDF licence is not set here), `deployments.spec.ts:285` and `report-exports.spec.ts:82` pass when run alone (order or timing). 48 specs were skipped before; the 45 analytics ones now run |

Un-skipped: 57 Api tests, 4 Infrastructure tests/classes' worth (ExportOnQueue, PdfExportWorker, ExportRetention), 14 Playwright `sqliteOnly` calls. **Still SqliteOnly by design (not analytics):** backup, upgrade scripts, tenant export/deletion, SQLite file inspection, and 21 Api tests that read the committed SQLite fixture (their Postgres proof is section 4).

## Not done
- SQLite regression after the last commit was run on the affected classes only (Infrastructure fully before the analytics work; Api analytics classes 157/157 and 99/99), not the whole Api suite.
- Concurrency flakes on Postgres (Realtime, AuditChain) were not hunted.
- The Postgres suites are not a required check yet.
