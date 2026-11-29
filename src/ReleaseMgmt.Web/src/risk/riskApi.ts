import { get, post } from '../api.ts'
import type { Tone } from '../ui'

/** The explainable release risk score (REOS-187, D58). Every route answers 404 while the AI module is off, so the screen asks the module list first and shows nothing when it is off. */
export interface RiskEvidence { type: string; id: string; text: string }
export interface RiskFactor { rule: string; label: string; applied: boolean; points: number; maxPoints: number; why: string; source: string; evidence: RiskEvidence[] }
export interface RiskView {
  trainId: string; title: string; status: string; scored: boolean; level: string | null; score: number | null; levelRule: string; rulesVersion: string; asOf: string
  inputHash: string; factors: RiskFactor[]; historyNote: string; advisory: string; message: string | null
}
export interface RiskRuleInfo { rule: string; label: string; maxPoints: number; points: string; description: string; source: string }
export interface RiskComputation {
  risk: RiskView; canonicalInputs: string
  rules: { rulesVersion: string; rules: RiskRuleInfo[]; levelRule: string; thresholds: { nearFreezeHours: number; priorFailureLookbackDays: number; minHistory: number; historyHighRatePercent: number; historyMediumRatePercent: number } }
}
export interface RiskExplanation { actionId: string | null; actionVersion: number | null; outcome: string; detail: string | null; text: string | null; withheld: boolean; withheldReason: string | null; model: string | null; at: string }
export interface RiskExplainResult { risk: RiskView; explanation: RiskExplanation }
export interface AccuracyBand { level: string; releases: number; failed: number; withIssues: number; failureRatePercent: number | null }
export interface AccuracyRow { trainId: string; title: string; level: string; score: number; scoredAt: string; outcome: string; failed: boolean }
export interface RiskAccuracy { asOf: string; closedReleases: number; tracked: number; bands: AccuracyBand[]; summary: string; method: string; rows: AccuracyRow[] }
export type { Tone }

const base = '/api/v1/ai/risk'
export const getRisk = (trainId: string) => get<RiskView>(`${base}/releases/${encodeURIComponent(trainId)}`)
export const getComputation = (trainId: string) => get<RiskComputation>(`${base}/releases/${encodeURIComponent(trainId)}/computation`)
export const explainRisk = (trainId: string) => post<RiskExplainResult>(`${base}/releases/${encodeURIComponent(trainId)}:explain`, {})
export const getAccuracy = () => get<RiskAccuracy>(`${base}/accuracy`)
/** The person's decision on the AI wording: the same action every AI draft uses (REOS-184). */
export const decideWording = (actionId: string, decision: 'Accepted' | 'Rejected', version: number) => post<unknown>(`/api/v1/ai/actions/${encodeURIComponent(actionId)}:decide`, { decision }, version)
