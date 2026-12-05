import type { Tone } from '../ui'

/** The pure parts of the drafts screen (REOS-188; D58): the shapes the API returns and the words the screen uses. Tested without a browser. */
export interface DraftPerson { id: string; name: string }
export interface DraftCitation { key: string; known: boolean }
export interface DraftFlag { code: string; message: string }
export interface DraftSentence { index: number; text: string; heading: boolean; citations: DraftCitation[]; flags: DraftFlag[] }
export interface DraftSource { key: string; kind: string; text: string; cited: boolean }
export interface DraftView {
  id: string; kind: 'release-notes' | 'comms' | 'pir'; featureName: string; trainId: string; trainTitle: string | null; templateId: string | null
  outcome: string; detail: string | null; decision: string; stale: boolean; manifestConnected: boolean; factsGiven: number
  sentences: DraftSentence[]; flaggedCount: number; uncitedCount: number; finalSentences: DraftSentence[]; finalFlaggedCount: number; sources: DraftSource[]
  draftText: string | null; finalText: string | null; cleanText: string | null; decisionNote: string | null; model: string | null; promptVersion: string
  requestedBy: DraftPerson | null; requestedAt: string; decidedBy: DraftPerson | null; decidedAt: string | null; version: number; integrityOk: boolean
}
export interface DraftSummary { id: string; feature: string; featureName: string; model: string | null; outcome: string; decision: string; requestedBy: DraftPerson | null; requestedAt: string; decidedBy: DraftPerson | null; decidedAt: string | null }
export interface MessageTemplate { id: string; audience: string; subjectLine: string; markdownBody: string; templateType: string; version: number; dispatched: boolean }

export const KINDS = [{ value: 'release-notes', label: 'Release notes' }, { value: 'comms', label: 'Stakeholder message' }, { value: 'runbook', label: 'Runbook and rollback plan' }]
export const kindWord = (k: string): string => (k === 'comms' ? 'Stakeholder message' : k === 'pir' ? 'Review summary' : 'Release notes')

/** Every flag is a sentence in words, never colour alone. */
export const FLAG_WORDS: Record<string, string> = {
  Uncited: 'No source cited', UnknownSource: 'Unknown source', FigureNotInSource: 'Figure not in source', ModelUnsure: 'Model unsure',
}
export const flagWord = (code: string): string => FLAG_WORDS[code] ?? code

export const decisionWord = (d: string): string =>
  d === 'Pending' ? 'Awaiting review' : d === 'Accepted' ? 'Accepted' : d === 'Edited' ? 'Edited and accepted' : d === 'Rejected' ? 'Rejected' : d === 'NotApplicable' ? 'No draft' : d
export const decisionTone = (d: string): Tone => (d === 'Pending' ? 'warning' : d === 'Accepted' || d === 'Edited' ? 'success' : d === 'Rejected' ? 'danger' : 'neutral')

/** "Gate:0193abcd-…" -> "Gate 0193abcd…": the kind and the start of the row id, which is what the audit trail holds. */
export function keyText(key: string): string {
  const i = key.indexOf(':')
  if (i < 0) return key
  const id = key.slice(i + 1)
  return `${key.slice(0, i)} ${id.length > 10 ? id.slice(0, 8) + '…' : id}`
}

/** One line a person reads first: how much of the draft needs them. */
export function reviewSummary(d: Pick<DraftView, 'sentences' | 'flaggedCount' | 'uncitedCount'>): string {
  const claims = d.sentences.filter(s => !s.heading).length
  if (claims === 0) return 'The draft has no sentences.'
  if (d.flaggedCount === 0) return `${claims} sentences, every one cites a source record and none is flagged.`
  return `${claims} sentences, ${d.flaggedCount} flagged for review${d.uncitedCount > 0 ? `, ${d.uncitedCount} with no source cited` : ''}.`
}

/** May this person record the decision? The requester, or an administrator (the API checks again). */
export const canDecideDraft = (d: Pick<DraftView, 'decision' | 'outcome' | 'requestedBy'>, me: { id: string; roles: string[] }): boolean =>
  d.outcome === 'Completed' && d.decision === 'Pending' && (d.requestedBy?.id === me.id || me.roles.includes('RTE') || me.roles.includes('ReleaseManager'))

/** Only an RTE or Release Manager asks for a draft (the API's Plan policy). */
export const canAskForDraft = (roles: string[]): boolean => roles.includes('RTE') || roles.includes('ReleaseManager')
