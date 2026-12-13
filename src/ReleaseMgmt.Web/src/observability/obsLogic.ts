import type { Tone } from '../ui'

/** REOS-206: the shapes the observability API answers and the words and tones the screens show for them. Pure; tests-unit/observability.test.ts. */
export interface Slo { name: string; target: number; sli: number; good: number; total: number; budgetUsed: number; budgetRemaining: number; burnRate: number; status: string }
export interface Quota { integration: string; used: number; limit: number; fraction: number; status: string }
export interface AlertRow { id: string; kind: string; message: string; occurrenceCount: number; firstAt: string; lastAt: string; resolved: boolean }
export interface Finding { rule: string; message: string; tenant?: string }
export interface TenantView {
  tenant: string; generatedAt: string; isOperator: boolean
  targets: { availability: number; latency: number; latencyThresholdMs: number; windowMinutes: number; burnRate: number }
  slo: { requests: number; p95Ms: number; windowMinutes: number; availability: Slo; latency: Slo }
  quota: Quota[]; findings: Finding[]; alerts: AlertRow[]
}
export interface TenantSlo { tenant: string; windowMinutes: number; requests: number; p95Ms: number; availability: Slo; latency: Slo; quota: Quota[] }
export interface OperatorView { tenants: TenantSlo[]; findings: Required<Finding>[] }
export interface PublicStatus {
  generatedAt: string; overall: string; windowMinutes: number
  components: { name: string; state: string }[]
  availability: Slo; latency: Slo
}

/** A ratio as a percentage with a plain percent sign. */
export const pct = (ratio: number, decimals = 2) => `${(ratio * 100).toFixed(decimals)}%`

const SLO_WORD: Record<string, string> = { Met: 'Met', AtRisk: 'At risk', Breached: 'Breached', NoData: 'No data' }
export const sloWord = (status: string) => SLO_WORD[status] ?? status
export function sloTone(status: string): Tone { return status === 'Met' ? 'success' : status === 'AtRisk' ? 'warning' : status === 'Breached' ? 'danger' : 'neutral' }

const QUOTA_WORD: Record<string, string> = { Ok: 'Within quota', Warning: 'Nearly used', Exhausted: 'Used up' }
export const quotaWord = (status: string) => QUOTA_WORD[status] ?? status
export function quotaTone(status: string): Tone { return status === 'Ok' ? 'success' : status === 'Warning' ? 'warning' : 'danger' }

export function stateTone(state: string): Tone { return state === 'Operational' ? 'success' : state === 'Degraded' ? 'warning' : state === 'Outage' ? 'danger' : 'neutral' }

/** "62% of the error budget left", or "Budget used up (−40%)": a negative budget means the target is already missed in this window. */
export function budgetText(s: Slo): string {
  if (s.status === 'NoData') return 'No requests in this window yet'
  return s.budgetRemaining < 0 ? `Budget used up (${pct(s.budgetRemaining, 0)})` : `${pct(s.budgetRemaining, 0)} of the error budget left`
}

export const RULE_WORD: Record<string, string> = {
  ErrorBudgetBurn: 'Error budget burning', LatencyBudgetBurn: 'Latency budget burning', NoisyNeighbour: 'Noisy neighbour', QuotaWarning: 'Quota nearly used', QuotaExhausted: 'Quota used up',
}
/** The alert's kind is a SyncAlerts kind (Mismatch for budget burns, RateLimited for noisy neighbour and quota): the message carries the rule's meaning. */
export const alertWord = (kind: string) => (kind === 'Mismatch' ? 'Budget burning' : kind === 'RateLimited' ? 'Capacity' : kind)

export function windowWords(minutes: number): string {
  if (minutes % 1440 === 0) { const d = minutes / 1440; return d === 1 ? 'the last 24 hours' : `the last ${d} days` }
  if (minutes % 60 === 0) return `the last ${minutes / 60} hours`
  return `the last ${minutes} minutes`
}

/** The overall line of the public page, in words. */
export function overallWords(state: string): string {
  return state === 'Operational' ? 'All systems operational' : state === 'Degraded' ? 'Some systems are degraded' : state === 'Outage' ? 'Some systems are down' : 'Status unknown'
}
