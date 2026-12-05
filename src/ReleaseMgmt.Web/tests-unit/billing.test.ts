// REOS-203: plans, entitlements and billing: money from integer cents, the phase words, days left, what each plan card offers, the confirmation texts, usage, the way up named by a refusal, and the navigation entry.
import assert from 'node:assert/strict'
import { test } from 'node:test'
import { isKnownPath, parsePath } from '../src/route.ts'
import { canAdmin, jumpTargets, navFor, pageName, pathOf } from '../src/shell/nav.ts'
import {
  addOnBlocker, addOnImpact, addOnState, billingHref, canCancel, cancelAddOnImpact, cancelImpact, clampSeats, creditPackBlocker, daysLeft, downgradeImpact, featureName, floorName, focusOf, formatMoney, graceText, ifMatchOf, invoiceState,
  isPlanGuard, minExtraSeats, parseItems, phaseNotice, phaseState, planAction, planFeatureWords, priceText, refusalOf, seatLimitNotice, seatsImpact, seatsLabel, subscribeImpact, trialImpact, trialText, upgradeCharge, upgradeImpact,
  usageState, utcDate, workspaceLimitNotice, type AddOnView, type BillingSummary, type Phase, type PlanOption, type PlanView, type SubscriptionView, type UsageView,
} from '../src/billing/billingLogic.ts'

const plan = (key: string, name: string, rank: number, o: Partial<PlanView> = {}): PlanView => ({
  key, name, summary: `${name} summary`, rank, maxWorkspaces: rank === 1 ? 1 : rank === 2 ? 5 : 50, includedBuilderSeats: rank === 1 ? 5 : rank === 2 ? 25 : 100, features: [], includedModules: [],
  annualPriceCents: rank * 600_000, monthlyPriceCents: rank * 60_000, extraSeatAnnualCents: 60_000, extraSeatMonthlyCents: 6_000, selfService: rank < 3, ...o,
})
const TEAM = plan('team', 'Team', 1), BUSINESS = plan('business', 'Business', 2, { annualPriceCents: 2_000_000, monthlyPriceCents: 200_000, extraSeatAnnualCents: 48_000, extraSeatMonthlyCents: 4_800, features: ['sso', 'audit-export'] }), ENTERPRISE = plan('enterprise', 'Enterprise', 3)
const NOW = '2026-12-05T12:00:00Z'
const sub = (o: Partial<SubscriptionView> = {}): SubscriptionView => ({
  id: 's1', planKey: 'business', planName: 'Business', status: 'Active', phase: 'Active', billingInterval: 'Annual', extraBuilderSeats: 0, trialEndsAt: null, periodEndsAt: '2027-01-01T00:00:00Z', graceEndsAt: null,
  pendingPlanKey: null, pendingPlanName: null, pendingChangeAt: null, canceledAt: null, version: 3, ...o,
})
const usage = (o: Partial<UsageView> = {}): UsageView => ({ workspacesUsed: 2, workspaceLimit: 5, builderSeatsUsed: 10, builderSeatLimit: 25, includedBuilderSeats: 25, extraBuilderSeats: 0, ...o })
const summary = (phase: Phase, o: Partial<BillingSummary> = {}): BillingSummary => ({
  billingEnabled: true, provider: 'sandbox', currency: 'USD', tenantId: 't', tenantName: 'Acme', subscription: phase === 'None' ? null : sub({ phase }), phase, effectivePlan: BUSINESS, usage: usage(),
  planOptions: [TEAM, BUSINESS, ENTERPRISE].map(p => ({ plan: p, current: false, change: 'subscribe', blocked: null }) as PlanOption), addOns: [], creditPacks: [], invoices: [], workspaces: [], canStartTrial: false, trialDays: 14, graceDays: 7, now: NOW, ...o,
})
const opt = (p: PlanView, change: PlanOption['change'], o: Partial<PlanOption> = {}): PlanOption => ({ plan: p, current: change === 'current', change, blocked: null, ...o })
const addOn = (o: Partial<AddOnView> = {}): AddOnView => ({ moduleKey: 'cab', name: 'Change advisory board', active: false, includedByPlan: false, entitled: false, reason: 'Not in your plan', annualPriceCents: 240_000, monthlyPriceCents: 24_000, purchasable: true, ...o })

