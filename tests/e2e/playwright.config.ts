import { defineConfig, devices } from '@playwright/test'

const base = process.env.E2E_BASE_URL ?? 'http://127.0.0.1:6273'

// REOS-149: chromium is the per-PR gate and is always defined. Edge, Firefox and WebKit are defined only when E2E_CROSS_BROWSER=1
// (the cross-browser workflow sets it), so a plain `npx playwright test` still runs exactly the chromium suite, as the gate always has.
const crossBrowser = process.env.E2E_CROSS_BROWSER === '1'
// The macOS CI runner is two to three times slower than Chromium elsewhere (the same reason WebKit has a larger budget below), and its Chromium lane has hit the 60 s default
// in a different spec on each of several runs (template-governance, cab-qa, the inbox) with nothing wrong in the app. So there, and only there, the budgets are doubled. It is a
// budget for that machine, not a skip: every assertion is unchanged, and the Linux gate and developer machines keep 60 s and 10 s.
// The Windows runners show the same thing in the Edge lane: the sign-in page did not render within 60 s on a cold start in two different specs on two different runs (versions, leadership),
// each passing on the next run. The same doubled budget applies there (CI on Windows only).
const slowMacRunner = !!process.env.CI && (process.platform === 'darwin' || process.platform === 'win32')

export default defineConfig({
  testDir: './specs',
  globalSetup: './global-setup.ts',   // loads the app once so the first spec does not pay for Vite's cold compile
  timeout: slowMacRunner ? 120_000 : 60_000,
  expect: { timeout: slowMacRunner ? 20_000 : 10_000 },
  workers: 1,                       // one shared demo database; specs sign in as distinct users but change the same trains
  fullyParallel: false,
  retries: 0,
  reporter: [
    ...(process.env.CI ? [['list'], ['html', { open: 'never' }]] as const : [['list']] as const),
    ...(process.env.E2E_DB === 'postgres' ? [['./skip-reporter.ts']] as const : []),   // REOS-227: SQLite-only specs are skipped on Postgres; this lists them with their reasons
  ],
  use: {
    baseURL: base,
    trace: 'retain-on-failure',
  },
  projects: [
    {
      name: 'chromium',   // no device preset: the gate's browser settings stay exactly what they were
      use: { launchOptions: process.env.E2E_CHROMIUM ? { executablePath: process.env.E2E_CHROMIUM } : {} },
    },
    ...(crossBrowser ? [
      { name: 'msedge', use: { ...devices['Desktop Edge'], channel: 'msedge' } },   // needs Microsoft Edge installed (it is on windows-latest)
      { name: 'firefox', use: { ...devices['Desktop Firefox'] } },
      // WebKit runs on the macos-latest runner, where the same suite takes 1.2 to 1.5 hours against 35 minutes for Chromium: every step is two to three times slower, and a
      // different spec has landed on the 60 s default in each of the last runs (connectors, deployments, a0caad7 to f8fe81f), none of them stuck. So this engine gets a
      // 3x test budget and a 2x expect budget. It is a budget for that machine, not a skip; the assertions are unchanged.
      // REOS-152 diagnosis: deployments.spec.ts fails on the macOS runner in about 3 of 5 runs with the page apparently unresponsive (a locator query that never returns), and
      // never on Chromium, Edge, Firefox or WebKit on Linux. So this engine alone also keeps a video and a screenshot of a failure: a frozen page and a slow one look different.
      { name: 'webkit', timeout: 180_000, expect: { timeout: 20_000 }, use: { ...devices['Desktop Safari'], video: 'retain-on-failure', screenshot: 'only-on-failure' } },
    ] : []),
  ],
  webServer: process.env.E2E_BASE_URL ? undefined : {
    command: 'node run-app.mjs',
    url: `${base}/healthz`,
    timeout: 240_000,
    reuseExistingServer: !process.env.CI,
    gracefulShutdown: { signal: 'SIGTERM', timeout: 60_000 },
  },
})
