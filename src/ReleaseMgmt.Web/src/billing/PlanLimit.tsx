import { useCallback, useState, type MouseEvent } from 'react'
import { ApiError } from '../api.ts'
import { Notice } from '../ui'
import { BILLING_PATH, SEE_PLANS, billingHref, refusalOf, type RefusalView } from './billingLogic.ts'

/** Opens a page of the single-page app from anywhere: pushes the address and tells the router (it listens for popstate). A modified click keeps the browser's own behaviour (a new tab). */
export function openInApp(e: MouseEvent<HTMLAnchorElement>, path: string) {
  if (e.metaKey || e.ctrlKey || e.shiftKey || e.altKey || e.button !== 0) return
  e.preventDefault()
  window.history.pushState(null, '', path)
  window.dispatchEvent(new PopStateEvent('popstate'))
}

/** The link every plan refusal ends with: to the Billing screen, on Seats or Plans according to the way up the server named. */
export function BillingLink({ href = BILLING_PATH }: { href?: string }) {
  return <a className="os-link" href={href} onClick={e => openInApp(e, href)}>{SEE_PLANS}</a>
}

/**
 * A plan refusal where it happened (REOS-203): a 422 with the guard PlanWorkspaceLimit, PlanBuilderSeatLimit or PlanFeatureMissing is shown as a Notice with the server's own message word for word
 * (it already says the limit, what is used and the way up) and a link to the Billing screen. Never a silent failure and never a generic error.
 */
export function PlanLimitNotice({ refusal }: { refusal: RefusalView }) {
  return (
    <Notice tone="warning" title={refusal.title} live action={<BillingLink href={billingHref(refusal.ways)} />}>{refusal.message}</Notice>
  )
}

/** The refusal of a plan limit in an error, or null for any other error (those keep the screen's own handling). */
export function planRefusalOf(e: unknown): RefusalView | null {
  if (!(e instanceof ApiError) || e.status !== 422) return null
  const r = refusalOf(e.body as { guard?: string; message?: string; items?: unknown } | null)
  return r.planLimit ? r : null
}

/** For a form that adds a workspace or a person: `capture(e)` stores a plan refusal and says so (the caller shows the other errors itself); `node` is the notice to render beside the form's own problem line. */
export function usePlanLimit() {
  const [refusal, setRefusal] = useState<RefusalView | null>(null)
  const capture = useCallback((e: unknown): boolean => { const r = planRefusalOf(e); setRefusal(r); return r !== null }, [])
  const clear = useCallback(() => setRefusal(null), [])
  return { refusal, capture, clear, node: refusal ? <PlanLimitNotice refusal={refusal} /> : null }
}
