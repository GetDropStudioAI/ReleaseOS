import type { Tone } from '../ui/tone.ts'

/**
 * The pure parts of Plans, entitlements and billing (REOS-203, D57): the shapes GET /billing and GET /billing/prices return, the words for each phase, money from integer cents,
 * what each plan card offers, the confirmation texts and how a refused change (422 with a guard and `items`) becomes a notice with the way up. Tested without a browser
 * (tests-unit/billing.test.ts). Money is integer cents everywhere: no floating point is used to add, subtract or format a price.
 */

export type Phase = 'None' | 'Trial' | 'TrialEnded' | 'Active' | 'Grace' | 'Lapsed' | 'Canceled'
export type Interval = 'Monthly' | 'Annual'

export interface PlanView {
  key: string; name: string; summary: string; rank: number; maxWorkspaces: number; includedBuilderSeats: number; features: string[]; includedModules: string[]
  annualPriceCents: number; monthlyPriceCents: number; extraSeatAnnualCents: number; extraSeatMonthlyCents: number; selfService: boolean
}
export interface AddOnPriceView { moduleKey: string; name: string; summary: string; annualPriceCents: number; monthlyPriceCents: number }
export interface CreditPackView { key: string; name: string; credits: number; priceCents: number }
export interface PriceList {
  currency: string; trialDays: number; graceDays: number; trialIncludesAddOns: boolean; billingEnabled: boolean
  plans: PlanView[]; addOns: AddOnPriceView[]; creditPacks: CreditPackView[]; notes: string[]
}
export interface SubscriptionView {
  id: string; planKey: string; planName: string; status: string; phase: Phase; billingInterval: Interval; extraBuilderSeats: number
  trialEndsAt: string | null; periodEndsAt: string | null; graceEndsAt: string | null; pendingPlanKey: string | null; pendingPlanName: string | null; pendingChangeAt: string | null; canceledAt: string | null; version: number
}
export interface UsageView { workspacesUsed: number; workspaceLimit: number; builderSeatsUsed: number; builderSeatLimit: number; includedBuilderSeats: number; extraBuilderSeats: number }
export interface PlanOption { plan: PlanView; current: boolean; change: 'subscribe' | 'upgrade' | 'downgrade' | 'current'; blocked: string | null }
export interface AddOnView {
  moduleKey: string; name: string; active: boolean; includedByPlan: boolean; entitled: boolean; reason: string | null; annualPriceCents: number; monthlyPriceCents: number; purchasable: boolean
}
export interface InvoiceView { id: string; reference: string; kind: string; itemKey: string | null; workspaceName: string | null; description: string; amountCents: number; currency: string; status: string; issuedAt: string; paidAt: string | null }
export interface WorkspaceRef { id: string; name: string }
export interface BillingSummary {
  billingEnabled: boolean; provider: string; currency: string; tenantId: string; tenantName: string; subscription: SubscriptionView | null; phase: Phase; effectivePlan: PlanView; usage: UsageView
  planOptions: PlanOption[]; addOns: AddOnView[]; creditPacks: CreditPackView[]; invoices: InvoiceView[]; workspaces: WorkspaceRef[]; canStartTrial: boolean; trialDays: number; graceDays: number; now: string
}

// ---- money and dates ------------------------------------------------------------------------------------------------------------------

/** "USD 6,000" or "USD 12.50": whole units with thousands separators, cents only when there are some. Integer maths only; a negative amount keeps its sign. */
export function formatMoney(cents: number, currency: string): string {
  const neg = cents < 0
  const abs = Math.abs(Math.round(cents))
  const whole = Math.floor(abs / 100)
  const rest = abs % 100
  const grouped = String(whole).replace(/\B(?=(\d{3})+(?!\d))/g, ',')
  return `${neg ? '-' : ''}${currency} ${grouped}${rest === 0 ? '' : `.${String(rest).padStart(2, '0')}`}`
}

export const intervalWord = (i: Interval): string => (i === 'Monthly' ? 'a month' : 'a year')
export const intervalName = (i: Interval): string => (i === 'Monthly' ? 'Monthly' : 'Annual')
export const planPrice = (p: PlanView, i: Interval): number => (i === 'Monthly' ? p.monthlyPriceCents : p.annualPriceCents)
export const seatPrice = (p: PlanView, i: Interval): number => (i === 'Monthly' ? p.extraSeatMonthlyCents : p.extraSeatAnnualCents)
export const addOnPrice = (a: { annualPriceCents: number; monthlyPriceCents: number }, i: Interval): number => (i === 'Monthly' ? a.monthlyPriceCents : a.annualPriceCents)