test('money is formatted from integer cents with the currency, grouping and cents only when there are some', () => {
  assert.equal(formatMoney(600_000, 'USD'), 'USD 6,000')
  assert.equal(formatMoney(5_000, 'USD'), 'USD 50')
  assert.equal(formatMoney(1250, 'EUR'), 'EUR 12.50')
  assert.equal(formatMoney(1205, 'EUR'), 'EUR 12.05')
  assert.equal(formatMoney(5, 'USD'), 'USD 0.05')
  assert.equal(formatMoney(0, 'USD'), 'USD 0')
  assert.equal(formatMoney(123_456_789, 'USD'), 'USD 1,234,567.89')
  assert.equal(formatMoney(-1_500, 'USD'), '-USD 15')
  assert.equal(formatMoney(19.9 * 100, 'USD'), 'USD 19.90', 'a float that is only nearly whole cents is rounded to the nearest cent')
})

test('days left round up, never go below zero and ignore anything that is not a date', () => {
  assert.equal(daysLeft('2026-12-14T12:00:00Z', NOW), 9)
  assert.equal(daysLeft('2026-12-05T20:00:00Z', NOW), 1, 'eight hours left is one day')
  assert.equal(daysLeft('2026-12-05T12:00:00Z', NOW), 0)
  assert.equal(daysLeft('2026-11-01T00:00:00Z', NOW), 0)
  assert.equal(daysLeft(null, NOW), 0)
  assert.equal(daysLeft('nonsense', NOW), 0)
  assert.equal(utcDate('2026-12-05T23:59:59Z'), '5 Dec 2026 UTC')
  assert.equal(utcDate(null), 'not set')
})

test('each phase is a word beside a dot: the trial counts its days, a failed payment names the grace date', () => {
  const trial = phaseState(summary('Trial', { subscription: sub({ status: 'Trialing', phase: 'Trial', trialEndsAt: '2026-12-14T12:00:00Z' }) }))
  assert.deepEqual([trial.word, trial.tone], ['Trial: 9 days left', 'info'])
  assert.equal(phaseState(summary('Trial', { subscription: sub({ phase: 'Trial', trialEndsAt: '2026-12-06T09:00:00Z' }) })).word, 'Trial: 1 day left')
  assert.deepEqual(phaseState(summary('Active')).word, 'Active')
  assert.equal(phaseState(summary('Active')).tone, 'success')
  const grace = phaseState(summary('Grace', { subscription: sub({ phase: 'Grace', status: 'PastDue', graceEndsAt: '2026-12-10T00:00:00Z' }) }))
  assert.deepEqual([grace.word, grace.tone], ['Payment failed: grace until 10 Dec 2026 UTC', 'warning'])
  assert.deepEqual([phaseState(summary('Lapsed')).word, phaseState(summary('Lapsed')).tone], ['Lapsed', 'danger'])
  assert.deepEqual([phaseState(summary('TrialEnded')).word, phaseState(summary('TrialEnded')).tone], ['Trial ended', 'warning'])
  assert.deepEqual([phaseState(summary('None')).word, phaseState(summary('None')).tone], ['No plan', 'neutral'])
  assert.deepEqual([phaseState(summary('Canceled')).word, phaseState(summary('Canceled')).tone], ['Canceled', 'neutral'])
})

test('the phases that need a notice have one, with the action; Active has none; a failed payment says paying the invoice restores everything', () => {
  assert.equal(phaseNotice(summary('Active')), null)
  assert.equal(phaseNotice(summary('Trial', { subscription: sub({ phase: 'Trial', trialEndsAt: '2026-12-14T12:00:00Z' }) }))?.action, 'plans')
  const g = phaseNotice(summary('Grace', { subscription: sub({ phase: 'Grace', graceEndsAt: '2026-12-10T00:00:00Z' }) }))!
  assert.equal(g.action, 'reconcile'); assert.match(g.body, /Paying the open invoice restores/); assert.match(g.title, /10 Dec 2026 UTC/)
  const l = phaseNotice(summary('Lapsed'))!
  assert.equal(l.tone, 'danger'); assert.equal(l.action, 'reconcile'); assert.match(l.body, /nothing is deleted/i)
  assert.equal(phaseNotice(summary('TrialEnded'))?.action, 'plans')
  assert.match(phaseNotice(summary('None', { canStartTrial: true }))!.body, /14-day free trial/)
  assert.doesNotMatch(phaseNotice(summary('None', { canStartTrial: false }))!.body, /free trial/)
  assert.equal(phaseNotice(summary('Canceled'))?.action, 'plans')
  assert.equal(floorName(summary('None').planOptions), 'Team')
})

