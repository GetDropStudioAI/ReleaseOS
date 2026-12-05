import AxeBuilder from '@axe-core/playwright'
import { expect, test, type Page, type Route } from '@playwright/test'
import { closeStrayContexts, openPage, primaryNav, signIn } from './support'

// REOS-203: Billing (Management) and the public price list at /pricing. The e2e host runs with billing off (Billing:Enabled is false, so every module is available and nothing is limited for the other specs), so the
// /billing calls of the signed-in screen are answered by a recorded, stateful fake that follows the real service's rules (a trial, a subscription with If-Match, an add-on, a credit pack, a refusal, a stale version) and
// every write the screen makes is recorded. The spec proves what a person sees: the phase as a word, usage against the limits, a dialog that states the price before anything is bought, the server's refusal word for word
// with the way up, the plan limit message where a person is added with a link to Billing, and axe-clean pages in light and dark. /pricing is the REAL, public endpoint, signed out.
// The real behaviour (the rules, the provider, the limits, the audit rows) is the backend's BillingApiTests and PlanLimits tests. No checkbox and no switch anywhere.

const TAGS = ['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'best-practice']
const stamp = Date.now() % 1_000_000

test.afterAll(async ({ browser }) => closeStrayContexts(browser))

async function scan(page: Page, where: string) {
  const r = await new AxeBuilder({ page }).withTags(TAGS).analyze()
  const bad = r.violations.filter(v => v.impact === 'serious' || v.impact === 'critical')
  expect(bad, `axe on ${where}: ${bad.map(v => `${v.id}: ${v.nodes.slice(0, 3).map(n => n.target.join(' ')).join(', ')}`).join('; ')}`).toEqual([])
}

type Call = { method: string; path: string; ifMatch: string | null; body: Record<string, unknown> | null }
type Phase = 'None' | 'Trial' | 'Active' | 'Grace'
type Json = Record<string, unknown>

const PLANS = [
  { key: 'team', name: 'Team', summary: 'One team or programme.', rank: 1, maxWorkspaces: 1, includedBuilderSeats: 5, features: [] as string[], includedModules: [] as string[], annualPriceCents: 600_000, monthlyPriceCents: 60_000, extraSeatAnnualCents: 60_000, extraSeatMonthlyCents: 6_000, selfService: true },
  { key: 'business', name: 'Business', summary: 'A multi-team programme.', rank: 2, maxWorkspaces: 5, includedBuilderSeats: 25, features: ['executive-analytics', 'audit-export', 'sso'], includedModules: [] as string[], annualPriceCents: 2_000_000, monthlyPriceCents: 200_000, extraSeatAnnualCents: 48_000, extraSeatMonthlyCents: 4_800, selfService: true },
  { key: 'enterprise', name: 'Enterprise', summary: 'The whole organisation. Quoted.', rank: 3, maxWorkspaces: 50, includedBuilderSeats: 100, features: ['sso', 'scim'], includedModules: ['cab'], annualPriceCents: 6_000_000, monthlyPriceCents: 600_000, extraSeatAnnualCents: 36_000, extraSeatMonthlyCents: 3_600, selfService: false },
]
const ADD_ONS = [{ moduleKey: 'cab', name: 'CAB module', annualPriceCents: 240_000, monthlyPriceCents: 24_000 }, { moduleKey: 'ai', name: 'AI module', annualPriceCents: 120_000, monthlyPriceCents: 12_000 }]
const PACKS = [{ key: 'pack-500', name: '500 AI credits', credits: 500, priceCents: 5_000 }, { key: 'pack-2500', name: '2,500 AI credits', credits: 2_500, priceCents: 20_000 }]
const NOW = '2026-12-05T12:00:00Z'
const iso = (days: number) => new Date(Date.parse(NOW) + days * 86_400_000).toISOString().replace('.000Z', 'Z')

interface FakeOptions { enabled?: boolean; phase?: Phase; plan?: string; builders?: number; workspaces?: number; refuse?: { guard: string; message: string; items?: string[]; status?: number }; extraSeats?: number }

/** A stateful stand-in for GET and POST /api/v1/billing: the same shapes and the same rules the real service applies, kept short. */
async function fakeBilling(page: Page, o: FakeOptions = {}) {
  const calls: Call[] = []
  const st = { enabled: o.enabled ?? true, phase: (o.phase ?? 'None') as Phase, plan: o.plan ?? 'business', interval: 'Annual', version: o.phase && o.phase !== 'None' ? 3 : 0, extraSeats: o.extraSeats ?? 0, ai: false, cab: false, pending: null as string | null, everTrialed: false,
    invoices: [] as Json[], workspaceCount: o.workspaces ?? 1 }
  const plan = (k: string) => PLANS.find(p => p.key === k)!
  const held = () => (st.phase === 'None' ? PLANS[0] : plan(st.plan))
  const summary = () => {
    const h = held(), good = st.phase === 'Trial' || st.phase === 'Active', holds = good || st.phase === 'Grace'
    const eff = holds ? h : PLANS[0]
    const builders = o.builders ?? 3
    const change = (p: typeof PLANS[number]) => !holds ? 'subscribe' : p.key === h.key ? 'current' : p.rank > h.rank ? 'upgrade' : 'downgrade'
    const blocked = (p: typeof PLANS[number]) => !p.selfService ? `${p.name} is quoted: ask for a quote`
      : holds && p.rank < h.rank && st.workspaceCount > p.maxWorkspaces ? `${p.name} includes ${p.maxWorkspaces} workspace and you have ${st.workspaceCount}: archive ${st.workspaceCount - p.maxWorkspaces} first.` : null
    const sub = st.phase === 'None' ? null : { id: 's1', planKey: h.key, planName: h.name, status: st.phase === 'Trial' ? 'Trialing' : st.phase === 'Grace' ? 'PastDue' : 'Active', phase: st.phase, billingInterval: st.interval, extraBuilderSeats: st.extraSeats,
      trialEndsAt: st.phase === 'Trial' ? iso(14) : null, periodEndsAt: st.phase === 'Active' ? iso(200) : null, graceEndsAt: st.phase === 'Grace' ? iso(5) : null, pendingPlanKey: st.pending, pendingPlanName: st.pending ? plan(st.pending).name : null,
      pendingChangeAt: st.pending ? iso(200) : null, canceledAt: null, version: st.version }
    return {
      billingEnabled: st.enabled, provider: 'sandbox', currency: 'USD', tenantId: 't1', tenantName: 'Acme Corp', subscription: sub, phase: st.phase, effectivePlan: eff,
      usage: { workspacesUsed: st.workspaceCount, workspaceLimit: eff.maxWorkspaces, builderSeatsUsed: builders, builderSeatLimit: eff.includedBuilderSeats + (holds ? st.extraSeats : 0), includedBuilderSeats: eff.includedBuilderSeats, extraBuilderSeats: holds ? st.extraSeats : 0 },
      planOptions: PLANS.map(p => ({ plan: p, current: holds && p.key === h.key, change: change(p), blocked: blocked(p) })),
      addOns: ADD_ONS.map(a => {
        const active = a.moduleKey === 'ai' ? st.ai : st.cab
        const entitled = good && (active || st.phase === 'Trial')
        return { moduleKey: a.moduleKey, name: a.name, active: active && good, includedByPlan: false, entitled, reason: entitled ? null : `The ${eff.name} plan does not include the ${a.name}. Add it under Billing`, annualPriceCents: a.annualPriceCents, monthlyPriceCents: a.monthlyPriceCents, purchasable: good }
      }),
      creditPacks: PACKS, invoices: st.invoices, workspaces: [{ id: 'w1', name: 'Payments EMEA' }, { id: 'w2', name: 'Platform' }], canStartTrial: st.enabled && st.phase === 'None' && !st.everTrialed, trialDays: 14, graceDays: 7, now: NOW,
    }
  }
  const invoice = (kind: string, description: string, amountCents: number, extra: Json = {}) => st.invoices.unshift({ id: `i${st.invoices.length + 1}`, reference: `INV-${1000 + st.invoices.length}`, kind, itemKey: null, workspaceName: null, description, amountCents, currency: 'USD', status: 'Paid', issuedAt: NOW, paidAt: NOW, ...extra })

  await page.route('**/api/v1/billing**', async (route: Route) => {
    const req = route.request(), url = new URL(req.url()), m = req.method()
    if (url.pathname.endsWith('/billing/prices')) return route.fallback()
    if (m === 'GET') return route.fulfill({ json: summary() })
    const body = req.postData() ? JSON.parse(req.postData()!) as Json : null
    const ifMatch = req.headers()['if-match'] ?? null
    calls.push({ method: m, path: url.pathname, ifMatch, body })
    const refuse = (status: number, j: Json) => route.fulfill({ status, json: j })
    if (o.refuse) return refuse(o.refuse.status ?? 422, { guard: o.refuse.guard, message: o.refuse.message, items: o.refuse.items ?? [], failures: [] })
    if (ifMatch !== null && Number(ifMatch) !== st.version) return refuse(409, { message: 'The record changed since you loaded it', current: { version: st.version } })
    const p = url.pathname
    if (p.endsWith('/billing/trial')) { st.phase = 'Trial'; st.plan = String(body?.planKey); st.version = 1; st.everTrialed = true; st.cab = true; st.ai = true }
    else if (p.endsWith('/billing/subscription')) {
      const pl = plan(String(body?.planKey)); st.phase = 'Active'; st.plan = pl.key; st.interval = String(body?.interval); st.version += 1; st.extraSeats = Number(body?.extraBuilderSeats ?? 0)
      invoice('Plan', `${pl.name}, ${st.interval.toLowerCase()}`, st.interval === 'Monthly' ? pl.monthlyPriceCents : pl.annualPriceCents)
    }
    else if (p.endsWith(':change-plan')) { if (body?.planKey === st.plan) st.pending = null; else if (plan(String(body?.planKey)).rank < plan(st.plan).rank) st.pending = String(body?.planKey); else st.plan = String(body?.planKey); st.version += 1 }
    else if (p.endsWith(':cancel') && p.includes('/add-ons/')) { if (p.includes('/ai:')) st.ai = false; else st.cab = false }
    else if (p.includes('/add-ons/') && p.endsWith(':add')) { const ai = p.includes('/ai:'); if (ai) st.ai = true; else st.cab = true; invoice('AddOn', `${ai ? 'AI module' : 'CAB module'} add-on`, ai ? 120_000 : 240_000) }
    else if (p.endsWith('/billing/credit-packs')) { const pk = PACKS.find(x => x.key === body?.packKey)!; invoice('CreditPack', pk.name, pk.priceCents, { workspaceName: body?.workspaceId === 'w2' ? 'Platform' : 'Payments EMEA' }) }
    else if (p.endsWith('/billing/seats')) { st.extraSeats = Number(body?.extraBuilderSeats); st.version += 1 }
    else if (p.endsWith('/billing/subscription:cancel') || p.endsWith(':cancel')) { st.phase = 'None'; st.version = 0 }
    return route.fulfill({ json: summary() })
  })
  return { calls, st }
}

const chipOf = (page: Page) => page.getByRole('region', { name: 'Current plan' })
const plansCard = (page: Page, name: string) => page.getByRole('group', { name: `${name} plan` })
async function openBilling(page: Page) {
  await openPage(page, '/billing')
  await expect(page.getByRole('heading', { level: 2, name: 'Current plan' }).or(page.getByRole('heading', { level: 2, name: 'Plans' })).first()).toBeVisible()
}

test('a Viewer has no Billing entry and no billing call is made; an RTE sees Billing in Management', async ({ page }) => {
  const calls: string[] = []
  page.on('request', r => { const p = new URL(r.url()).pathname; if (p.startsWith('/api/v1/billing') && !p.endsWith('/prices')) calls.push(`${r.method()} ${p}`) })
  await signIn(page, `bill-viewer-${stamp}@example.com`, 'Viewer')
  await expect(primaryNav(page).getByRole('link', { name: 'Billing' })).toHaveCount(0)
  await page.goto('/billing')
  await expect(page.getByText('You cannot manage billing')).toBeVisible()
  await page.waitForTimeout(400)
  expect(calls).toEqual([])
  await page.evaluate(() => fetch('/auth/logout', { method: 'POST' }))
  await signIn(page, `bill-rte-nav-${stamp}@example.com`, 'RTE')
  await expect(primaryNav(page).getByRole('link', { name: 'Billing' })).toBeVisible()
})

test('with billing off the screen says so, nothing can be bought, and the plans are shown for information', async ({ page }) => {
  await fakeBilling(page, { enabled: false })
  await signIn(page, `bill-off-${stamp}@example.com`, 'RTE')
  await openBilling(page)
  await expect(page.getByText('Billing is off on this installation', { exact: true })).toBeVisible()
  await expect(page.getByText('Every module is available and nothing is limited.')).toBeVisible()
  await expect(page.getByRole('button', { name: /Subscribe|Buy|Add|Upgrade|Start free trial/ })).toHaveCount(0)
  await expect(plansCard(page, 'Business')).toContainText('USD 20,000 a year')
  await expect(page.locator('input[type=checkbox], input[type=radio], [role=switch]')).toHaveCount(0)
})

test('start a trial, then subscribe: each asks first with the price, sends the right body and version, and the status is a word', async ({ page }) => {
  const f = await fakeBilling(page, { phase: 'None' })
  await signIn(page, `bill-trial-${stamp}@example.com`, 'RTE')
  await openBilling(page)
  await expect(page.getByText('You have no plan yet')).toBeVisible()
  await expect(chipOf(page)).toContainText('No plan')
  await expect(plansCard(page, 'Enterprise')).toContainText('Quoted')
  await expect(plansCard(page, 'Enterprise')).toContainText('Talk to us')
  await expect(plansCard(page, 'Enterprise').getByRole('button')).toHaveCount(0)

  await plansCard(page, 'Business').getByRole('button', { name: 'Start free trial (14 days)' }).click()
  const trial = page.getByRole('dialog', { name: 'Start the Business trial?' })
  await expect(trial).toContainText('14-day free trial of Business')
  await expect(trial).toContainText('No payment is taken')
  await trial.getByRole('button', { name: 'Cancel' }).click()
  expect(f.calls).toEqual([])
  await plansCard(page, 'Business').getByRole('button', { name: 'Start free trial (14 days)' }).click()
  await page.getByRole('dialog', { name: 'Start the Business trial?' }).getByRole('button', { name: 'Start free trial (14 days)' }).click()
  await expect(chipOf(page)).toContainText('Trial: 14 days left')
  expect(f.calls).toEqual([{ method: 'POST', path: '/api/v1/billing/trial', ifMatch: null, body: { planKey: 'business' } }])
  await expect(page.getByText('Your trial ends 19 Dec 2026 UTC')).toBeVisible()

  // during the trial every plan is bought with Subscribe; the dialog has the interval as a select, the price, and the charge
  await plansCard(page, 'Business').getByRole('button', { name: 'Subscribe' }).click()
  const dlg = page.getByRole('dialog', { name: 'Subscribe to Business?' })
  await expect(dlg).toContainText('billed annual at USD 20,000 a year')
  await dlg.getByLabel('Billing interval').selectOption('Monthly')
  await expect(dlg).toContainText('billed monthly at USD 2,000 a month')
  await expect(dlg).toContainText('You are charged USD 2,000 now and the trial becomes a paid plan')
  await dlg.getByRole('button', { name: 'Subscribe and pay USD 2,000' }).click()
  await expect(chipOf(page)).toContainText('Active')
  expect(f.calls[1]).toEqual({ method: 'POST', path: '/api/v1/billing/subscription', ifMatch: '1', body: { planKey: 'business', interval: 'Monthly', extraBuilderSeats: 0 } })
  await expect(page.getByRole('table', { name: 'Invoices' })).toContainText('INV-1000')
  await expect(page.getByRole('table', { name: 'Invoices' })).toContainText('USD 2,000')
  await expect(plansCard(page, 'Business')).toContainText('Current plan')
  await expect(plansCard(page, 'Team').getByRole('button', { name: 'Downgrade at the end of the period' })).toBeVisible()
})

test('usage says used of limit and over the limit in words, with the free note; buying seats asks first with the price and sends the version', async ({ page }) => {
  const f = await fakeBilling(page, { phase: 'Active', builders: 27 })
  await signIn(page, `bill-seats-${stamp}@example.com`, 'RTE')
  await openBilling(page)
  await expect(page.getByRole('group', { name: 'Builder seats' })).toContainText('27 of 25 builder seats used: over the limit')
  await expect(page.getByRole('group', { name: 'Workspaces' })).toContainText('1 of 5 workspaces used')
  await expect(page.getByText('Approvers and viewers are free.').first()).toBeVisible()
  await expect(page.getByText('Over the builder seat limit')).toBeVisible()
  await expect(page.getByText('Nothing is switched off', { exact: false }).first()).toBeVisible()
  await expect(page.getByRole('progressbar', { name: 'Builder seats used' })).toHaveAttribute('aria-valuenow', '100')

  const seatsPanel = page.getByRole('region', { name: 'Extra builder seats' })
  // 27 builders on 25 included seats: the control starts at the 2 extra seats the server needs, and one more is a click away
  await expect(page.getByRole('spinbutton', { name: 'Extra builder seats' })).toHaveValue('2')
  await page.getByRole('button', { name: 'Add one extra seat' }).click()
  await expect(page.getByRole('spinbutton', { name: 'Extra builder seats' })).toHaveValue('3')
  await expect(page.getByRole('button', { name: 'Remove one extra seat' })).toBeEnabled()
  await seatsPanel.getByRole('button', { name: 'Buy seats' }).click()
  const dlg = page.getByRole('dialog', { name: 'Buy seats?' })
  await expect(dlg).toContainText('3 extra builder seats at USD 480 a year each, USD 1,440 a year in all')
  await expect(dlg).toContainText('You are charged USD 1,440 now')
  await dlg.getByRole('button', { name: 'Cancel' }).click()
  expect(f.calls).toEqual([])
  await seatsPanel.getByRole('button', { name: 'Buy seats' }).click()
  await page.getByRole('dialog', { name: 'Buy seats?' }).getByRole('button', { name: 'Buy seats' }).click()
  await expect(page.getByRole('group', { name: 'Builder seats' })).toContainText('27 of 28 builder seats used')
  expect(f.calls).toEqual([{ method: 'PUT', path: '/api/v1/billing/seats', ifMatch: '3', body: { extraBuilderSeats: 3 } }])
})

test('an add-on is added and cancelled through dialogs that say the price and the effect; a credit pack is bought for a chosen workspace', async ({ page }) => {
  const f = await fakeBilling(page, { phase: 'Active' })
  await signIn(page, `bill-addon-${stamp}@example.com`, 'RTE')
  await openBilling(page)
  const table = page.getByRole('table', { name: 'Add-on modules' })
  await expect(table.locator('tbody tr', { hasText: 'AI module' })).toContainText('Not added')

  // credit packs need the AI add-on: disabled, with the reason in words
  await expect(page.getByRole('button', { name: 'Buy 500 AI credits' })).toBeDisabled()
  await expect(page.getByText('does not include the AI module', { exact: false }).first()).toBeVisible()

  await page.getByRole('button', { name: 'Add AI module' }).click()
  const add = page.getByRole('dialog', { name: 'Add the AI module?' })
  await expect(add).toContainText('USD 1,200 a year')
  await expect(add).toContainText('You are charged USD 1,200 now')
  await add.getByRole('button', { name: 'Cancel' }).click()
  expect(f.calls).toEqual([])
  await page.getByRole('button', { name: 'Add AI module' }).click()
  await page.getByRole('dialog', { name: 'Add the AI module?' }).getByRole('button', { name: 'Add' }).click()
  await expect(table.locator('tbody tr', { hasText: 'AI module' })).toContainText('Active')
  expect(f.calls).toEqual([{ method: 'POST', path: '/api/v1/billing/add-ons/ai:add', ifMatch: null, body: {} }])

  await page.getByLabel('Workspace for the credits').selectOption({ label: 'Platform' })
  await page.getByRole('button', { name: 'Buy 500 AI credits' }).click()
  const pack = page.getByRole('dialog', { name: 'Buy 500 AI credits?' })
  await expect(pack).toContainText('USD 50')
  await expect(pack).toContainText('Platform')
  await pack.getByRole('button', { name: 'Buy for USD 50' }).click()
  expect(f.calls[1]).toEqual({ method: 'POST', path: '/api/v1/billing/credit-packs', ifMatch: null, body: { packKey: 'pack-500', workspaceId: 'w2' } })
  await expect(page.getByRole('table', { name: 'Invoices' })).toContainText('500 AI credits')
  await expect(page.getByRole('table', { name: 'Invoices' })).toContainText('For Platform')

  await page.getByRole('button', { name: 'Cancel add-on: AI module' }).click()
  const cancel = page.getByRole('dialog', { name: 'Cancel the AI module?' })
  await expect(cancel).toContainText('switched off in every workspace')
  await expect(cancel).toContainText('data is kept')
  await cancel.getByRole('button', { name: 'Cancel add-on' }).click()
  await expect(table.locator('tbody tr', { hasText: 'AI module' })).toContainText('Not added')
})

test('a downgrade that does not fit says why beside a disabled button; one that fits says when it applies and can be kept; cancel is destructive and asks first', async ({ page }) => {
  const f = await fakeBilling(page, { phase: 'Active', workspaces: 2 })
  await signIn(page, `bill-down-${stamp}@example.com`, 'RTE')
  await openBilling(page)
  await expect(page.getByRole('region', { name: 'Extra builder seats' }).getByRole('button', { name: 'Buy seats' })).toBeDisabled()   // nothing changed yet, and the reason is beside it
  await expect(page.getByText('Change the number first.')).toBeVisible()
  await expect(plansCard(page, 'Team').getByRole('button', { name: /Downgrade/ })).toBeDisabled()
  await expect(plansCard(page, 'Team')).toContainText('Team includes 1 workspace and you have 2: archive 1 first.')
  await page.unroute('**/api/v1/billing**')
  const g = await fakeBilling(page, { phase: 'Active', workspaces: 1 })
  await page.reload()
  await plansCard(page, 'Team').getByRole('button', { name: /Downgrade/ }).click()
  const dlg = page.getByRole('dialog', { name: 'Downgrade to Team?' })
  await expect(dlg).toContainText('on 23 Jun 2027 UTC')
  await dlg.getByRole('button', { name: 'Downgrade at the end of the period' }).click()
  await expect(page.getByText('Changes to Team on 23 Jun 2027 UTC')).toBeVisible()
  expect(g.calls[0]).toEqual({ method: 'POST', path: '/api/v1/billing/subscription:change-plan', ifMatch: '3', body: { planKey: 'team' } })
  await page.getByRole('button', { name: 'Keep Business' }).click()
  await expect(page.getByText('Changes to Team', { exact: false })).toHaveCount(0)
  expect(g.calls[1]).toMatchObject({ path: '/api/v1/billing/subscription:change-plan', body: { planKey: 'business' } })

  await page.getByRole('button', { name: 'Cancel subscription' }).click()
  const c = page.getByRole('dialog', { name: 'Cancel the subscription?' })
  await expect(c).toContainText('Add-on modules switch off in every workspace')
  await expect(c).toContainText('data is kept')
  await c.getByRole('button', { name: 'Cancel', exact: true }).click()
  expect(g.calls.length).toBe(2)
  expect(f.calls).toEqual([])
})

test('a refusal is shown word for word with the way up, a stale version reloads, and a failed payment stops plan changes and offers Reconcile', async ({ page }) => {
  const msg = 'Your Team plan includes 5 builder seats and 5 are in use. Release managers, RTEs and governance officers use a seat; approvers and viewers are free. Under Billing you can buy extra builder seats or upgrade to Business (25 builder seats), or move someone to Viewer.'
  await fakeBilling(page, { phase: 'Trial', refuse: { guard: 'PlanBuilderSeatLimit', message: msg, items: ['buy-seats', 'upgrade:business'] } })
  await signIn(page, `bill-refuse-${stamp}@example.com`, 'RTE')
  await openBilling(page)
  await plansCard(page, 'Team').getByRole('button', { name: 'Subscribe' }).click()
  await page.getByRole('dialog', { name: 'Subscribe to Team?' }).getByRole('button', { name: /^Subscribe and pay/ }).click()
  const note = page.locator('.os-notice', { hasText: 'Builder seat limit reached' })
  await expect(note).toContainText(msg)
  await note.getByRole('button', { name: 'Buy seats' }).click()
  await expect(page.getByRole('heading', { level: 2, name: 'Extra builder seats' })).toBeFocused()
  await expect(note.getByRole('button', { name: 'See Business' })).toBeVisible()

  await page.unroute('**/api/v1/billing**')
  await fakeBilling(page, { phase: 'Active', refuse: { guard: 'x', message: 'x', status: 409 } })
  await page.reload()
  await page.getByRole('button', { name: 'Add AI module' }).click()
  await page.getByRole('dialog', { name: 'Add the AI module?' }).getByRole('button', { name: 'Add' }).click()
  await expect(page.getByText('Someone else changed this first')).toBeVisible()
  await page.getByRole('button', { name: 'Use theirs' }).click()
  await expect(page.getByText('Someone else changed this first')).toHaveCount(0)

  await page.unroute('**/api/v1/billing**')
  const g = await fakeBilling(page, { phase: 'Grace' })
  await page.reload()
  await expect(chipOf(page)).toContainText('Payment failed: grace until 10 Dec 2026 UTC')
  await expect(page.locator('.os-notice', { hasText: 'Payment failed: grace until' })).toContainText('Paying the open invoice restores your plan')
  await expect(plansCard(page, 'Team').getByRole('button', { name: 'Subscribe' })).toBeDisabled()
  await expect(plansCard(page, 'Team')).toContainText('Paying the open invoice restores everything')
  await page.getByRole('button', { name: 'Reconcile with provider' }).click()
  await expect.poll(() => g.calls.map(c => c.path)).toContain('/api/v1/billing:reconcile')
})

test('where a person is added the plan limit shows the server’s message with a link to Billing (members, workspaces, a module the plan lacks)', async ({ page }) => {
  const seatMsg = 'Your Team plan includes 5 builder seats and 5 are in use. Release managers, RTEs and governance officers use a seat; approvers and viewers are free. Under Billing you can buy extra builder seats, or move someone to Viewer.'
  const wsMsg = 'Your Team plan includes 1 workspace and 1 is in use, so another cannot be created. Upgrade to Business (5 workspaces) under Billing.'
  await page.route('**/api/v1/workspace/members', async (route: Route) => route.request().method() === 'POST'
    ? route.fulfill({ status: 422, json: { guard: 'PlanBuilderSeatLimit', message: seatMsg, items: ['buy-seats'], failures: [] } }) : route.fallback())
  await page.route('**/api/v1/workspaces', async (route: Route) => route.request().method() === 'POST'
    ? route.fulfill({ status: 422, json: { guard: 'PlanWorkspaceLimit', message: wsMsg, items: ['upgrade:business'], failures: [] } }) : route.fallback())
  await page.route('**/api/v1/modules', async (route: Route) => route.request().method() === 'GET'
    ? route.fulfill({ json: [{ key: 'ai', name: 'AI module', summary: 'AI drafts.', turnsOn: ['Drafts'], enabled: false, entitled: false, entitlementReason: 'The Team plan does not include the AI module. Add it under Billing ( USD 1,200 a year)', planSource: 'Plan', enabledBy: null, enabledAt: null, lastChangedAt: null, version: 0 }] })
    : route.fallback())
  await page.route('**/api/v1/billing**', async (route: Route) => route.request().url().endsWith('/prices') ? route.fallback() : route.fulfill({ status: 404, json: {} }))
  await signIn(page, `bill-limit-${stamp}@example.com`, 'RTE')

  await openPage(page, '/admin?tab=workspace')
  const member = page.getByRole('group', { name: 'Add a member' })
  await member.getByLabel('Email').fill('new.builder@example.com')
  await member.getByLabel(/^Name/).fill('New Builder')
  await member.getByLabel('Role in this workspace').selectOption('RTE')
  await member.getByRole('button', { name: 'Add member' }).click()
  const seat = page.locator('.os-notice', { hasText: 'Builder seat limit reached' })
  await expect(seat).toContainText(seatMsg)
  await expect(seat.getByRole('link', { name: 'See plans and billing' })).toHaveAttribute('href', '/billing?focus=seats')

  const create = page.getByRole('group', { name: 'Create a workspace' })
  await create.getByLabel('Workspace name').fill('Second workspace')
  await create.getByRole('button', { name: 'Create workspace' }).click()
  const ws = page.locator('.os-notice', { hasText: 'Workspace limit reached' })
  await expect(ws).toContainText(wsMsg)
  await expect(ws.getByRole('link', { name: 'See plans and billing' })).toHaveAttribute('href', '/billing?focus=plans')

  await openPage(page, '/admin?tab=modules')
  await expect(page.getByText('The Team plan does not include the AI module.', { exact: false }).first()).toBeVisible()
  await expect(page.getByRole('button', { name: 'Enable AI module' })).toBeDisabled()
  await page.getByRole('link', { name: 'See plans and billing' }).click()
  await expect(page).toHaveURL(/\/billing$/)
  await expect(page.getByRole('heading', { level: 1, name: 'Billing' })).toBeVisible()
})

test('/pricing is public: a signed-out visitor sees the plans, Quoted for Enterprise, add-ons, packs, trial and grace days and the notes, and a sign-in link; it works at phone width', async ({ page }) => {
  await page.goto('/pricing')
  await expect(page.getByRole('heading', { level: 1, name: 'Plans and pricing' })).toBeVisible()
  const plans = page.getByRole('table', { name: 'Plans' })
  await expect(plans.locator('tbody tr', { hasText: /^Team/ })).toContainText('USD 6,000 a year')
  await expect(plans.locator('tbody tr', { hasText: 'Enterprise' })).toContainText('Quoted')
  await expect(page.getByRole('table', { name: 'Add-on modules' })).toContainText('USD 2,400 a year')
  await expect(page.getByRole('table', { name: 'AI credit packs' })).toContainText('2,500')
  await expect(page.getByText('14-day free trial', { exact: false })).toBeVisible()
  await expect(page.getByText('If a payment fails you keep everything for 7 days', { exact: false })).toBeVisible()
  await expect(page.getByText('Approvers and viewers are always free.', { exact: false }).first()).toBeVisible()
  await expect(page.getByRole('link', { name: 'Sign in to start a trial' })).toHaveAttribute('href', '/')
  expect(await page.title()).toContain('Plans and pricing')
  await page.setViewportSize({ width: 375, height: 800 })
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true)
  await expect(page.getByRole('link', { name: 'Sign in to start a trial' })).toBeVisible()
  await page.getByRole('link', { name: 'Sign in to start a trial' }).click()
  await expect(page.locator('input[type=email]')).toBeVisible()
})