const MONTHS = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec']
/** "5 Dec 2026 UTC": a date in words, in UTC and labelled (D44). Anything that is not a date reads "not set". */
export function utcDate(iso: string | null | undefined): string {
  if (!iso) return 'not set'
  const t = Date.parse(iso)
  if (Number.isNaN(t)) return 'not set'
  const d = new Date(t)
  return `${d.getUTCDate()} ${MONTHS[d.getUTCMonth()]} ${d.getUTCFullYear()} UTC`
}

/** Whole days from `now` to `end`, rounded up and never below 0: a trial that ends in 20 hours has 1 day left. */
export function daysLeft(endIso: string | null | undefined, nowIso: string): number {
  if (!endIso) return 0
  const end = Date.parse(endIso), now = Date.parse(nowIso)
  if (Number.isNaN(end) || Number.isNaN(now) || end <= now) return 0
  return Math.ceil((end - now) / 86_400_000)
}
export const daysText = (n: number): string => `${n} ${n === 1 ? 'day' : 'days'}`

// ---- the phase ------------------------------------------------------------------------------------------------------------------------

export interface PhaseState { word: string; tone: Tone; detail: string }

/** The current plan's status as a word beside a dot: never colour alone. */
export function phaseState(s: Pick<BillingSummary, 'phase' | 'subscription' | 'now' | 'effectivePlan'>): PhaseState {
  const sub = s.subscription
  switch (s.phase) {
    case 'Trial': return { word: `Trial: ${daysText(daysLeft(sub?.trialEndsAt, s.now))} left`, tone: 'info', detail: `The ${sub?.planName ?? s.effectivePlan.name} trial ends ${utcDate(sub?.trialEndsAt)}.` }
    case 'Active': return { word: 'Active', tone: 'success', detail: sub?.periodEndsAt ? `Paid until ${utcDate(sub.periodEndsAt)}.` : 'Paid.' }
    case 'Grace': return { word: `Payment failed: grace until ${utcDate(sub?.graceEndsAt)}`, tone: 'warning', detail: 'Everything still works until the grace period ends.' }
    case 'Lapsed': return { word: 'Lapsed', tone: 'danger', detail: `The grace period ended${sub?.graceEndsAt ? ` on ${utcDate(sub.graceEndsAt)}` : ''}. The ${s.effectivePlan.name} plan’s limits apply and add-on modules are off.` }
    case 'TrialEnded': return { word: 'Trial ended', tone: 'warning', detail: `The trial ended ${utcDate(sub?.trialEndsAt)}. The ${s.effectivePlan.name} plan’s limits apply and add-on modules are off.` }
    case 'Canceled': return { word: 'Canceled', tone: 'neutral', detail: `Canceled${sub?.canceledAt ? ` on ${utcDate(sub.canceledAt)}` : ''}. The ${s.effectivePlan.name} plan’s limits apply and add-on modules are off.` }
    default: return { word: 'No plan', tone: 'neutral', detail: `Nothing is bought yet, so the ${s.effectivePlan.name} plan’s limits apply and add-on modules are off.` }
  }
}

export const PAYMENT_REASON = 'The last payment failed. Paying the open invoice restores everything; until then plans cannot be changed.'

export interface PhaseNotice { tone: Tone; title: string; body: string; action: 'plans' | 'reconcile' | null }

