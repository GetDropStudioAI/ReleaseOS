import { chromium, firefox, webkit, type Browser } from '@playwright/test'

// The suite runs against Vite's dev server, which compiles each module on first request. On a cold CI runner the first page load has taken over 60 s
// (the browser sat on /src/main.tsx, so the sign-in form never rendered and the first spec failed on its own timeout; seen on Windows and macOS). Load the
// app once here, with a long budget, so every spec starts against a warm server. A failed warm-up is logged, not fatal: the specs will say what is wrong.
const base = process.env.E2E_BASE_URL ?? 'http://127.0.0.1:6273'

async function launchAny(): Promise<Browser | null> {
  const attempts: Array<() => Promise<Browser>> = [
    () => chromium.launch(process.env.E2E_CHROMIUM ? { executablePath: process.env.E2E_CHROMIUM } : {}),
    () => chromium.launch({ channel: 'msedge' }),
    () => firefox.launch(),
    () => webkit.launch(),
  ]
  for (const attempt of attempts) {
    try { return await attempt() } catch { /* this engine is not installed here: try the next */ }
  }
  return null
}

export default async function globalSetup() {
  const browser = await launchAny()
  if (!browser) { console.warn('[warm-up] no browser could be launched; skipping the warm-up'); return }
  const started = Date.now()
  try {
    const page = await browser.newPage()
    await page.goto(base, { timeout: 240_000, waitUntil: 'domcontentloaded' })
    await page.locator('input[type=email]').waitFor({ state: 'visible', timeout: 240_000 })
    console.log(`[warm-up] the app rendered its sign-in page after ${Math.round((Date.now() - started) / 1000)} s`)
  } catch (e) {
    console.warn(`[warm-up] the app did not render in time (${(e as Error).message.split('\n')[0]}); the specs will report it`)
  } finally {
    await browser.close()
  }
}
