import { useCallback, useEffect, useRef, useState, type ReactNode } from 'react'
import { ApiError, type Me } from '../api.ts'
import { announce } from '../announce.tsx'
import { errMsg } from '../format.ts'
import { isConflict } from '../Conflict.tsx'
import { useAction } from '../useAction.ts'
import { canAdmin } from '../shell/nav.ts'
import { Field, SelectInput, TextInput } from '../mgmt/forms.tsx'
import { Button, ConfirmDialog, ConflictNotice, DataTable, DisabledAction, EmptyState, ErrorState, LoadingState, MetricCard, NoPermissionState, Notice, PageHeading, Panel, PropertyList, ProgressBar, StatusChip, Time, TwoLine, type Column } from '../ui'
import '../mgmt/mgmt.css'
import './billing.css'
import { addAddOn, buyCreditPack, cancelAddOn, cancelSubscription, changePlan, getBilling, reconcile, setSeats, startTrial, subscribe } from './billingApi.ts'
import {
  BILLING_OFF_BODY, BILLING_OFF_TITLE, FREE_NOTE, MAX_EXTRA_SEATS, PAYMENT_REASON, PRICING_PATH, addOnBlocker, addOnImpact, addOnPrice, addOnState, canCancel, cancelAddOnImpact, cancelImpact, clampSeats, creditPackBlocker,
  creditPackImpact, downgradeImpact, featureName, floorName, focusOf, formatMoney, ifMatchOf, inGoodStanding, intervalName, intervalOf, intervalWord, invoiceState, kindWord, minExtraSeats, moduleName, phaseNotice, phaseState,
  planAction, planNameOf, planPrice, priceText, refusalOf, seatLimitNotice, seatPrice, seatsImpact, seatsLabel, seatsText, subscribeImpact, trialImpact, trialLabel, upgradeImpact, usageState, utcDate, workspaceLimitNotice,
  workspacesText, type AddOnView, type BillingSummary, type CreditPackView, type FocusTarget, type Interval, type InvoiceView, type PlanOption, type PlanView, type RefusalView,
} from './billingLogic.ts'
import { openInApp } from './PlanLimit.tsx'

/**
 * Billing (REOS-203, D57), Management group, RTE and Release Manager only (the API's Admin policy). The organisation's plan and its status as a word beside a dot, usage against the plan's limits, extra builder seats,
 * the plans on offer with one action each, add-on modules, AI credit packs, invoices and cancel. Every change that spends money or switches something off asks first in a dialog that states the price or the effect.
 * A refused change (422) is shown with the server's own message and the way up it named; a stale version (409) reloads. No checkbox and no switch anywhere; every state is a word.
 */
const WHO = 'Release Train Engineers and Release Managers'
const TRAIL = ['Management', 'Billing']

type Confirm =
  | { kind: 'trial'; plan: PlanView } | { kind: 'subscribe'; plan: PlanView } | { kind: 'upgrade'; plan: PlanView } | { kind: 'downgrade'; plan: PlanView }
  | { kind: 'seats'; target: number } | { kind: 'addOn'; row: AddOnView } | { kind: 'cancelAddOn'; row: AddOnView } | { kind: 'pack'; pack: CreditPackView } | { kind: 'cancel' } | null

export function Billing({ me }: { me: Me }) {
  if (!canAdmin(me.roles)) return <div className="os-page"><PageHeading trail={TRAIL} title="Billing" /><NoPermissionState what="manage billing" who={WHO} /></div>
  return <BillingAdmin />
}