/** The notice a phase needs (null for Active and Canceled-with-nothing-to-say): what happened, what still works, and what to do. */
export function phaseNotice(s: Pick<BillingSummary, 'phase' | 'subscription' | 'now' | 'effectivePlan' | 'canStartTrial' | 'trialDays' | 'graceDays' | 'planOptions'>): PhaseNotice | null {
  const sub = s.subscription
  const floor = floorName(s.planOptions)
  switch (s.phase) {
    case 'Trial': return { tone: 'info', title: `Your trial ends ${utcDate(sub?.trialEndsAt)}`, body: `${daysText(daysLeft(sub?.trialEndsAt, s.now))} left on the ${sub?.planName ?? s.effectivePlan.name} plan. Subscribe before then to keep it and any add-on modules; after that the ${floor} plan’s limits apply and add-on modules switch off.`, action: 'plans' }
    case 'Grace': return { tone: 'warning', title: `Payment failed: grace until ${utcDate(sub?.graceEndsAt)}`, body: `Everything still works. Paying the open invoice restores your plan; if it is not paid by then the plan lapses, add-on modules switch off and the ${floor} plan’s limits apply. Your data is kept. Use Reconcile with provider once it is paid.`, action: 'reconcile' }
    case 'Lapsed': return { tone: 'danger', title: 'Your plan has lapsed', body: `The grace period ended${sub?.graceEndsAt ? ` on ${utcDate(sub.graceEndsAt)}` : ''}. The ${s.effectivePlan.name} plan’s limits apply and add-on modules are off; nothing is deleted. Paying the open invoice restores everything. Use Reconcile with provider once it is paid.`, action: 'reconcile' }
    case 'TrialEnded': return { tone: 'warning', title: 'Your trial has ended', body: `The ${s.effectivePlan.name} plan’s limits apply and add-on modules are off. Subscribe to a plan to bring them back.`, action: 'plans' }
    case 'None': return { tone: 'info', title: 'You have no plan yet', body: s.canStartTrial ? `The ${s.effectivePlan.name} plan’s limits apply and add-on modules are off. Start a ${s.trialDays}-day free trial, or choose a plan.` : `The ${s.effectivePlan.name} plan’s limits apply and add-on modules are off. Choose a plan.`, action: 'plans' }
    case 'Canceled': return { tone: 'neutral', title: 'Your subscription is canceled', body: `The ${s.effectivePlan.name} plan’s limits apply and add-on modules are off; your data is kept. Choose a plan to bring them back.`, action: 'plans' }
    default: return null
  }
}

/** The plan the limits fall back to when nothing is held: the lowest-ranked plan on offer. */
export const floorName = (options: PlanOption[]): string => [...options].sort((a, b) => a.plan.rank - b.plan.rank)[0]?.plan.name ?? 'Team'

/** The interval the tenant pays on; Annual until one is chosen. */
export const intervalOf = (s: Pick<BillingSummary, 'subscription'>): Interval => s.subscription?.billingInterval === 'Monthly' ? 'Monthly' : 'Annual'

/**
 * The If-Match of a subscription change: the live subscription's version, or 0 when there is none. A canceled subscription is still returned as `subscription` (its history) but the server
 * treats it as no live subscription, so a new subscribe on top of it expects 0.
 */
export const ifMatchOf = (s: Pick<BillingSummary, 'subscription'>): number => (s.subscription && s.subscription.status !== 'Canceled' ? s.subscription.version : 0)

/** Seats, add-ons and cancel need a subscription; seats and add-ons also need it in good standing. */
export const inGoodStanding = (phase: Phase): boolean => phase === 'Trial' || phase === 'Active'
export const canCancel = (s: Pick<BillingSummary, 'subscription' | 'phase'>): boolean => s.subscription !== null && s.subscription.status !== 'Canceled' && s.phase !== 'None' && s.phase !== 'Canceled'

// ---- usage ---------------------------------------------------------------------------------------------------------------------------

export interface UsageState { used: number; limit: number; ratio: number; over: boolean; atLimit: boolean; tone: Tone; text: string }
/** "3 of 5 used", "5 of 5 used: at the limit", "7 of 5 used: over the limit". The bar is full at or over the limit. */
export function usageState(used: number, limit: number, what: string): UsageState {
  const over = used > limit, atLimit = used >= limit
  const ratio = limit <= 0 ? (used > 0 ? 1 : 0) : Math.min(1, used / limit)
  const text = over ? `${used} of ${limit} ${what} used: over the limit` : atLimit ? `${used} of ${limit} ${what} used: at the limit` : `${used} of ${limit} ${what} used`
  return { used, limit, ratio, over, atLimit, tone: over ? 'danger' : atLimit ? 'warning' : 'success', text }
}

