import { get } from '../api.ts'
import type { OperatorView, PublicStatus, TenantView } from './obsLogic.ts'

/** Everything under /observability is the Admin policy and the Observability module (404 while it is off); /status.json is public. */
export const getTenantView = () => get<TenantView>('/api/v1/observability/tenant')
export const getOperatorView = () => get<OperatorView>('/api/v1/observability/operator')
export const getPublicStatus = () => get<PublicStatus>('/status.json')

/** The generated SLO report (Markdown), as text. `all` is the operator's report of every tenant. */
export async function getSloReport(all: boolean): Promise<string> {
  const r = await fetch(`/api/v1/observability/slo-report${all ? '?scope=all' : ''}`)
  if (!r.ok) throw new Error(`The SLO report could not be made (${r.status}).`)
  return r.text()
}
