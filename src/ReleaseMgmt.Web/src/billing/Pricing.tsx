import { useEffect, useState } from 'react'
import { getMe } from '../api.ts'
import { errMsg } from '../format.ts'
import { DataTable, ErrorState, LoadingState, Notice, Panel, ScrollRegion, type Column } from '../ui'
import '../mgmt/mgmt.css'
import './billing.css'
import { getPrices } from './billingApi.ts'
import { BILLING_OFF_BODY, BILLING_OFF_TITLE, BILLING_PATH, formatMoney, graceText, planFeatureWords, priceText, seatPriceText, trialText, workspacesText, type AddOnPriceView, type CreditPackView, type PlanView, type PriceList } from './billingLogic.ts'

/**
 * The published price list (REOS-203, D57), at /pricing, reachable without signing in: GET /api/v1/billing/prices needs no sign-in because prices are published. Plans with their limits, features and annual
 * and monthly prices (a plan that is not sold online says Quoted), add-ons, AI credit packs, the trial and the grace period, and the notes the server states. Tokens only; the tables scroll sideways at phone width.
 */
export function Pricing() {
  const [list, setList] = useState<PriceList | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [signedIn, setSignedIn] = useState<boolean | null>(null)
  const load = () => getPrices().then(x => { setList(x); setError(null) }).catch(e => setError(errMsg(e, 'Could not load the price list.')))
  useEffect(() => { void load() }, [])
  useEffect(() => { document.title = 'Plans and pricing · ReleaseOS' }, [])
  useEffect(() => { getMe().then(m => setSignedIn(m !== null)).catch(() => setSignedIn(false)) }, [])

  const planColumns: Column<PlanView>[] = list ? [
    { key: 'plan', header: 'Plan', cell: p => <><strong>{p.name}</strong><br /><span className="os-muted">{p.summary}</span></> },
    { key: 'ws', header: 'Workspaces', cell: p => String(p.maxWorkspaces) },
    { key: 'seats', header: 'Builder seats included', cell: p => String(p.includedBuilderSeats) },
    { key: 'features', header: 'Features', cell: p => { const w = planFeatureWords(p, list.addOns); return w.length === 0 ? <span className="os-muted">Core release governance</span> : <ul className="pr-list">{w.map(x => <li key={x}>{x}</li>)}</ul> } },
    { key: 'annual', header: 'Annual price', cell: p => priceText(p, 'Annual', list.currency) },
    { key: 'monthly', header: 'Monthly price', cell: p => priceText(p, 'Monthly', list.currency) },
    { key: 'seat', header: 'Extra builder seat', cell: p => p.selfService ? <>{seatPriceText(p, 'Annual', list.currency)}<br /><span className="os-muted">{seatPriceText(p, 'Monthly', list.currency)}</span></> : 'Quoted' },
  ] : []
  const addOnColumns: Column<AddOnPriceView>[] = list ? [
    { key: 'name', header: 'Add-on module', cell: a => <><strong>{a.name}</strong><br /><span className="os-muted">{a.summary}</span></> },
    { key: 'annual', header: 'Annual price', cell: a => `${formatMoney(a.annualPriceCents, list.currency)} a year` },
    { key: 'monthly', header: 'Monthly price', cell: a => `${formatMoney(a.monthlyPriceCents, list.currency)} a month` },
  ] : []
  const packColumns: Column<CreditPackView>[] = list ? [
    { key: 'name', header: 'Credit pack', cell: p => p.name },
    { key: 'credits', header: 'AI credits', cell: p => p.credits.toLocaleString('en-GB') },
    { key: 'price', header: 'Price', cell: p => formatMoney(p.priceCents, list.currency) },
  ] : []

  return (
    <main className="pr-page">
      <div className="pr-wrap">
        <div className="pr-top">
          <p className="pr-brand">ReleaseOS</p>
          {signedIn === true
            ? <a className="os-button secondary" href={BILLING_PATH}>Back to billing</a>
            : <a className="os-button primary" href="/">Sign in to start a trial</a>}
        </div>
        <h1 className="pr-title">Plans and pricing</h1>
        <p className="pr-lead">What each plan includes, what it costs and what is metered. Approvers and viewers are always free.</p>
        {error && <ErrorState what="The price list" message={error} onRetry={() => void load()} />}
        {!error && !list && <LoadingState what="the price list" />}
        {list && (
          <>
            {!list.billingEnabled && <Notice tone="info" title={BILLING_OFF_TITLE}>{BILLING_OFF_BODY} The prices below are for information.</Notice>}
            <Panel title="Plans" subtitle={`Prices in ${list.currency}, exclude tax`}><ScrollRegion label="Plans"><DataTable caption="Plans" columns={planColumns} rows={list.plans} rowKey={p => p.key} empty="No plans are on offer." /></ScrollRegion></Panel>
            <Panel title="Add-on modules" subtitle="Optional modules that are not part of every plan"><ScrollRegion label="Add-on modules"><DataTable caption="Add-on modules" columns={addOnColumns} rows={list.addOns} rowKey={a => a.moduleKey} empty="No add-on modules are on offer." /></ScrollRegion></Panel>
            <Panel title="AI credit packs" subtitle="The AI module has an included allowance; packs add credits to one workspace"><ScrollRegion label="AI credit packs"><DataTable caption="AI credit packs" columns={packColumns} rows={list.creditPacks} rowKey={p => p.key} empty="No credit packs are on offer." /></ScrollRegion></Panel>
            <Panel title="Trial and payment">
              <div className="mg-stack">
                <p>{trialText(list)}</p>
                <p>{graceText(list)}</p>
                <p className="mg-note">{list.plans.map(p => `${p.name}: ${workspacesText(p.maxWorkspaces)}`).join(' · ')}</p>
              </div>
            </Panel>
            <Panel title="Notes"><ul className="pr-notes">{list.notes.map(n => <li key={n}>{n}</li>)}</ul></Panel>
          </>
        )}
      </div>
    </main>
  )
}