export const FREE_NOTE = 'Approvers and viewers are free. Only Release Managers, RTEs and Governance Officers use a builder seat.'
export const OVER_NOTE = 'People provisioned by your identity provider can take you over the limit. Nothing is switched off: you cannot add more people in these roles until you buy seats, upgrade, or move someone to Viewer.'

export function workspaceLimitNotice(u: UsageView): PhaseNotice | null {
  if (u.workspacesUsed < u.workspaceLimit) return null
  const over = u.workspacesUsed > u.workspaceLimit
  return { tone: over ? 'danger' : 'warning', title: over ? 'Over the workspace limit' : 'Workspace limit reached', body: `${u.workspacesUsed} of ${u.workspaceLimit} workspaces are in use${over ? ', which is more than your plan includes' : ''}. Another cannot be created until you upgrade under Plans, or archive one. Nothing is switched off.`, action: 'plans' }
}
export function seatLimitNotice(u: UsageView): PhaseNotice | null {
  if (u.builderSeatsUsed < u.builderSeatLimit) return null
  const over = u.builderSeatsUsed > u.builderSeatLimit
  return { tone: over ? 'danger' : 'warning', title: over ? 'Over the builder seat limit' : 'Builder seat limit reached', body: `${u.builderSeatsUsed} of ${u.builderSeatLimit} builder seats are in use${over ? ', which is more than your plan includes' : ''}. ${over ? OVER_NOTE : 'Buy extra seats or upgrade under Plans to add another builder, or move someone to Viewer.'}`, action: 'plans' }
}

/** The seat count the number input may take: never below what is in use beyond the included seats, at most 1000 (the server's own bounds). */
export const MAX_EXTRA_SEATS = 1000
export const minExtraSeats = (u: UsageView): number => Math.max(0, u.builderSeatsUsed - u.includedBuilderSeats)
export const clampSeats = (n: number, u: UsageView): number => Math.min(MAX_EXTRA_SEATS, Math.max(minExtraSeats(u), Number.isFinite(n) ? Math.trunc(n) : 0))

export function seatsLabel(delta: number): string { return delta < 0 ? 'Remove seats' : 'Buy seats' }
export function seatsImpact(delta: number, plan: PlanView, interval: Interval, currency: string, trial: boolean): string {
  const n = Math.abs(delta), per = seatPrice(plan, interval), total = n * per
  if (delta > 0) return trial ? `Adds ${n} extra builder seat${n === 1 ? '' : 's'} to your trial. Nothing is charged during the trial; after you subscribe each costs ${formatMoney(per, currency)} ${intervalWord(interval)}.` : `Adds ${n} extra builder seat${n === 1 ? '' : 's'} at ${formatMoney(per, currency)} ${intervalWord(interval)} each, ${formatMoney(total, currency)} ${intervalWord(interval)} in all. You are charged ${formatMoney(total, currency)} now.`
  return `Removes ${n} extra builder seat${n === 1 ? '' : 's'}. Nothing is charged. It is refused if more builders are in use than the new total allows.`
}

// ---- plans -----------------------------------------------------------------------------------------------------------------------------

const FEATURE_NAMES: Record<string, string> = {
  'executive-analytics': 'Executive analytics', 'audit-export': 'Audit export', sso: 'Single sign-on', scim: 'SCIM provisioning', 'regional-data': 'Regional data', 'siem-streaming': 'SIEM streaming', sla: 'Service-level agreement',
}
export const featureName = (key: string): string => FEATURE_NAMES[key] ?? (key.charAt(0).toUpperCase() + key.slice(1).replace(/-/g, ' '))
export const moduleName = (key: string, known: { moduleKey: string; name: string }[] = []): string => known.find(k => k.moduleKey === key)?.name ?? key.toUpperCase()
export const workspacesText = (n: number): string => `${n} workspace${n === 1 ? '' : 's'}`
export const seatsText = (n: number): string => `${n} builder seat${n === 1 ? '' : 's'} included`

/** A plan's price in a cell or a card: "Quoted" for a plan that is not sold online. */
export function priceText(p: PlanView, i: Interval, currency: string): string {
  return p.selfService ? `${formatMoney(planPrice(p, i), currency)} ${intervalWord(i)}` : 'Quoted'
}

export type ActionKind = 'current' | 'subscribe' | 'upgrade' | 'downgrade' | 'quote' | 'blocked'
export interface PlanAction { kind: ActionKind; label: string; reason?: string }

