import { del, get, post } from '../api.ts'

/** REOS-218: GET /api/v1/data-quality and its mutes. The server decides what a person may see; this only reads and, for an administrator, mutes. */
export type Severity = 'NeedsAction' | 'WorthALook'

export interface MuteView { id: string; reason: string; mutedBy: string; mutedAt: string; expiresAt: string }
export interface Finding {
  key: string; ruleKey: string; group: string; severity: Severity; severityWord: string; subject: string; detail: string; path: string; whoCanFix: string; mute: MuteView | null
}
export interface Rule { key: string; group: string; name: string; threshold: string; severity: Severity; explanation: string; whoCanFix: string }
export interface NotEvaluated { ruleKey: string; ruleName: string; reason: string }
export interface DataQualityReport {
  asOf: string; rules: Rule[]; findings: Finding[]; muted: Finding[]; notEvaluated: NotEvaluated[]
  needsAction: number; worthALook: number; mutedCount: number; muteProblem: string | null
}
export interface DataQualitySummary { asOf: string; needsAction: number; worthALook: number; muted: number; notEvaluated: number }

export const getDataQuality = () => get<DataQualityReport>('/api/v1/data-quality')
export const getDataQualitySummary = () => get<DataQualitySummary>('/api/v1/data-quality/summary')
export const muteFinding = (findingKey: string, reason: string, days: number) => post<Finding>('/api/v1/data-quality/mutes', { findingKey, reason, days })
export const unmuteFinding = (findingKey: string) => del<boolean>(`/api/v1/data-quality/mutes?findingKey=${encodeURIComponent(findingKey)}`)