test('the If-Match of a change is the live subscription’s version, and 0 for none or a canceled one', () => {
  assert.equal(ifMatchOf(summary('Active')), 3)
  assert.equal(ifMatchOf(summary('None')), 0)
  assert.equal(ifMatchOf(summary('Canceled', { subscription: sub({ status: 'Canceled', phase: 'Canceled', version: 9 }) })), 0)
  assert.equal(canCancel(summary('Active')), true)
  assert.equal(canCancel(summary('None')), false)
  assert.equal(canCancel(summary('Canceled', { subscription: sub({ status: 'Canceled', phase: 'Canceled' }) })), false)
  assert.equal(canCancel(summary('Lapsed')), true)
})

test('a plan card offers one action by what the change is, and says why when it cannot', () => {
  const active = { phase: 'Active' as Phase }
  assert.deepEqual(planAction(opt(BUSINESS, 'current'), active), { kind: 'current', label: 'Current plan' })
  assert.equal(planAction(opt(BUSINESS, 'subscribe'), { phase: 'None' }).label, 'Subscribe')
  assert.equal(planAction(opt(BUSINESS, 'upgrade'), active).label, 'Upgrade now')
  assert.equal(planAction(opt(TEAM, 'downgrade'), active).label, 'Downgrade at the end of the period')
  const blocked = planAction(opt(TEAM, 'downgrade', { blocked: 'Team includes 1 workspace and you have 2: archive 1 first.' }), active)
  assert.equal(blocked.kind, 'blocked'); assert.equal(blocked.reason, 'Team includes 1 workspace and you have 2: archive 1 first.'); assert.equal(blocked.label, 'Downgrade at the end of the period')
  const quote = planAction(opt(ENTERPRISE, 'upgrade', { blocked: 'Enterprise is quoted: ask for a quote' }), active)
  assert.deepEqual([quote.kind, quote.label], ['quote', 'Talk to us']); assert.match(quote.reason ?? '', /quoted/)
  // a trial buys any self-service plan with Subscribe, the current one included
  assert.equal(planAction(opt(BUSINESS, 'current'), { phase: 'Trial' }).label, 'Subscribe')
  assert.equal(planAction(opt(TEAM, 'downgrade'), { phase: 'Trial' }).kind, 'subscribe')
  // a failed payment stops every change but keeps the current plan as it is
  assert.equal(planAction(opt(BUSINESS, 'current'), { phase: 'Grace' }).kind, 'current')
  const stopped = planAction(opt(TEAM, 'downgrade'), { phase: 'Grace' })
  assert.equal(stopped.kind, 'blocked'); assert.match(stopped.reason ?? '', /Paying the open invoice restores everything/)
  assert.equal(planAction(opt(TEAM, 'subscribe'), { phase: 'Lapsed' }).kind, 'blocked')
})

test('the confirmations state the price, the charge and the date', () => {
  assert.match(subscribeImpact(BUSINESS, 'Annual', 'USD', 0, false), /billed annual at USD 20,000 a year\. You are charged USD 20,000 now\./)
  assert.match(subscribeImpact(BUSINESS, 'Monthly', 'USD', 2, true), /USD 2,000 a month, plus 2 extra builder seats at USD 96 a month\. You are charged USD 2,096 now and the trial becomes a paid plan/)
  assert.equal(upgradeCharge(TEAM, BUSINESS, 'Annual', 0), 1_400_000)
  assert.equal(upgradeCharge(TEAM, BUSINESS, 'Annual', 3), 1_400_000 + 3 * (48_000 - 60_000), 'extra seats follow the plan’s own seat price')
  assert.equal(upgradeCharge(BUSINESS, TEAM, 'Annual', 0), 0, 'never negative')
  assert.match(upgradeImpact(TEAM, BUSINESS, 'Annual', 'USD', 0), /Moves you from Team to Business now\. You are charged the price difference, USD 14,000/)
  const d = downgradeImpact(BUSINESS, TEAM, '2027-01-01T00:00:00Z', 'USD', 'Annual')
  assert.match(d, /on 1 Jan 2027 UTC/); assert.match(d, /Team costs USD 6,000 a year/)
  assert.match(seatsImpact(3, BUSINESS, 'Annual', 'USD', false), /3 extra builder seats at USD 480 a year each, USD 1,440 a year in all\. You are charged USD 1,440 now/)
  assert.match(seatsImpact(1, BUSINESS, 'Annual', 'USD', true), /Nothing is charged during the trial/)
  assert.match(seatsImpact(-2, BUSINESS, 'Annual', 'USD', false), /Removes 2 extra builder seats\. Nothing is charged/)
  assert.deepEqual([seatsLabel(2), seatsLabel(-1)], ['Buy seats', 'Remove seats'])
  assert.match(trialImpact(BUSINESS, 14, true), /14-day free trial of Business: 5 workspaces and 25 builder seats included, with the add-on modules included\. No payment is taken/)
  assert.match(addOnImpact(addOn(), 'Annual', 'USD', false), /USD 2,400 a year\. You are charged USD 2,400 now/)
  assert.match(addOnImpact(addOn(), 'Annual', 'USD', true), /Nothing is charged during the trial/)
  assert.match(cancelAddOnImpact(addOn()), /switched off in every workspace[\s\S]*data is kept/)
  assert.match(cancelImpact('Active', 'Team'), /Add-on modules switch off[\s\S]*data is kept[\s\S]*Team plan’s limits/)
  assert.match(trialText({ trialDays: 14, trialIncludesAddOns: true }), /14-day free trial, with the add-on modules included/)
  assert.match(graceText({ graceDays: 7 }), /7 days/)
})