/**
 * What a plan card offers: one action, or the reason there is none. A plan that is not sold online says "Talk to us". A blocked change (a downgrade that does not fit what is in use) keeps its button,
 * disabled, with the server's reason beside it. While the payment has failed no plan can be changed. During a trial every plan is bought with Subscribe (the server turns the trial into a paid plan).
 */
export function planAction(o: PlanOption, s: Pick<BillingSummary, 'phase'>): PlanAction {
  const sell = (kind: Exclude<ActionKind, 'current' | 'quote' | 'blocked'>): PlanAction => ({ kind, label: kind === 'subscribe' ? 'Subscribe' : kind === 'upgrade' ? 'Upgrade now' : 'Downgrade at the end of the period' })
  if (!o.plan.selfService) return { kind: 'quote', label: 'Talk to us', reason: `${o.plan.name} is quoted, not bought online. Talk to us and we will send a quote.` }
  if (s.phase === 'Grace' || s.phase === 'Lapsed') return o.current ? { kind: 'current', label: 'Current plan' } : { kind: 'blocked', label: sell('subscribe').label, reason: PAYMENT_REASON }
  if (s.phase === 'Trial') return o.blocked ? { kind: 'blocked', label: 'Subscribe', reason: o.blocked } : sell('subscribe')
  if (o.change === 'current' || o.current) return { kind: 'current', label: 'Current plan' }
  const base = sell(o.change === 'subscribe' ? 'subscribe' : o.change === 'upgrade' ? 'upgrade' : 'downgrade')
  return o.blocked ? { kind: 'blocked', label: base.label, reason: o.blocked } : base
}

export const trialLabel = (days: number): string => `Start free trial (${days} days)`

/** What a trial gives, said before it is started. */
export function trialImpact(plan: PlanView, days: number, includesAddOns: boolean): string {
  return `Starts a ${days}-day free trial of ${plan.name}: ${workspacesText(plan.maxWorkspaces)} and ${seatsText(plan.includedBuilderSeats)}${includesAddOns ? ', with the add-on modules included' : ''}. No payment is taken. It ends on its own; subscribe before then to keep the plan.`
}

export function subscribeImpact(plan: PlanView, interval: Interval, currency: string, extraSeats: number, trial: boolean): string {
  const base = planPrice(plan, interval), seats = extraSeats * seatPrice(plan, interval), total = base + seats
  return `Subscribes to ${plan.name}, billed ${intervalName(interval).toLowerCase()} at ${formatMoney(base, currency)} ${intervalWord(interval)}${extraSeats > 0 ? `, plus ${extraSeats} extra builder seat${extraSeats === 1 ? '' : 's'} at ${formatMoney(seats, currency)} ${intervalWord(interval)}` : ''}. You are charged ${formatMoney(total, currency)} now${trial ? ' and the trial becomes a paid plan' : ''}. Prices exclude tax.`
}

