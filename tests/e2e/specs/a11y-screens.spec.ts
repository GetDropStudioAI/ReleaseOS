import AxeBuilder from '@axe-core/playwright'
import { expect, test, type Page } from '@playwright/test'
import { firstStep, openPage, pressTab, primaryNav, releaseRow, signIn, trainByTitle, closeStrayContexts } from './support'

// Contexts opened with browser.newContext() stay alive until the worker ends unless closed (support.ts, closeStrayContexts).
test.afterAll(async ({ browser }) => closeStrayContexts(browser))

// REOS-53 (M8): accessibility pass over EVERY view in route.ts, in light and dark, driven and checked from the keyboard.
//   1. Keyboard-only tour: from the top of the page Tab to each primary-navigation link and press Enter, in navigation order; the view must open,
//      and axe must find no serious or critical violation on it.
//   2. On each view, Tab through the whole page: every stop has an accessible name, a visible focus indicator and a box, and focus is never trapped.
//   3. The train workspace in Plan, and Rehearsal and Live mode in Orchestration, and its two right-hand drawers (Communicate, Paste tasks), opened from the keyboard.
// Against the shared demo database: it signs in as its own users and changes nothing (the step Inspector adds one step to a train that has none).
test.setTimeout(240_000)

const TAGS = ['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'best-practice']

async function scan(page: Page, where: string) {
  const r = await new AxeBuilder({ page }).withTags(TAGS).analyze()
  const bad = r.violations.filter(v => v.impact === 'serious' || v.impact === 'critical')
  const detail = bad.map(v => `${v.id} (${v.impact}): ${v.help}\n   ${v.nodes.slice(0, 4).map(n => n.target.join(' ')).join('\n   ')}`).join('\n')
  expect(bad, `axe violations on ${where}:\n${detail}`).toEqual([])
}

/**
 * The sidebar's Primary navigation in DOM order (REOS-94, shell/nav.ts; an RTE sees every item), with what each page shows when it is ready. Sync health
 * (the control-plane card) and the Inbox (the bell) are reached outside the list and checked after the tour.
 */
const h1 = (text: string) => (p: Page) => expect(p.locator('main h1').first()).toHaveText(text)
const VIEWS: { link: RegExp; ready: (p: Page) => Promise<void>; name: string }[] = [
  { name: 'overview', link: /^Overview$/, ready: h1('Overview') },
  { name: 'calendar', link: /^Portfolio & calendar$/, ready: h1('Release portfolio') },
  { name: 'trains', link: /^Releases$/, ready: p => expect(releaseRow(p).first()).toBeVisible() },
  { name: 'orchestration', link: /^Orchestration$/, ready: h1('Orchestration pipeline') },
  { name: 'approvals', link: /^Approvals/, ready: h1('Approvals') },
  { name: 'deployments', link: /^Deployments$/, ready: h1('Deployments') },
  { name: 'audit', link: /^Audit history$/, ready: h1('Audit history') },
  { name: 'services', link: /^Service catalog$/, ready: h1('Service catalog') },
  { name: 'environments', link: /^Environments$/, ready: h1('Environments') },
  { name: 'admin', link: /^Teams & settings$/, ready: h1('Teams & settings') },
  { name: 'runtime-settings', link: /^Runtime settings$/, ready: h1('Runtime settings') },   // REOS-212: PDF licence and AI credential, Admin only
  { name: 'tenant-secrets', link: /^Tenant secrets$/, ready: h1('Tenant secrets') },   // REOS-202: the tenant's encryption keys and the access log, Admin only
  { name: 'data-quality', link: /^Data quality/, ready: h1('Data quality') },   // REOS-218: findings about missing or stale data
  { name: 'templates', link: /^Templates$/, ready: h1('Train templates') },
  { name: 'library', link: /^Comm library$/, ready: h1('Comm library') },
  { name: 'connectors', link: /^Connectors$/, ready: h1('Connectors') },
  { name: 'billing', link: /^Billing$/, ready: h1('Billing') },   // REOS-203: plans, usage, add-ons, credit packs, invoices; Admin only (the host runs with billing off: the screen says so)
  { name: 'offboarding', link: /^Offboarding$/, ready: h1('Offboarding') },   // REOS-205: export, checklist, deletion request, certificate; Admin only (the host runs with Offboarding:Enabled off: the screen says so)
  { name: 'integrations', link: /^Integrations$/, ready: h1('Integrations') },   // REOS-165: API tokens and Webhooks are its tabs; /api-tokens and /webhooks have their own specs
  { name: 'ai-inventory', link: /^AI inventory$/, ready: h1('AI inventory') },
  { name: 'work', link: /^My work$/, ready: h1('My work') },
  { name: 'leadership', link: /^Leadership$/, ready: h1('Leadership') },   // REOS-219: the read-only digest figures, live
  { name: 'gates', link: /^Gate board$/, ready: h1('Gate board') },   // REOS-213: the cross-release gate board
  { name: 'milestones', link: /^Milestones$/, ready: h1('Milestones') },   // REOS-216: slip, dependencies and the portfolio roll-up
  { name: 'analytics', link: /^Analytics$/, ready: h1('Analytics') },
  { name: 'importexport', link: /^Imports & exports$/, ready: h1('Imports & exports') },
]
const byName = (n: string) => VIEWS.find(v => v.name === n)!

const nameOf = () => {
  const el = document.activeElement as HTMLElement | null
  if (!el || el === document.body) return ''
  return (el.getAttribute('aria-label') || el.getAttribute('aria-labelledby') && document.getElementById(el.getAttribute('aria-labelledby')!)?.textContent || el.textContent || (el as HTMLInputElement).placeholder || el.getAttribute('title') || '').replace(/\s+/g, ' ').trim()
}

/** Press Tab until the focused element's name matches (a keyboard user reaching a control); fails after `max` presses. */
async function tabTo(page: Page, name: RegExp, max = 80) {
  for (let i = 0; i < max; i++) {
    await pressTab(page)
    if (name.test(await page.evaluate(nameOf))) return
  }
  throw new Error(`Tab never reached ${name} in ${max} presses`)
}

interface Stop { tag: string; name: string; hasName: boolean; visibleIndicator: boolean; hasBox: boolean; key: string }

/** Puts focus at the very top of the document: a view that moves focus to its heading on open (App.tsx) would otherwise start a walk mid-page, and Firefox does not wrap from the last control back to the first. */
async function toTop(page: Page) {
  await page.evaluate(() => {
    (document.activeElement as HTMLElement | null)?.blur(); window.scrollTo(0, 0)
    let top = document.getElementById('tab-walk-start')
    if (!top) { top = document.createElement('span'); top.id = 'tab-walk-start'; top.tabIndex = -1; document.body.prepend(top) }
    top.focus({ preventScroll: true })
  })
}

/** Tab through the page from the top; returns every stop until focus leaves the document or comes round to the first stop. */
async function tabThrough(page: Page, max = 260): Promise<Stop[]> {
  await toTop(page)
  const stops: Stop[] = []
  for (let i = 0; i < max; i++) {
    await pressTab(page)
    const s = await page.evaluate(probeFocus)
    if (!s) break                                   // left the page (browser chrome) - a full cycle
    if (stops.length > 2 && s.key === stops[0].key) break   // came round to the start
    // Firefox quirks, both about one element answering several Tab presses. (1) A date input is four stops (day, month, year, picker) that all report the same
    // activeElement. (2) Headless Firefox neither wraps nor hands focus to browser chrome after the last control: Tab leaves it where it is. A run of more than
    // six identical stops is therefore either the end of the tab order or a trap. Tell them apart with Shift+Tab: at the end of the order it walks back out to
    // another control within a few presses; in a real trap it never leaves (the duplicates are recorded, so the trap check below still fails).
    let run = 0
    for (let k = stops.length - 1; k >= 0 && stops[k].key === s.key; k--) run++
    if (run >= 6) {
      let out = false
      for (let k = 0; k < 8 && !out; k++) { await pressTab(page, true); const back = await page.evaluate(probeFocus); out = !back || back.key !== s.key }
      if (out) break                                // the end of the tab order, not a trap
    }
    stops.push(s)
  }
  return stops
}

/** What the focused element is, in the page: null when focus is on the body (outside the page). */
const probeFocus = (): Stop | null => {
      const el = document.activeElement as HTMLElement | null
      if (!el || el === document.body || el === document.documentElement) return null
      const cs = getComputedStyle(el), r = el.getBoundingClientRect()
      const outline = cs.outlineStyle !== 'none' && parseFloat(cs.outlineWidth) > 0
      const inputRule = el.matches('input.line, textarea.line') && parseFloat(cs.borderBottomWidth) >= 2
      const own = outline || cs.boxShadow !== 'none' || inputRule || el.matches('g.tl-gate')   // the timeline gate underlines its name instead (app.css)
      const label = (el.getAttribute('aria-label') || el.textContent || (el as HTMLInputElement).placeholder || el.getAttribute('title') || (el as HTMLInputElement).labels?.[0]?.textContent || '').replace(/\s+/g, ' ').trim()
      const path = `${el.tagName.toLowerCase()}${el.id ? '#' + el.id : ''}${el.className && typeof el.className === 'string' ? '.' + el.className.trim().split(/\s+/).join('.') : ''}`
      return { tag: el.tagName.toLowerCase(), name: label.slice(0, 40), hasName: label.length > 0, visibleIndicator: own, hasBox: r.width > 0 && r.height > 0, key: `${path}|${label.slice(0, 40)}|${Math.round(r.x)},${Math.round(r.y + window.scrollY)}` }
}

function checkStops(stops: Stop[], where: string) {
  expect(stops.length, `${where}: keyboard reached only ${stops.length} controls`).toBeGreaterThanOrEqual(3)
  const problems = [
    ...stops.filter(s => !s.hasName).map(s => `no accessible name: ${s.key}`),
    ...stops.filter(s => !s.visibleIndicator).map(s => `no visible focus indicator: ${s.key}`),
    ...stops.filter(s => !s.hasBox).map(s => `focused but has no box: ${s.key}`),
  ]
  expect(problems, `${where}:\n${problems.slice(0, 12).join('\n')}`).toEqual([])
  // a trap shows as the same few elements over and over
  const tail = stops.slice(-40).map(s => s.key)
  if (stops.length >= 60) expect(new Set(tail).size, `${where}: focus is cycling among ${new Set(tail).size} elements (keyboard trap?)`).toBeGreaterThan(3)
}

for (const scheme of ['light', 'dark'] as const) {
  test.describe(`${scheme} theme`, () => {
    test.use({ colorScheme: scheme })

    test('keyboard-only tour of every view: open with Tab and Enter, axe clean, whole page reachable', async ({ page }) => {
      await signIn(page, `a11y-tour-${scheme}@example.com`)   // RTE: sees every nav item
      await expect(page.locator('nav[aria-label="Primary"] a')).toHaveCount(VIEWS.length)
      await page.evaluate(() => (document.activeElement as HTMLElement | null)?.blur())
      for (const v of VIEWS) {
        await tabTo(page, v.link)
        await page.keyboard.press('Enter')
        await v.ready(page)
        await expect(page.locator('nav[aria-label="Primary"] a[aria-current="page"]')).toHaveText(v.link)
        await scan(page, `${v.name} (${scheme})`)
        // the page just opened is fully reachable: walk it, then return focus to where the tour continues (the same nav link)
        checkStops(await tabThrough(page), `${v.name} (${scheme}) tab order`)
        await page.evaluate(() => (document.activeElement as HTMLElement | null)?.blur())
        await page.locator('nav[aria-label="Primary"] a[aria-current="page"]').focus()   // continue the keyboard tour from this link: Tab moves on to the next
      }
      // Sync health from the control-plane card, then the Inbox from the bell, from the keyboard as well
      for (const [name, link, heading] of [['sync', /Open Sync health/, 'Sync health'], ['inbox', /^Inbox/, 'Inbox']] as const) {
        await toTop(page)   // from the top of the page, as a keyboard user starts (the previous walk ended at the last control; Firefox does not wrap)
        await tabTo(page, link)
        await page.keyboard.press('Enter')
        await expect(page.locator('main h1').first()).toHaveText(heading)
        await scan(page, `${name} (${scheme})`)
        checkStops(await tabThrough(page), `${name} (${scheme}) tab order`)
        await page.evaluate(() => (document.activeElement as HTMLElement | null)?.blur())
      }
    })

    test('a Viewer opens the gate Inspector from a link: axe clean, Escape closes it, and there is no New train drawer to open', async ({ page }) => {
      await signIn(page, `a11y-viewer-${scheme}@example.com`, 'Viewer')
      await expect(page.getByRole('main').getByRole('button', { name: 'New train', exact: true })).toHaveCount(0)
      const t = await trainByTitle(page, 'Card portal')
      const gate = t.gates.find(g => g.name === 'Compliance Sign-off')!
      await page.goto(`/trains/${t.id}/gates/${gate.id}`)
      await expect(page.locator('.inspector h2')).toHaveText('Compliance Sign-off')
      await expect(page.locator('.inspector').getByRole('button', { name: 'Close inspector' })).toBeVisible()
      await page.waitForTimeout(300)
      await scan(page, `gate inspector, Viewer (${scheme})`)
      await page.locator('.inspector h2').focus()
      await page.keyboard.press('Escape')
      await expect(page.locator('.inspector')).toContainText('Select a train, gate or task')
      await scan(page, `inspector with nothing selected, Viewer (${scheme})`)
    })

    test('train workspace in Plan, and Rehearsal and Live mode in Orchestration, gate Inspector and both drawers', async ({ page }) => {
      await signIn(page, `a11y-train-${scheme}@example.com`)
      const t = await trainByTitle(page, 'Card portal')
      const gate = t.gates.find(g => g.name === 'Compliance Sign-off')!
      for (const mode of ['', '/rehearsal', '/live']) {
        await openPage(page, mode ? `/orchestration/${t.id}${mode}` : `/trains/${t.id}`)   // Rehearsal and Live are inside Orchestration (REOS-128)
        if (!mode) await expect(page.locator('aside[aria-label=Inspector]')).toBeVisible()   // the release page with its Inspector beside it (REOS-125)
        await page.waitForTimeout(400)   // let the readiness line, timeline and run data settle
        await scan(page, `train ${mode || 'plan'} (${scheme})`)
        checkStops(await tabThrough(page), `train ${mode || 'plan'} (${scheme}) tab order`)
      }

      // gate Inspector, then "Paste tasks" (the bulk drawer) opened with the keyboard
      await page.goto(`/trains/${t.id}/gates/${gate.id}`)
      await expect(page.locator('.inspector h2')).toHaveText('Compliance Sign-off')
      await scan(page, `gate inspector (${scheme})`)
      checkStops(await tabThrough(page), `gate inspector (${scheme}) tab order`)
      const paste = page.getByRole('button', { name: 'Paste tasks' })
      await paste.focus(); await page.keyboard.press('Enter')
      await expect(page.locator('.inspector')).toContainText(/paste|parse|line/i)
      await page.waitForTimeout(300)
      await scan(page, `bulk drawer (${scheme})`)
      checkStops(await tabThrough(page), `bulk drawer (${scheme}) tab order`)
      await page.keyboard.press('Escape')

      // Communicate drawer
      await page.goto(`/trains/${t.id}`)
      const communicate = page.getByRole('button', { name: 'Communicate' })
      await communicate.focus(); await page.keyboard.press('Enter')
      await expect(communicate).toHaveAttribute('aria-expanded', 'true')
      await page.waitForTimeout(500)
      await scan(page, `comms drawer (${scheme})`)
      checkStops(await tabThrough(page), `comms drawer (${scheme}) tab order`)

      // the task, product and step Inspector and the New train drawer (REOS-124): one panel pattern, scanned in this theme
      const ids = await page.evaluate(async id => {
        const get = async (u: string) => (await fetch(`/api/v1/${u}`)).json()
        const g = await get(`gates/${id.gate}`) as { tasks: { id: string }[] }
        return { task: g.tasks[0].id, product: ((await get(`trains/${id.train}/products`)) as { products: { id: string }[] }).products[0].id }
      }, { gate: gate.id, train: t.id })
      const step = await firstStep(page, t.id)
      for (const [what, url] of [['task', `/trains/${t.id}/gates/${gate.id}/tasks/${ids.task}`], ['product', `/trains/${t.id}/products/${ids.product}`], ['step', `/trains/${t.id}/steps/${step.id}`]]) {
        await page.goto(url)
        await expect(page.locator('.inspector h2')).toBeVisible()
        await page.waitForTimeout(300)
        await scan(page, `${what} inspector (${scheme})`)
        checkStops(await tabThrough(page), `${what} inspector (${scheme}) tab order`)
      }
      await primaryNav(page).getByRole('link', { name: /^Releases$/ }).click()   // not goto('/'): an address that names nothing restores the last route
      await page.getByRole('main').getByRole('button', { name: 'New train', exact: true }).first().click()
      await expect(page.locator('.inspector h2')).toHaveText('New train')
      await scan(page, `new train drawer (${scheme})`)
      checkStops(await tabThrough(page), `new train drawer (${scheme}) tab order`)
      await page.keyboard.press('Escape')
    })
  })
}

// The manual override (data-theme on <html>, UI.md) is a different code path from prefers-color-scheme: choose it with the keyboard and scan again.
for (const [os, pick] of [['light', 'Dark'], ['dark', 'Light']] as const) {
  test(`the ${pick} appearance choice, made from the keyboard on an OS set to ${os}, is axe clean`, async ({ browser }) => {
    const ctx = await browser.newContext({ colorScheme: os })
    const page = await ctx.newPage()
    await signIn(page, `a11y-theme-${pick.toLowerCase()}@example.com`)
    await tabTo(page, /account and appearance/)   // the user card opens the account panel (REOS-94)
    await page.keyboard.press('Enter')
    await tabTo(page, new RegExp(`^${pick}$`))
    await page.keyboard.press('Enter')
    await expect(page.locator('html')).toHaveAttribute('data-theme', pick.toLowerCase())
    await expect(page.getByRole('button', { name: pick, exact: true })).toHaveAttribute('aria-pressed', 'true')
    for (const v of [byName('trains'), byName('analytics'), byName('approvals')]) {   // Releases, Analytics (charts), Approvals (the redesign's page)
      await page.locator('nav[aria-label="Primary"]').getByRole('link', { name: v.link }).click()
      await v.ready(page)
      await page.waitForTimeout(300)
      await scan(page, `${v.name} with ${pick} chosen over an OS in ${os} mode`)
    }
    await ctx.close()
  })
}

// REOS-143: a drawer left open is saved with the session (useDraft), and used to take the right-hand column on a deep link, hiding the Inspector the link names.
// A deep link to a gate, task, product or step opens that Inspector; the drafts stay saved but their drawers start closed. Run with --repeat-each under the same user.
test.describe('REOS-143: a deep link beats a saved drawer', () => {
  const user = 'a11y-deeplink@example.com'
  const saved = (page: Page, key: string) => page.waitForResponse(r => r.request().method() === 'PUT' && r.url().includes('/me/session/') && (r.request().postData() ?? '').includes(`"${key}`) && (r.request().postData() ?? '').includes('"open":true'))
  const inspector = (page: Page) => page.locator('aside[aria-label=Inspector]')
  // A repeat signs in as the same person, and an address that names nothing restores the last route: leave each test on the Releases list so the next one starts there.
  test.afterEach(async ({ page }) => {
    const w = page.waitForResponse(r => r.request().method() === 'PUT' && r.url().includes('/me/session/') && (r.request().postData() ?? '').includes('"trainId":null'))
    await primaryNav(page).getByRole('link', { name: /^Releases$/ }).click()
    await w
  })
  const ids = (page: Page, trainId: string) => page.evaluate(async id => {
    const get = async (u: string) => (await fetch(`/api/v1/${u}`)).json()
    const t = await get(`trains/${id}`) as { gates: { id: string; name: string }[] }
    const gate = t.gates.find(g => g.name === 'Compliance Sign-off')!
    const g = await get(`gates/${gate.id}`) as { tasks: { id: string; description: string }[] }
    const p = await get(`trains/${id}/products`) as { products: { id: string; name: string }[] }
    return { gate, task: g.tasks[0], product: p.products[0] }
  }, trainId).then(async r => ({ ...r, step: await firstStep(page, trainId) }))

  test('with the Communicate drawer saved open, a link to a gate, task, product or step opens that Inspector', async ({ page }) => {
    await signIn(page, user)
    const t = await trainByTitle(page, 'Card portal')
    const x = await ids(page, t.id)
    await openPage(page, `/trains/${t.id}`)
    const w = saved(page, `comms:${t.id}`)
    await page.getByRole('button', { name: 'Communicate' }).click()
    await expect(inspector(page).getByRole('heading', { level: 2 })).toBeVisible()
    await w
    const links: [string, string][] = [
      [`/trains/${t.id}/gates/${x.gate.id}`, x.gate.name], [`/trains/${t.id}/gates/${x.gate.id}/tasks/${x.task.id}`, x.task.description],
      [`/trains/${t.id}/products/${x.product.id}`, x.product.name], [`/trains/${t.id}/steps/${x.step.id}`, x.step.title],
    ]
    for (const [url, title] of links) {
      await page.goto(url)
      await expect(inspector(page).getByRole('heading', { level: 2 })).toHaveText(title)
      await expect(page.locator('.comms-drawer')).toHaveCount(0)
    }
    // the draft is still saved: Communicate reopens the drawer
    await page.goto(`/trains/${t.id}`)
    await page.getByRole('button', { name: 'Communicate' }).click()
    await expect(page.locator('.inspector .comms-drawer')).toBeVisible()
  })

  test('with Paste tasks saved open, a link to a gate opens the Inspector and the pasted text is kept', async ({ page }) => {
    await signIn(page, user)
    const t = await trainByTitle(page, 'Card portal')
    const x = await ids(page, t.id)
    await openPage(page, `/trains/${t.id}/gates/${x.gate.id}`)
    const w = saved(page, `bulk:${t.id}`)
    await page.getByRole('button', { name: 'Paste tasks' }).click()
    await page.getByLabel('Tasks', { exact: true }).fill('- regression task kept across the deep link')
    await w
    await page.goto(`/trains/${t.id}/gates/${x.gate.id}`)
    await expect(inspector(page).getByRole('heading', { level: 2 })).toHaveText(x.gate.name)
    await page.getByRole('button', { name: 'Paste tasks' }).click()
    await expect(page.getByLabel('Tasks', { exact: true })).toHaveValue('- regression task kept across the deep link')
    await page.getByRole('button', { name: 'Discard' }).click()   // leave the shared draft clean for the next repeat
  })

  test('with the New train drawer saved open, a link to a gate opens the Inspector and the typed title is kept', async ({ page }) => {
    await signIn(page, user)
    const t = await trainByTitle(page, 'Card portal')
    const x = await ids(page, t.id)
    await primaryNav(page).getByRole('link', { name: /^Releases$/ }).click()
    const w = saved(page, 'newtrain')
    await page.getByRole('main').getByRole('button', { name: 'New train', exact: true }).first().click()
    await inspector(page).getByLabel('Title', { exact: true }).fill('Kept across the deep link')
    await w
    await page.goto(`/trains/${t.id}/gates/${x.gate.id}`)
    await expect(inspector(page).getByRole('heading', { level: 2 })).toHaveText(x.gate.name)
    await primaryNav(page).getByRole('link', { name: /^Releases$/ }).click()
    await page.getByRole('main').getByRole('button', { name: 'New train', exact: true }).first().click()
    await expect(inspector(page).getByLabel('Title', { exact: true })).toHaveValue('Kept across the deep link')
    await inspector(page).getByRole('button', { name: 'Discard' }).click()
  })
})
