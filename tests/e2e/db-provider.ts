import type { test as base } from '@playwright/test'

// REOS-227: the suite runs on SQLite by default and on Postgres when E2E_DB=postgres (see run-app.mjs and .github/workflows/e2e-postgres.yml).
export const onPostgres = process.env.E2E_DB === 'postgres'

type TestApi = typeof base

/**
 * Marks a spec file (call at the top level) or a describe block / test (call inside it) as needing a feature that is still SQLite-only (answered 501 NotSupportedOnProvider
 * on Postgres: the tenant export and deletion, the built-in backup; analytics is no longer one of them, REOS-198 ported it to db/analytics.pg.sql). On Postgres it is SKIPPED, never silently: the reason is the skip
 * description, and skip-reporter.ts prints every such test with its reason at the end of the run. On SQLite it does nothing.
 */
export function sqliteOnly(test: TestApi, reason: string): void {
  test.skip(onPostgres, `[sqlite-only] ${reason}`)
}