/** The charge of an upgrade, as the server works it out: the price difference of the price list (not prorated by days), nothing during a trial. */
export function upgradeCharge(current: PlanView, target: PlanView, interval: Interval, extraSeats: number): number {
  return Math.max(0, planPrice(target, interval) - planPrice(current, interval) + extraSeats * (seatPrice(target, interval) - seatPrice(current, interval)))
}
export function upgradeImpact(current: PlanView, target: PlanView, interval: Interval, currency: string, extraSeats: number): string {
  const charge = upgradeCharge(current, target, interval, extraSeats)
  return `Moves you from ${current.name} to ${target.name} now. You are charged the price difference, ${formatMoney(charge, currency)} (${formatMoney(planPrice(target, interval), currency)} less ${formatMoney(planPrice(current, interval), currency)} ${intervalWord(interval)}${extraSeats > 0 ? `, and the difference for your ${extraSeats} extra seats` : ''}), not prorated by days. Higher limits and features apply at once.`
}
export function downgradeImpact(current: PlanView, target: PlanView, when: string | null, currency: string, interval: Interval): string {
  return `Moves you from ${current.name} to ${target.name} on ${utcDate(when)}, the end of the period you have paid for. Until then nothing changes. From then ${target.name} costs ${formatMoney(planPrice(target, interval), currency)} ${intervalWord(interval)} and its limits apply (${workspacesText(target.maxWorkspaces)}, ${seatsText(target.includedBuilderSeats)}). It is refused if what you use does not fit. You can keep ${current.name} any time before then.`
}
export function addOnImpact(a: AddOnView, interval: Interval, currency: string, trial: boolean): string {
  const price = addOnPrice(a, interval)
  return trial ? `Adds the ${a.name} at ${formatMoney(price, currency)} ${intervalWord(interval)} once you subscribe. Nothing is charged during the trial.` : `Adds the ${a.name} at ${formatMoney(price, currency)} ${intervalWord(interval)}. You are charged ${formatMoney(price, currency)} now. It can then be enabled in each workspace under Teams & settings, Modules.`
}
export const cancelAddOnImpact = (a: AddOnView): string => `Cancels the ${a.name}. It is switched off in every workspace at once. Nothing is deleted: its data is kept and comes back as it was if you add the module again.`
export const creditPackImpact = (p: CreditPackView, workspace: string, currency: string): string => `Buys ${p.name} for ${workspace}: ${formatMoney(p.priceCents, currency)}, charged now. AI credits are per workspace and are added once the payment is confirmed.`
export const cancelImpact = (phase: Phase, floor: string): string =>
  `Cancels the subscription now. Add-on modules switch off in every workspace. Nothing is deleted: your data is kept. The core product keeps working at the ${floor} plan’s limits, and you can subscribe again at any time.${phase === 'Active' ? ' There is no refund for the period you have paid for.' : ''}`

export function addOnState(a: AddOnView, phase: Phase): { word: string; tone: Tone } {
  if (a.includedByPlan) return { word: 'Included in plan', tone: 'success' }
  if (a.active) return { word: 'Active', tone: 'success' }
  if (a.entitled && phase === 'Trial') return { word: 'Included in trial', tone: 'info' }
  return { word: 'Not added', tone: 'neutral' }
}
export function addOnBlocker(a: AddOnView, phase: Phase): string | null {
  if (a.purchasable) return null
  if (a.includedByPlan) return `The ${a.name} is part of your plan.`
  if (!inGoodStanding(phase)) return phase === 'Grace' || phase === 'Lapsed' ? PAYMENT_REASON : 'Add-ons can be added to a trial or a paid plan. Choose a plan first.'
  return a.reason ?? `The ${a.name} cannot be added now.`
}
export const AI_MODULE_KEY = 'ai'
/** Why Buy is off for a credit pack; null when it can be used. */
export function creditPackBlocker(s: Pick<BillingSummary, 'addOns' | 'phase'>): string | null {
  const ai = s.addOns.find(a => a.moduleKey === AI_MODULE_KEY)
  if (s.phase !== 'Active') return s.phase === 'Grace' || s.phase === 'Lapsed' ? PAYMENT_REASON : 'Credit packs can be bought on a paid plan in good standing. Subscribe first.'
  if (!ai || !ai.entitled) return ai?.reason ?? 'AI credits need the AI module. Add it under Add-on modules first.'
  return null
}

export function invoiceState(status: string): { word: string; tone: Tone } {
  switch (status) {
    case 'Paid': return { word: 'Paid', tone: 'success' }
    case 'Open': return { word: 'Open', tone: 'warning' }
    case 'Failed': return { word: 'Failed', tone: 'danger' }
    case 'Void': return { word: 'Void', tone: 'neutral' }
    default: return { word: status, tone: 'neutral' }
  }
}
export const kindWord = (k: string): string => (k === 'Plan' ? 'Plan' : k === 'AddOn' ? 'Add-on' : k === 'Seats' ? 'Seats' : k === 'CreditPack' ? 'Credit pack' : k)

export const BILLING_OFF_TITLE = 'Billing is off on this installation'
export const BILLING_OFF_BODY = 'Every module is available and nothing is limited.'

// ---- a refused change ------------------------------------------------------------------------------------------------------------------

