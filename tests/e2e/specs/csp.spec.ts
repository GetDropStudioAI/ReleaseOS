import { expect, test } from '@playwright/test'
import { releaseRow } from './support'

// SEC-E6: the page the app host serves (the built SPA in wwwroot, as production serves it) carries a Content-Security-Policy, and no screen breaks it.
// The Vite dev server on :6273 serves its own page without the policy (HMR needs inline script), so this spec talks to the app host on :6080 directly.
const APP = 'http://127.0.0.1:6080'

// Every destination of the shell (REOS-94): the sidebar's links, the Inbox bell and the control-plane card (Sync health).
const SCREENS: { link: RegExp; heading: RegExp; where?: 'bell' | 'card' }[] = [
  { link: /^Overview$/, heading: /^Overview$/ },
  { link: /^Portfolio & calendar$/, heading: /^Release portfolio$/ },
  { link: /^Approvals/, heading: /^Approvals$/ },
  { link: /^Audit history$/, heading: /^Audit history$/ },
  { link: /^Teams & settings$/, heading: /^Teams & settings$/ },
  { link: /^Templates$/, heading: /^Train templates$/ },
  { link: /^Comm library$/, heading: /^Comm library$/ },
  { link: /^Connectors$/, heading: /^Connectors$/ },
  { link: /^Integrations$/, heading: /^Integrations$/ },   // REOS-165: API tokens and Webhooks are its tabs
  { link: /^My work$/, heading: /^My work$/ },
  { link: /^Analytics$/, heading: /^Analytics$/ },
  { link: /^Imports & exports$/, heading: /^Imports & exports$/ },
  { link: /^Inbox/, heading: /^Inbox$/, where: 'bell' },
  { link: /Open Sync health/, heading: /^Sync health$/, where: 'card' },
]

test('the built app keeps its Content-Security-Policy and no screen violates it; the live connection still opens', async ({ page }) => {
  // 360 s: on the WebKit macOS run 46297861168 each of the 14 screens cost about 10 s (a click is about 7 s, its heading check about 1.5 s: every protocol call
  // costs about 1.3 s on that runner) and the sign-in about 40 s, so the test was at 177 s on screen 12 of 14 when the 180 s budget ran out. The screens all
  // loaded and the click was still waiting on the runner, not on the app: a real budget, with room for the runner's slow hours. Chromium needs about 10 s.
  test.setTimeout(360_000)
  const home = await page.request.get(`${APP}/`)
  test.skip(!(home.headers()['content-type'] ?? '').includes('text/html'), 'no built web app in wwwroot: run npm run build in src/ReleaseMgmt.Web first')
  const csp = home.headers()['content-security-policy'] ?? ''
  expect(csp).toContain("script-src 'self'")
  expect(csp).toContain("frame-ancestors 'none'")

  const violations: string[] = []
  await page.addInitScript(() => document.addEventListener('securitypolicyviolation', e =>
    console.error(`CSP violation: ${e.violatedDirective} blocked ${e.blockedURI || '(inline)'} at ${e.sourceFile}:${e.lineNumber}`)))
  page.on('console', m => { if (/CSP violation|Content Security Policy/i.test(m.text())) violations.push(m.text()) })
  page.on('pageerror', e => violations.push(`page error: ${e.message}`))
  const sockets: string[] = []
  page.on('websocket', ws => sockets.push(ws.url()))

  // 'domcontentloaded', not 'load': on the Firefox macOS run 46285524764 goto waited the whole 180 s for the load event while every request the page made had
  // completed within milliseconds (the trace shows the three assets, /api/v1/me and /auth/config, all answered). Nothing below needs the load event: the sign-in
  // form is awaited by fill, the CSP checks listen from the start, and the page's own requests are listed if the form never appears.
  const pending = new Set<string>()
  page.on('request', r => pending.add(r.url())); page.on('requestfinished', r => pending.delete(r.url())); page.on('requestfailed', r => pending.delete(r.url()))
  await page.goto(`${APP}/`, { waitUntil: 'domcontentloaded' })
  await page.locator('input[type=email]').waitFor({ timeout: 60_000 }).catch(e => { throw new Error(`the sign-in form did not appear; requests still pending: ${[...pending].join(', ') || 'none'}; ${e.message}`) })
  await page.fill('input[type=email]', 'csp-rte@example.com')
  await page.selectOption('select', 'RTE')
  await page.click('button:has-text("Sign in (development)")')
  await expect(releaseRow(page).first()).toBeVisible()

  await releaseRow(page).first().click()   // the train workspace: gates, checklist, inspector
  await expect(page.locator('main h1')).toBeVisible()

  const nav = page.getByRole('navigation', { name: 'Primary' })
  for (const s of SCREENS) {
    const scope = s.where === 'bell' ? page.getByRole('banner') : s.where === 'card' ? page.getByRole('complementary', { name: 'Workspace' }) : nav
    await scope.getByRole('link', { name: s.link }).click()
    await expect(page.locator('main h1').first()).toHaveText(s.heading)
    if (s.heading.test('Analytics')) await expect(page.getByText('Loading chart…')).toHaveCount(0)
  }

  await expect.poll(() => sockets.some(u => u.includes('/hub/')), { message: 'SignalR opened its WebSocket under connect-src' }).toBe(true)
  expect(violations).toEqual([])

  // The detector itself works and the policy is enforced: injected inline script is refused, not run.
  const ran = await page.evaluate(() => {
    const s = document.createElement('script'); s.textContent = 'window.__injected = true'; document.body.appendChild(s)
    return (window as unknown as { __injected?: boolean }).__injected === true
  })
  expect(ran).toBe(false)
  await expect.poll(() => violations.filter(v => v.includes('script-src')).length).toBeGreaterThan(0)   // reported by the listener and by the browser console
})