test('usage says used of limit in words, flags at and over the limit, and the seats control stays within the server’s bounds', () => {
  assert.deepEqual(usageState(3, 5, 'workspaces'), { used: 3, limit: 5, ratio: 0.6, over: false, atLimit: false, tone: 'success', text: '3 of 5 workspaces used' })
  const at = usageState(5, 5, 'builder seats'); assert.deepEqual([at.atLimit, at.over, at.tone, at.text], [true, false, 'warning', '5 of 5 builder seats used: at the limit'])
  const over = usageState(7, 5, 'builder seats'); assert.deepEqual([over.over, over.ratio, over.tone, over.text], [true, 1, 'danger', '7 of 5 builder seats used: over the limit'])
  assert.equal(usageState(0, 0, 'workspaces').ratio, 0)
  assert.equal(workspaceLimitNotice(usage()), null)
  assert.match(workspaceLimitNotice(usage({ workspacesUsed: 5 }))!.body, /Another cannot be created/)
  assert.equal(seatLimitNotice(usage())!, null)
  const o = seatLimitNotice(usage({ builderSeatsUsed: 27 }))!
  assert.equal(o.tone, 'danger'); assert.match(o.body, /identity provider/); assert.match(o.body, /Nothing is switched off/)
  const u = usage({ builderSeatsUsed: 30, includedBuilderSeats: 25, extraBuilderSeats: 5 })
  assert.equal(minExtraSeats(u), 5)
  assert.equal(clampSeats(2, u), 5); assert.equal(clampSeats(5000, u), 1000); assert.equal(clampSeats(Number.NaN, u), 5); assert.equal(clampSeats(7.9, u), 7)
})

test('add-ons and credit packs say what state they are in and why they cannot be bought', () => {
  assert.deepEqual(addOnState(addOn({ includedByPlan: true, entitled: true }), 'Active'), { word: 'Included in plan', tone: 'success' })
  assert.deepEqual(addOnState(addOn({ active: true, entitled: true }), 'Active'), { word: 'Active', tone: 'success' })
  assert.deepEqual(addOnState(addOn({ entitled: true }), 'Trial'), { word: 'Included in trial', tone: 'info' })
  assert.deepEqual(addOnState(addOn(), 'Active'), { word: 'Not added', tone: 'neutral' })
  assert.equal(addOnBlocker(addOn(), 'Active'), null)
  assert.match(addOnBlocker(addOn({ purchasable: false, includedByPlan: true }), 'Active') ?? '', /part of your plan/)
  assert.match(addOnBlocker(addOn({ purchasable: false }), 'None') ?? '', /Choose a plan first/)
  assert.match(addOnBlocker(addOn({ purchasable: false }), 'Grace') ?? '', /Paying the open invoice/)
  const ai = (o: Partial<AddOnView>) => addOn({ moduleKey: 'ai', name: 'AI module', ...o })
  assert.equal(creditPackBlocker({ phase: 'Active', addOns: [ai({ entitled: true })] }), null)
  assert.equal(creditPackBlocker({ phase: 'Active', addOns: [ai({ entitled: false, reason: 'The Team plan does not include the AI module. Add it under Billing' })] }), 'The Team plan does not include the AI module. Add it under Billing')
  assert.match(creditPackBlocker({ phase: 'Active', addOns: [] }) ?? '', /need the AI module/)
  assert.match(creditPackBlocker({ phase: 'Trial', addOns: [ai({ entitled: true })] }) ?? '', /paid plan in good standing/)
  assert.deepEqual(['Paid', 'Open', 'Failed', 'Void'].map(s => invoiceState(s).tone), ['success', 'warning', 'danger', 'neutral'])
  assert.equal(invoiceState('Odd').word, 'Odd')
})