export type WayUp = { kind: 'upgrade'; planKey: string } | { kind: 'seats' }
/** The way up the server names in `items`: "upgrade:business" and "buy-seats". Anything else is ignored. */
export function parseItems(items: unknown): WayUp[] {
  if (!Array.isArray(items)) return []
  const out: WayUp[] = []
  for (const i of items) {
    if (typeof i !== 'string') continue
    if (i === 'buy-seats') out.push({ kind: 'seats' })
    else if (i.startsWith('upgrade:') && i.length > 'upgrade:'.length) out.push({ kind: 'upgrade', planKey: i.slice('upgrade:'.length) })
  }
  return out
}

/** The refusals that mean "your plan does not allow this"; ModuleNotEntitled is the Modules screen's own form of PlanFeatureMissing. */
export const PLAN_GUARDS = ['PlanWorkspaceLimit', 'PlanBuilderSeatLimit', 'PlanFeatureMissing', 'ModuleNotEntitled'] as const
export const isPlanGuard = (guard: string | undefined | null): boolean => !!guard && (PLAN_GUARDS as readonly string[]).includes(guard)

const GUARD_TITLES: Record<string, string> = {
  PlanWorkspaceLimit: 'Workspace limit reached', PlanBuilderSeatLimit: 'Builder seat limit reached', PlanFeatureMissing: 'Not part of your plan', ModuleNotEntitled: 'Not part of your plan',
  BillingPaymentFailed: 'The payment failed', PlanChangeRefused: 'The plan cannot be changed yet', AddOnRefused: 'The add-on cannot be changed', CreditPackRefused: 'The credit pack cannot be bought',
  HasSubscription: 'You already have a plan', TrialUsed: 'The free trial has been used', NoSubscription: 'There is no plan yet', PlanNotSelfService: 'This plan is quoted', BillingProviderError: 'The billing provider refused', BillingOff: BILLING_OFF_TITLE,
}
export interface RefusalView { guard: string; title: string; message: string; ways: WayUp[]; planLimit: boolean }

/** A refused change (HTTP 422) shown as a notice: the server's message word for word, a title from its guard, and the way up it named. */
export function refusalOf(body: { guard?: string; message?: string; items?: unknown } | null | undefined, fallback = 'The change was refused.'): RefusalView {
  const guard = body?.guard ?? ''
  return { guard, title: GUARD_TITLES[guard] ?? 'The change was refused', message: body?.message?.trim() || fallback, ways: parseItems(body?.items), planLimit: isPlanGuard(guard) }
}

export type FocusTarget = 'plans' | 'seats'
/** Where "See plans and billing" lands: Seats when the server offered to buy seats, else Plans. */
export function billingHref(ways: WayUp[]): string {
  return ways.some(w => w.kind === 'seats') && !ways.some(w => w.kind === 'upgrade') ? '/billing?focus=seats' : '/billing?focus=plans'
}
export function focusOf(search: string): FocusTarget | null {
  const v = new URLSearchParams(search).get('focus')
  return v === 'plans' || v === 'seats' ? v : null
}
export const BILLING_PATH = '/billing'
export const PRICING_PATH = '/pricing'
export const SEE_PLANS = 'See plans and billing'

export function planNameOf(key: string, plans: { key: string; name: string }[]): string { return plans.find(p => p.key === key)?.name ?? key }

// ---- the public price list -------------------------------------------------------------------------------------------------------------

export function trialText(p: Pick<PriceList, 'trialDays' | 'trialIncludesAddOns'>): string {
  return p.trialDays <= 0 ? 'Free trials are not offered on this installation.' : `Every self-service plan starts with a ${p.trialDays}-day free trial${p.trialIncludesAddOns ? ', with the add-on modules included' : ''}. No payment is taken until you subscribe.`
}
export function graceText(p: Pick<PriceList, 'graceDays'>): string {
  return `If a payment fails you keep everything for ${daysText(p.graceDays)}. If it is not paid by then, add-on modules switch off and the smallest plan’s limits apply. Nothing is deleted, and paying the open invoice restores everything.`
}
/** A plan's features and included modules as one list of words for the price table. */
export function planFeatureWords(p: PlanView, addOns: { moduleKey: string; name: string }[]): string[] {
  return [...p.features.map(featureName), ...p.includedModules.map(m => `${moduleName(m, addOns)} module`)]
}
/** The smallest sensible per-seat statement: "USD 600 a year". */
export const seatPriceText = (p: PlanView, i: Interval, currency: string): string => `${formatMoney(seatPrice(p, i), currency)} ${intervalWord(i)}`