for (const scheme of ['light', 'dark'] as const) {
  test(`/pricing, signed out, is axe-clean in ${scheme} mode`, async ({ page }) => {
    await page.emulateMedia({ colorScheme: scheme })
    await page.goto('/pricing')
    await expect(page.getByRole('table', { name: 'Plans' })).toBeVisible()
    await scan(page, `pricing, ${scheme}`)
    await page.setViewportSize({ width: 375, height: 800 })
    await scan(page, `pricing at phone width, ${scheme}`)
  })

  test(`Billing is axe-clean in ${scheme} mode: a trial with its notice, an over-limit notice, a refusal, and an open confirmation`, async ({ page }) => {
    await page.emulateMedia({ colorScheme: scheme })
    await fakeBilling(page, { phase: 'Trial', builders: 27, refuse: { guard: 'PlanBuilderSeatLimit', message: 'Your Business plan includes 25 builder seats and 27 are in use.', items: ['buy-seats'] } })
    await signIn(page, `bill-axe-${scheme}-${stamp}@example.com`, 'RTE')
    await openBilling(page)
    await expect(page.getByText('Your trial ends 19 Dec 2026 UTC')).toBeVisible()
    await expect(page.getByText('Over the builder seat limit')).toBeVisible()
    await scan(page, `Billing, trial with notices, ${scheme}`)
    await plansCard(page, 'Team').getByRole('button', { name: 'Subscribe' }).click()
    await expect(page.getByRole('dialog', { name: 'Subscribe to Team?' })).toBeVisible()
    await scan(page, `Billing, subscribe dialog, ${scheme}`)
    await page.getByRole('dialog').getByRole('button', { name: /^Subscribe and pay/ }).click()
    await expect(page.locator('.os-notice', { hasText: 'Builder seat limit reached' })).toBeVisible()
    await scan(page, `Billing, refusal, ${scheme}`)
  })
}

test('Billing in a grace period is axe-clean in both themes', async ({ page }) => {
  await fakeBilling(page, { phase: 'Grace' })
  await signIn(page, `bill-axe-grace-${stamp}@example.com`, 'RTE')
  for (const scheme of ['light', 'dark'] as const) {
    await page.emulateMedia({ colorScheme: scheme })
    await openBilling(page)
    await expect(chipOf(page)).toContainText('Payment failed')
    await scan(page, `Billing, grace, ${scheme}`)
  }
})
