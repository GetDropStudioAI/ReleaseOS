import { expect, test } from '@playwright/test'
import { primaryNav, releaseRow, signIn, trainByTitle, closeStrayContexts } from './support'

// Contexts opened with browser.newContext() stay alive until the worker ends unless closed (support.ts, closeStrayContexts).
test.afterAll(async ({ browser }) => closeStrayContexts(browser))

// REOS-26: closing a tab mid-draft loses nothing; a deep link reopens the Inspector on that gate.

// REOS-150: the save is debounced and, when the page goes, sent with keepalive; the next page's GET can overtake that PUT (it did on Firefox on a macOS runner: a filter
// typed a moment before a reload came back empty). Every PUT is refused here, which is the worst case of that race: the reload must still bring the filter back from
// the tab's own copy, and once saves work again the copy reaches the server.
test('a filter typed just before a reload survives a save that never landed', async ({ page }) => {
  await signIn(page, 'session-race@example.com')
  await page.route('**/api/v1/me/session/*', r => (r.request().method() === 'PUT' ? r.abort() : r.continue()))
  await page.getByLabel('Search the release list').fill('Card portal')
  await page.reload()
  await expect(page.getByLabel('Search the release list')).toHaveValue('Card portal')
  await expect(page.getByRole('button', { name: 'Clear filters' })).toBeVisible()
  await page.unroute('**/api/v1/me/session/*')
  const saved = page.waitForResponse(r => r.url().includes('/api/v1/me/session/') && r.request().method() === 'PUT' && r.ok())
  await saved                                                         // the copy is saved again by the page that found it
})
// The tab's copy of unsaved state belongs to the person who left it: a tab that signs out and in as someone else must not start on the first person's page (found when
// modules.spec.ts signed two roles into one tab and the second landed on Teams & settings). Saves are refused so the copy is the only record.
test('a tab signed out and in as someone else does not carry the first person\'s unsaved page over', async ({ page }) => {
  await signIn(page, 'session-first@example.com', 'RTE')
  await page.route('**/api/v1/me/session/*', r => (r.request().method() === 'PUT' ? r.abort() : r.continue()))
  await primaryNav(page).getByRole('link', { name: 'Teams & settings' }).click()
  await expect(page.locator('main h1')).toHaveText('Teams & settings')
  await page.getByRole('button', { name: /account and appearance/ }).click()
  await page.getByRole('button', { name: 'Sign out', exact: true }).click()
  await expect(page.locator('input[type=email]')).toBeVisible()
  await signIn(page, 'session-second@example.com', 'Viewer')   // lands on the Releases list, as a new person does
  await expect(page.locator('main h1')).toHaveText('Releases')
})

test('closing a tab mid-draft and reopening keeps the draft, the train and the filter', async ({ browser }) => {
  const ctx = await browser.newContext()
  const a = await ctx.newPage()
  await signIn(a, 'session-user@example.com')
  await a.getByLabel('Search the release list').fill('Rep')                       // the Releases table's filters are saved with the tab's UI state (REOS-125)
  await releaseRow(a, 'Reporting').click()
  await expect(a.locator('h1')).toContainText('Reporting')

  await a.click('.os-panel-head button:has-text("Add task")')
  await a.fill('input[placeholder="What has to happen"]', 'Half-typed task that must survive')

  // the 1 s debounce saves it; wait for the PUT to land rather than sleeping
  await a.waitForResponse(r => r.url().includes('/api/v1/me/session/') && r.request().method() === 'PUT' && r.ok())
  await a.close()                                                        // the tab is gone (its sessionStorage with it)

  const b = await ctx.newPage()                                          // a new tab starts from the user's most recent state
  await b.goto('/')
  await expect(b.locator('h1')).toContainText('Reporting')               // the train comes back with no click
  await expect(b.locator('input[placeholder="What has to happen"]')).toHaveValue('Half-typed task that must survive')
  await b.getByRole('navigation', { name: 'Primary' }).getByRole('link', { name: /^Releases$/ }).click()
  await expect(b.getByLabel('Search the release list')).toHaveValue('Rep')      // back on the list, the filter is as it was left
  await ctx.close()
})

test('a deep link reopens the Inspector on that gate, and survives a refresh', async ({ page }) => {
  await signIn(page, 'deeplink-user@example.com')
  const t = await trainByTitle(page, 'Card portal')
  const gate = t.gates.find(g => g.name === 'Compliance Sign-off')!

  await page.goto(`/trains/${t.id}/gates/${gate.id}`)
  await expect(page.locator('.inspector h2')).toHaveText('Compliance Sign-off')
  await page.reload()
  await expect(page.locator('.inspector h2')).toHaveText('Compliance Sign-off')

  // selecting another gate changes the URL, and Back returns to the first
  await page.click('svg.timeline g.tl-gate:has-text("CAB Approval")')
  await expect(page.locator('.inspector h2')).toHaveText('CAB Approval')
  expect(new URL(page.url()).pathname).toContain('/gates/')
  await page.goBack()
  await expect(page.locator('.inspector h2')).toHaveText('Compliance Sign-off')
})

test('a deep link to something that does not exist says so instead of hanging', async ({ page }) => {
  await signIn(page, 'deeplink2@example.com')
  await page.goto('/trains/does-not-exist/gates/nope')
  await expect(page.getByRole('alert').first()).toBeVisible()
})