test('a refusal keeps the server’s message word for word, gets a title from its guard and carries the way up it named', () => {
  assert.deepEqual(parseItems(['upgrade:business', 'buy-seats', 'upgrade:', 'other', 7]), [{ kind: 'upgrade', planKey: 'business' }, { kind: 'seats' }])
  assert.deepEqual(parseItems(undefined), []); assert.deepEqual(parseItems('buy-seats'), [])
  const msg = 'Your Team plan includes 1 workspace and 1 is in use, so another cannot be created. Upgrade to Business (5 workspaces) under Billing.'
  const r = refusalOf({ guard: 'PlanWorkspaceLimit', message: msg, items: ['upgrade:business'] })
  assert.deepEqual([r.title, r.message, r.planLimit], ['Workspace limit reached', msg, true]); assert.deepEqual(r.ways, [{ kind: 'upgrade', planKey: 'business' }])
  assert.equal(refusalOf({ guard: 'PlanBuilderSeatLimit', message: 'x', items: ['buy-seats', 'upgrade:business'] }).title, 'Builder seat limit reached')
  assert.equal(refusalOf({ guard: 'PlanFeatureMissing', message: 'x' }).title, 'Not part of your plan')
  assert.equal(refusalOf({ guard: 'ModuleNotEntitled', message: 'x' }).planLimit, true)
  const other = refusalOf({ guard: 'BillingPaymentFailed', message: 'Card declined. Your plan was not changed' })
  assert.deepEqual([other.planLimit, other.title, other.message], [false, 'The payment failed', 'Card declined. Your plan was not changed'])
  assert.equal(refusalOf(null).message, 'The change was refused.'); assert.equal(refusalOf({ guard: 'Nope', message: '  ' }).title, 'The change was refused')
  assert.deepEqual(['PlanWorkspaceLimit', 'PlanBuilderSeatLimit', 'PlanFeatureMissing'].map(isPlanGuard), [true, true, true]); assert.equal(isPlanGuard('DbRule'), false); assert.equal(isPlanGuard(undefined), false)
  assert.equal(billingHref([{ kind: 'seats' }]), '/billing?focus=seats'); assert.equal(billingHref([{ kind: 'seats' }, { kind: 'upgrade', planKey: 'b' }]), '/billing?focus=plans'); assert.equal(billingHref([]), '/billing?focus=plans')
  assert.equal(focusOf('?focus=seats'), 'seats'); assert.equal(focusOf('?focus=plans'), 'plans'); assert.equal(focusOf('?focus=x'), null); assert.equal(focusOf(''), null)
})

test('the price list words: Quoted for a plan that is not sold online, features by name, modules included', () => {
  assert.equal(priceText(BUSINESS, 'Annual', 'USD'), 'USD 20,000 a year'); assert.equal(priceText(BUSINESS, 'Monthly', 'USD'), 'USD 2,000 a month'); assert.equal(priceText(ENTERPRISE, 'Annual', 'USD'), 'Quoted')
  assert.equal(featureName('sso'), 'Single sign-on'); assert.equal(featureName('siem-streaming'), 'SIEM streaming'); assert.equal(featureName('new-thing'), 'New thing')
  assert.deepEqual(planFeatureWords({ ...BUSINESS, includedModules: ['cab'] }, [{ moduleKey: 'cab', name: 'Change advisory board' }]), ['Single sign-on', 'Audit export', 'Change advisory board module'])
})

test('Billing is an Admin-only entry of the Management group with an icon, at /billing, and a known page', () => {
  const rte = navFor(['RTE']).flatMap(g => g.items), viewer = navFor(['Viewer']).flatMap(g => g.items)
  assert.ok(rte.some(i => i.view === 'billing' && i.label === 'Billing' && i.icon === 'credit-card'))
  assert.ok(!viewer.some(i => i.view === 'billing'))
  assert.equal(navFor(['ReleaseManager']).find(g => g.id === 'management')!.items.some(i => i.view === 'billing'), true)
  assert.equal(navFor(['GovernanceOfficer']).flatMap(g => g.items).some(i => i.view === 'billing'), false)
  assert.equal(pathOf('billing'), '/billing'); assert.equal(pageName('billing'), 'Billing')
  assert.equal(isKnownPath('/billing'), true); assert.equal(parsePath('/billing').view, 'billing')
  assert.ok(jumpTargets(['RTE']).some(t => t.view === 'billing')); assert.equal(canAdmin(['RTE']), true)
})
