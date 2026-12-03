import { get, post } from '../api.ts'

/** The readiness and gate-evidence summary (REOS-189, D58). Every route answers 404 while the AI module is off, so the screen asks the module list first and draws nothing when it is off. */
export interface SummaryRef { type: string; id: string; link: string }
export interface SummaryClaim { id: string; section: string; state: 'Ok' | 'Open' | 'Attention'; text: string; ref: SummaryRef }
export interface SummaryCount { section: string; total: number; attention: number }
export interface SummaryFacts {
  trainId: string; title: string; status: string; summarised: boolean; message: string | null; target: string; ready: boolean; asOf: string; inputHash: string; label: string
  counts: SummaryCount[]; claims: SummaryClaim[]
}
export interface SummaryNarrative { actionId: string | null; actionVersion: number | null; outcome: string; detail: string | null; text: string | null; withheld: boolean; withheldReason: string | null; model: string | null; at: string; fromCache: boolean }
export interface SummaryResult { facts: SummaryFacts; narrative: SummaryNarrative }

const base = '/api/v1/ai/summary/releases'
export const getSummary = (trainId: string) => get<SummaryFacts>(`${base}/${encodeURIComponent(trainId)}`)
export const narrateSummary = (trainId: string) => post<SummaryResult>(`${base}/${encodeURIComponent(trainId)}:narrate`, {})