function BillingAdmin() {
  const [s, setS] = useState<BillingSummary | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [denied, setDenied] = useState(false)
  const [refusal, setRefusal] = useState<RefusalView | null>(null)
  const [problem, setProblem] = useState<string | null>(null)
  const [stale, setStale] = useState(false)
  const [confirm, setConfirm] = useState<Confirm>(null)
  const [interval, setInterval_] = useState<Interval>('Annual')
  const [seats, setSeatsValue] = useState(0)
  const [workspaceId, setWorkspaceId] = useState('')
  const { run, pending } = useAction()
  const busy = pending !== null
  const plansRef = useRef<HTMLHeadingElement>(null), seatsRef = useRef<HTMLHeadingElement>(null), problemRef = useRef<HTMLDivElement>(null)
  const focused = useRef(false)

  const load = useCallback(() => getBilling().then(x => { setS(x); setError(null) }).catch(e => { if (e instanceof ApiError && e.status === 403) setDenied(true); else setError(errMsg(e, 'Could not load billing.')) }), [])
  useEffect(() => { void load() }, [load])
  // The server's seat count (never below what is already in use) and the first workspace are the starting points of the seats control and of the credit pack buy; they follow the summary after every change.
  useEffect(() => { if (s) { setSeatsValue(clampSeats(s.usage.extraBuilderSeats, s.usage)); setWorkspaceId(w => (s.workspaces.some(x => x.id === w) ? w : (s.workspaces[0]?.id ?? ''))) } }, [s])
  useEffect(() => { if (s) setInterval_(intervalOf(s)) }, [s?.subscription?.billingInterval])   // eslint-disable-line react-hooks/exhaustive-deps

  const scrollTo = useCallback((target: FocusTarget) => {
    const el = (target === 'seats' ? seatsRef : plansRef).current
    if (!el) return
    el.scrollIntoView({ block: 'start' }); el.focus({ preventScroll: true })
  }, [])
  // A link such as /billing?focus=seats (from a refused add of a person) opens on that section.
  useEffect(() => {
    if (!s || focused.current) return
    focused.current = true
    const f = focusOf(window.location.search)
    if (f) requestAnimationFrame(() => scrollTo(f))
  }, [s, scrollTo])
  useEffect(() => { if (refusal || problem || stale) problemRef.current?.scrollIntoView({ block: 'nearest' }) }, [refusal, problem, stale])

  const fail = (e: unknown) => {
    if (isConflict(e)) { setStale(true); return }
    if (e instanceof ApiError && e.status === 422) { setRefusal(refusalOf(e.body as { guard?: string; message?: string; items?: unknown } | null)); return }
    setProblem(e instanceof ApiError && e.status === 428 ? 'This page is out of date. Reload it and try again.' : errMsg(e))
  }
  const act = (label: string, fn: () => Promise<BillingSummary>, done: string) => run(label, async () => {
    setRefusal(null); setProblem(null); setStale(false)
    try { setS(await fn()); announce(done) } catch (e) { fail(e) }
    setConfirm(null)
  })
  const reload = () => { setStale(false); setRefusal(null); setProblem(null); void load() }

  if (denied) return <div className="os-page"><PageHeading trail={TRAIL} title="Billing" /><NoPermissionState what="manage billing" who={WHO} /></div>
  if (error) return <div className="os-page"><PageHeading trail={TRAIL} title="Billing" /><ErrorState what="Billing" message={error} onRetry={() => void load()} /></div>
  if (!s) return <div className="os-page"><PageHeading trail={TRAIL} title="Billing" /><LoadingState what="billing" /></div>

  const sub = s.subscription, live = sub !== null && sub.status !== 'Canceled'
  const version = ifMatchOf(s)
  const iv = intervalOf(s)
  const trial = s.phase === 'Trial'
  const state = phaseState(s)
  const notice = phaseNotice(s)
  const held = s.effectivePlan
  const floor = floorName(s.planOptions)
  const buy = s.billingEnabled
  const packBlocker = creditPackBlocker(s)
  const wsName = s.workspaces.find(w => w.id === workspaceId)?.name ?? ''
  const wsNotice = workspaceLimitNotice(s.usage), seatNotice = seatLimitNotice(s.usage)
  const wsUse = usageState(s.usage.workspacesUsed, s.usage.workspaceLimit, 'workspaces')
  const seatUse = usageState(s.usage.builderSeatsUsed, s.usage.builderSeatLimit, 'builder seats')
  const seatDelta = seats - s.usage.extraBuilderSeats
  const seatBlocker = !live ? 'Start a trial or subscribe first, then you can buy builder seats.' : !inGoodStanding(s.phase) ? (s.phase === 'Grace' || s.phase === 'Lapsed' ? PAYMENT_REASON : 'Builder seats can be bought on a trial or a paid plan.') : null
  const seatsInUse = sub?.extraBuilderSeats ?? 0

  const actionFor = (n: 'plans' | 'reconcile' | null) => n === 'plans' ? <Button onClick={() => scrollTo('plans')}>Choose a plan</Button>
    : n === 'reconcile' ? <Button disabled={busy} onClick={() => void act('Reconciling', () => reconcile(), 'Reconciled with the provider.')}>Reconcile with provider</Button> : undefined

  const planButton = (o: PlanOption): ReactNode => {
    const a = planAction(o, s)
    if (a.kind === 'current') return null
    if (a.kind === 'quote') return <div className="bl-quote"><p className="bl-quote-title">{a.label}</p><p className="mg-note">{a.reason}</p></div>
    if (a.kind === 'blocked') return <DisabledAction variant="primary" reason={a.reason ?? ''} aria-label={`${a.label}: ${o.plan.name}`}>{a.label}</DisabledAction>
    const kind = a.kind
    return <Button variant="primary" disabled={busy} aria-label={`${a.label}: ${o.plan.name}`} onClick={() => setConfirm({ kind, plan: o.plan })}>{a.label}</Button>
  }

  const addOnColumns: Column<AddOnView>[] = [
    { key: 'name', header: 'Module', cell: a => <TwoLine primary={a.name} secondary={`${formatMoney(addOnPrice(a, iv), s.currency)} ${intervalWord(iv)}`} /> },
    { key: 'state', header: 'Status', cell: a => { const w = addOnState(a, s.phase); return <StatusChip tone={w.tone}>{w.word}</StatusChip> } },
    { key: 'act', header: 'Actions', cell: a => {
      const blocker = addOnBlocker(a, s.phase)
      return (
        <span className="bl-actions">
          {a.active && !a.includedByPlan && <Button disabled={busy} aria-label={`Cancel add-on: ${a.name}`} onClick={() => setConfirm({ kind: 'cancelAddOn', row: a })}>Cancel add-on</Button>}
          {!a.active && (blocker ? <DisabledAction reason={blocker} aria-label={`Add ${a.name}`}>Add</DisabledAction> : <Button variant="primary" disabled={busy} aria-label={`Add ${a.name}`} onClick={() => setConfirm({ kind: 'addOn', row: a })}>Add</Button>)}
        </span>
      )
    } },
  ]
  const invoiceColumns: Column<InvoiceView>[] = [
    { key: 'ref', header: 'Reference', cell: i => <span className="mg-mono">{i.reference}</span> },
    { key: 'kind', header: 'Kind', cell: i => kindWord(i.kind) },
    { key: 'desc', header: 'Description', cell: i => <TwoLine primary={i.description} secondary={i.workspaceName ? `For ${i.workspaceName}` : undefined} /> },
    { key: 'amount', header: 'Amount', align: 'end', cell: i => formatMoney(i.amountCents, i.currency) },
    { key: 'state', header: 'Status', cell: i => { const w = invoiceState(i.status); return <StatusChip tone={w.tone}>{w.word}</StatusChip> } },
    { key: 'at', header: 'Issued', cell: i => <Time at={i.issuedAt} date /> },
  ]

  const pc = confirm && (confirm.kind === 'trial' || confirm.kind === 'subscribe' || confirm.kind === 'upgrade' || confirm.kind === 'downgrade') ? confirm : null

  return (
    <div className="os-page">
      <PageHeading trail={TRAIL} title="Billing" description={`Your organisation’s plan, what it includes and what you use. ${s.tenantName}.`}
        actions={<a className="os-link" href={PRICING_PATH} onClick={e => openInApp(e, PRICING_PATH)}>See the price list</a>} />
      <div className="mg-stack" ref={problemRef}>
        {!s.billingEnabled && <Notice tone="info" title={BILLING_OFF_TITLE}>{BILLING_OFF_BODY}</Notice>}
        {stale && <ConflictNotice onUseTheirs={reload} />}
        {refusal && (
          <Notice tone="warning" title={refusal.title} live
            action={<span className="bl-actions">
              {refusal.ways.some(w => w.kind === 'seats') && <Button onClick={() => scrollTo('seats')}>Buy seats</Button>}
              {refusal.ways.map(w => w.kind === 'upgrade' ? <Button key={w.planKey} onClick={() => scrollTo('plans')}>{`See ${planNameOf(w.planKey, s.planOptions.map(o => o.plan))}`}</Button> : null)}
            </span>}>{refusal.message}</Notice>
        )}
        {problem && <Notice tone="danger" title="That did not work" live>{problem}</Notice>}
      </div>

      {buy && (
        <Panel title="Current plan" subtitle="What you have today and until when">
          <div className="mg-stack">
            <PropertyList items={[
              { label: 'Plan', value: <><strong>{live ? sub.planName : held.name}</strong> <StatusChip tone={state.tone}>{state.word}</StatusChip></> },
              { label: 'In force now', value: <>{state.detail} {held.name}: {workspacesText(held.maxWorkspaces)}, {seatsText(held.includedBuilderSeats)}.</> },
              ...(sub && live ? [{ label: 'Billed', value: `${intervalName(sub.billingInterval)}${sub.extraBuilderSeats > 0 ? `, with ${sub.extraBuilderSeats} extra builder seat${sub.extraBuilderSeats === 1 ? '' : 's'}` : ''}` }] : []),
              ...(sub?.trialEndsAt && (s.phase === 'Trial' || s.phase === 'TrialEnded') ? [{ label: s.phase === 'Trial' ? 'Trial ends' : 'Trial ended', value: <Time at={sub.trialEndsAt} date /> }] : []),
              ...(sub?.periodEndsAt && s.phase === 'Active' ? [{ label: 'Paid until', value: <Time at={sub.periodEndsAt} date /> }] : []),
              ...(sub?.graceEndsAt && (s.phase === 'Grace' || s.phase === 'Lapsed') ? [{ label: s.phase === 'Grace' ? 'Grace ends' : 'Grace ended', value: <Time at={sub.graceEndsAt} date /> }] : []),
              ...(sub?.canceledAt && s.phase === 'Canceled' ? [{ label: 'Canceled', value: <Time at={sub.canceledAt} date /> }] : []),
            ]} />
            {notice && <Notice tone={notice.tone} title={notice.title} action={actionFor(notice.action)}>{notice.body}</Notice>}
            {sub?.pendingPlanKey && live && (
              <Notice tone="info" title={`Changes to ${sub.pendingPlanName ?? sub.pendingPlanKey} on ${utcDate(sub.pendingChangeAt)}`} live
                action={<Button disabled={busy} onClick={() => void act('Keeping the plan', () => changePlan(sub.planKey, version), `You will keep ${sub.planName}.`)}>{`Keep ${sub.planName}`}</Button>}>
                The change applies at the end of the period you have paid for{sub.pendingChangeAt && <>, <Time at={sub.pendingChangeAt} date /></>}. Until then nothing changes.
              </Notice>
            )}
            {live && s.phase !== 'Grace' && s.phase !== 'Lapsed' && <div className="bl-actions"><Button disabled={busy} onClick={() => void act('Reconciling', () => reconcile(), 'Reconciled with the provider.')}>Reconcile with provider</Button></div>}
          </div>
        </Panel>
      )}

      {buy && (
        <Panel title="Usage" subtitle="Against the limits of the plan in force">
          <div className="mg-stack">
            <div className="bl-metrics">
              <div className="bl-metric">
                <MetricCard label="Workspaces" value={s.usage.workspacesUsed} unit={`of ${s.usage.workspaceLimit}`} detail={wsUse.text} tone={wsUse.tone} />
                <ProgressBar value={wsUse.ratio} label="Workspaces used" tone={wsUse.tone} />
              </div>
              <div className="bl-metric">
                <MetricCard label="Builder seats" value={s.usage.builderSeatsUsed} unit={`of ${s.usage.builderSeatLimit}`} detail={seatUse.text} tone={seatUse.tone} />
                <ProgressBar value={seatUse.ratio} label="Builder seats used" tone={seatUse.tone} />
              </div>
            </div>
            <p className="mg-note">{FREE_NOTE}</p>
            {wsNotice && <Notice tone={wsNotice.tone} title={wsNotice.title} action={<Button onClick={() => scrollTo('plans')}>See plans</Button>}>{wsNotice.body}</Notice>}
            {seatNotice && <Notice tone={seatNotice.tone} title={seatNotice.title} action={<Button onClick={() => scrollTo('seats')}>Buy seats</Button>}>{seatNotice.body}</Notice>}
          </div>
        </Panel>
      )}

      {buy && (
        <Panel title="Extra builder seats" subtitle={`${s.usage.includedBuilderSeats} are included in ${held.name}; more are bought one at a time`} titleRef={seatsRef}>
          <div className="mg-stack">
            <div className="bl-seats">
              <Button aria-label="Remove one extra seat" disabled={busy || !!seatBlocker || seats <= minExtraSeats(s.usage)} onClick={() => setSeatsValue(clampSeats(seats - 1, s.usage))}>−</Button>
              <Field label="Extra builder seats"><TextInput type="number" inputMode="numeric" min={minExtraSeats(s.usage)} max={MAX_EXTRA_SEATS} step={1} value={seats} disabled={!!seatBlocker}
                onChange={e => setSeatsValue(clampSeats(e.target.valueAsNumber, s.usage))} /></Field>
              <Button aria-label="Add one extra seat" disabled={busy || !!seatBlocker || seats >= MAX_EXTRA_SEATS} onClick={() => setSeatsValue(clampSeats(seats + 1, s.usage))}>+</Button>
              {seatBlocker ? <DisabledAction variant="primary" reason={seatBlocker}>Buy seats</DisabledAction>
                : seatDelta === 0 ? <DisabledAction variant="primary" reason="Change the number first.">Buy seats</DisabledAction>
                : <Button variant="primary" disabled={busy} onClick={() => setConfirm({ kind: 'seats', target: seats })}>{seatsLabel(seatDelta)}</Button>}
            </div>
            <p className="mg-note">Each extra seat costs {formatMoney(seatPrice(held, iv), s.currency)} {intervalWord(iv)} on {held.name}. You cannot go below what is in use: {minExtraSeats(s.usage)} extra {minExtraSeats(s.usage) === 1 ? 'seat' : 'seats'} at the moment.</p>
          </div>
        </Panel>
      )}

      <Panel title="Plans" subtitle="Limits, features and prices. Prices exclude tax and are provisional" titleRef={plansRef}>
        <div className="mg-stack">
          {plansNote(s)}
          <div className="bl-plans">
            {s.planOptions.map(o => (
              <div key={o.plan.key} className={`bl-plan${o.current ? ' current' : ''}`} role="group" aria-label={`${o.plan.name} plan`}>
                <div className="bl-plan-head"><h3 className="bl-plan-name">{o.plan.name}</h3>{o.current && <StatusChip tone="success">Current plan</StatusChip>}</div>
                <p className="mg-note">{o.plan.summary}</p>
                <p className="bl-price">{priceText(o.plan, 'Annual', s.currency)}{o.plan.selfService && <span className="os-muted"> · or {priceText(o.plan, 'Monthly', s.currency)}</span>}</p>
                <ul className="bl-list">
                  <li>{workspacesText(o.plan.maxWorkspaces)}</li>
                  <li>{seatsText(o.plan.includedBuilderSeats)}{o.plan.selfService && <>, extra seats {formatMoney(seatPrice(o.plan, 'Annual'), s.currency)} a year</>}</li>
                  {o.plan.features.map(f => <li key={f}>{featureName(f)}</li>)}
                  {o.plan.includedModules.map(m => <li key={m}>{moduleName(m, s.addOns.map(a => ({ moduleKey: a.moduleKey, name: a.name })))} module included</li>)}
                </ul>
                {buy && <div className="bl-plan-actions">
                  {planButton(o)}
                  {s.canStartTrial && o.plan.selfService && o.change === 'subscribe' && <Button disabled={busy} aria-label={`${trialLabel(s.trialDays)}: ${o.plan.name}`} onClick={() => setConfirm({ kind: 'trial', plan: o.plan })}>{trialLabel(s.trialDays)}</Button>}
                </div>}
              </div>
            ))}
          </div>
        </div>
      </Panel>

      {buy && (
        <Panel title="Add-on modules" subtitle="Modules that are not part of a plan. Adding one makes it available; each workspace still enables it under Teams & settings">
          <div className="mg-tablewrap"><DataTable caption="Add-on modules" columns={addOnColumns} rows={s.addOns} rowKey={a => a.moduleKey} empty="No add-on modules are on offer." /></div>
        </Panel>
      )}

      {buy && (
        <Panel title="AI credit packs" subtitle="The AI module has an included allowance. Packs add credits to one workspace once the payment is confirmed">
          <div className="mg-stack">
            {packBlocker && <p className="mg-note" id="bl-pack-reason">{packBlocker}</p>}
            {s.creditPacks.length === 0 ? <EmptyState title="No credit packs">None are on offer on this installation.</EmptyState> : (
              <>
                <Field label="Workspace for the credits"><SelectInput value={workspaceId} onChange={e => setWorkspaceId(e.target.value)} options={s.workspaces.map(w => ({ value: w.id, label: w.name }))} /></Field>
                <ul className="bl-packs" aria-label="Credit packs">
                  {s.creditPacks.map(p => (
                    <li key={p.key} className="bl-pack">
                      <TwoLine primary={p.name} secondary={formatMoney(p.priceCents, s.currency)} />
                      <Button variant="primary" disabled={busy || !!packBlocker || !workspaceId} aria-label={`Buy ${p.name}`} aria-describedby={packBlocker ? 'bl-pack-reason' : undefined} onClick={() => setConfirm({ kind: 'pack', pack: p })}>Buy</Button>
                    </li>
                  ))}
                </ul>
              </>
            )}
          </div>
        </Panel>
      )}

      <Panel title="Invoices" subtitle="The most recent first. Times are UTC, with your own time beside them">
        {s.invoices.length === 0 ? <EmptyState title="No invoices yet">An invoice appears when you subscribe or buy something.</EmptyState>
          : <div className="mg-tablewrap"><DataTable caption="Invoices" columns={invoiceColumns} rows={s.invoices} rowKey={i => i.id} empty="None." /></div>}
      </Panel>

      {buy && canCancel(s) && (
        <Panel title="Cancel subscription" subtitle="Ends the plan now">
          <div className="mg-stack">
            <p className="mg-note">{cancelImpact(s.phase, floor)}</p>
            <div className="bl-actions"><Button variant="destructive" disabled={busy} onClick={() => setConfirm({ kind: 'cancel' })}>Cancel subscription</Button></div>
          </div>
        </Panel>
      )}

      <ConfirmDialog open={pc?.kind === 'trial'} title={pc?.kind === 'trial' ? `Start the ${pc.plan.name} trial?` : ''} confirmLabel={trialLabel(s.trialDays)} pendingLabel="Starting…" pending={busy}
        onConfirm={() => pc && void act('Starting the trial', () => startTrial(pc.plan.key), `The ${pc.plan.name} trial has started.`)} onCancel={() => setConfirm(null)}>
        {pc?.kind === 'trial' && <p>{trialImpact(pc.plan, s.trialDays, true)}</p>}
      </ConfirmDialog>
      <ConfirmDialog open={pc?.kind === 'subscribe'} title={pc?.kind === 'subscribe' ? `Subscribe to ${pc.plan.name}?` : ''}
        confirmLabel={pc?.kind === 'subscribe' ? `Subscribe and pay ${formatMoney(planPrice(pc.plan, interval) + seatsInUse * seatPrice(pc.plan, interval), s.currency)}` : 'Subscribe'} pendingLabel="Subscribing…" pending={busy}
        onConfirm={() => pc && void act('Subscribing', () => subscribe(pc.plan.key, interval, seatsInUse, version), `Subscribed to ${pc.plan.name}.`)} onCancel={() => setConfirm(null)}>
        {pc?.kind === 'subscribe' && (
          <div className="mg-stack">
            <Field label="Billing interval"><SelectInput value={interval} onChange={e => setInterval_(e.target.value as Interval)}
              options={(['Annual', 'Monthly'] as Interval[]).map(i => ({ value: i, label: `${intervalName(i)}: ${formatMoney(planPrice(pc.plan, i), s.currency)} ${intervalWord(i)}` }))} /></Field>
            <p>{subscribeImpact(pc.plan, interval, s.currency, seatsInUse, trial)}</p>
          </div>
        )}
      </ConfirmDialog>
      <ConfirmDialog open={pc?.kind === 'upgrade'} title={pc?.kind === 'upgrade' ? `Upgrade to ${pc.plan.name}?` : ''} confirmLabel="Upgrade now" pendingLabel="Upgrading…" pending={busy}
        onConfirm={() => pc && void act('Upgrading', () => changePlan(pc.plan.key, version), `Upgraded to ${pc.plan.name}.`)} onCancel={() => setConfirm(null)}>
        {pc?.kind === 'upgrade' && <p>{upgradeImpact(held, pc.plan, iv, s.currency, seatsInUse)}</p>}
      </ConfirmDialog>
      <ConfirmDialog open={pc?.kind === 'downgrade'} title={pc?.kind === 'downgrade' ? `Downgrade to ${pc.plan.name}?` : ''} confirmLabel="Downgrade at the end of the period" pendingLabel="Scheduling…" pending={busy}
        onConfirm={() => pc && void act('Scheduling the downgrade', () => changePlan(pc.plan.key, version), `The change to ${pc.plan.name} is scheduled.`)} onCancel={() => setConfirm(null)}>
        {pc?.kind === 'downgrade' && <p>{downgradeImpact(held, pc.plan, sub?.periodEndsAt ?? null, s.currency, iv)}</p>}
      </ConfirmDialog>

      <ConfirmDialog open={confirm?.kind === 'seats'} title={confirm?.kind === 'seats' ? `${seatsLabel(confirm.target - s.usage.extraBuilderSeats)}?` : ''} confirmLabel={confirm?.kind === 'seats' ? seatsLabel(confirm.target - s.usage.extraBuilderSeats) : 'Buy seats'} pendingLabel="Saving…" pending={busy}
        onConfirm={() => confirm?.kind === 'seats' && void act('Changing the seats', () => setSeats(confirm.target, version), `Extra builder seats are now ${confirm.target}.`)} onCancel={() => setConfirm(null)}>
        {confirm?.kind === 'seats' && <p>{seatsImpact(confirm.target - s.usage.extraBuilderSeats, held, iv, s.currency, trial)}</p>}
      </ConfirmDialog>
      <ConfirmDialog open={confirm?.kind === 'addOn'} title={confirm?.kind === 'addOn' ? `Add the ${confirm.row.name}?` : ''} confirmLabel="Add" pendingLabel="Adding…" pending={busy}
        onConfirm={() => confirm?.kind === 'addOn' && void act('Adding the module', () => addAddOn(confirm.row.moduleKey), `The ${confirm.row.name} was added.`)} onCancel={() => setConfirm(null)}>
        {confirm?.kind === 'addOn' && <p>{addOnImpact(confirm.row, iv, s.currency, trial)}</p>}
      </ConfirmDialog>
      <ConfirmDialog open={confirm?.kind === 'cancelAddOn'} title={confirm?.kind === 'cancelAddOn' ? `Cancel the ${confirm.row.name}?` : ''} confirmLabel="Cancel add-on" pendingLabel="Cancelling…" destructive pending={busy}
        onConfirm={() => confirm?.kind === 'cancelAddOn' && void act('Cancelling the module', () => cancelAddOn(confirm.row.moduleKey), `The ${confirm.row.name} was cancelled.`)} onCancel={() => setConfirm(null)}>
        {confirm?.kind === 'cancelAddOn' && <p>{cancelAddOnImpact(confirm.row)}</p>}
      </ConfirmDialog>
      <ConfirmDialog open={confirm?.kind === 'pack'} title={confirm?.kind === 'pack' ? `Buy ${confirm.pack.name}?` : ''} confirmLabel={confirm?.kind === 'pack' ? `Buy for ${formatMoney(confirm.pack.priceCents, s.currency)}` : 'Buy'} pendingLabel="Buying…" pending={busy}
        onConfirm={() => confirm?.kind === 'pack' && void act('Buying the credits', () => buyCreditPack(confirm.pack.key, workspaceId), `${confirm.pack.name} bought for ${wsName}.`)} onCancel={() => setConfirm(null)}>
        {confirm?.kind === 'pack' && <p>{creditPackImpact(confirm.pack, wsName, s.currency)}</p>}
      </ConfirmDialog>
      <ConfirmDialog open={confirm?.kind === 'cancel'} title="Cancel the subscription?" confirmLabel="Cancel subscription" pendingLabel="Cancelling…" destructive pending={busy}
        onConfirm={() => void act('Cancelling', () => cancelSubscription(version), 'The subscription was cancelled.')} onCancel={() => setConfirm(null)}>
        <p>{cancelImpact(s.phase, floor)}</p>
      </ConfirmDialog>
    </div>
  )
}

/** Under Plans: a line that says what the plan buttons will do in the phase the person is in. */
function plansNote(s: BillingSummary): ReactNode {
  if (!s.billingEnabled) return <p className="mg-note">Plans are shown for information. Nothing can be bought on this installation.</p>
  if (s.phase === 'Trial') return <p className="mg-note">You are on a free trial. Subscribe to any plan to keep it when the trial ends; nothing is charged until you do.</p>
  if (s.phase === 'Grace' || s.phase === 'Lapsed') return <p className="mg-note">{PAYMENT_REASON}</p>
  return null
}
