import type { Tone } from '../ui'

/** The pure parts of the runbook drafts screen (REOS-191; D58): the shapes the API returns and the words the screen uses. Tested without a browser. */
export interface RdPerson { id: string; name: string }
export interface RdCitation { key: string; known: boolean }
export interface RdFlag { code: string; message: string }
export interface RdStep {
  code: string; section: string; title: string; instructions: string; offsetMinutes: number; durationMin: number; dependsOn: string[]
  changesState: boolean; undoStep: string | null; undoNote: string | null; sources: string[]; review: boolean
}
export interface RdChecked { step: RdStep; citations: RdCitation[]; flags: RdFlag[]; needsUndo: boolean; flagged: boolean; hard: boolean }
export interface RdSource { key: string; kind: string; text: string; cited: boolean }
export interface RdApplied { at: string; byName: string | null; steps: number }
export interface RunbookDraftView {
  id: string; trainId: string; trainTitle: string | null; label: string; state: string; outcome: string; detail: string | null; decision: string; stale: boolean; factsGiven: number
  readable: boolean; parseError: string | null; steps: RdChecked[]; planFlags: RdFlag[]; flaggedCount: number; unprotected: RdChecked[]; hasHardFault: boolean; sources: RdSource[]
  draftText: string | null; finalText: string | null; decisionNote: string | null; model: string | null; promptVersion: string
  requestedBy: RdPerson | null; requestedAt: string; decidedBy: RdPerson | null; decidedAt: string | null; applied: RdApplied | null; version: number; integrityOk: boolean
}
export interface RdRun { runId: string; startedAt: string; endedAt: string | null; outcome: string | null; startedById: string; startedByName: string }
export interface RehearsalStatus {
  trainId: string; stepCount: number; lastCompleted: RdRun | null; lastAttempt: RdRun | null; inProgress: RdRun | null; completedRehearsals: number
  aiDrafted: { actionId: string; appliedAt: string; appliedByName: string | null; acceptedByName: string | null; acceptedAt: string | null; decision: string } | null
  rehearsedSinceDraft: boolean; liveAllowed: boolean; liveBlockedReason: string | null; state: string
}

export const RUNBOOK_KIND = 'runbook'

/** Every flag is a sentence in words, never colour alone. */
export const FLAG_WORDS: Record<string, string> = {
  NoUndoPath: 'No undo path', BadUndo: 'Undo step not in Rollback', Uncited: 'No source cited', UnknownSource: 'Unknown source', ModelUnsure: 'Model unsure', NoRollbackSection: 'No Rollback section',
  UnknownDependency: 'Unknown dependency', DependencyCycle: 'Dependency loop', DuplicateCode: 'Duplicate code', BadStep: 'Step cannot be applied',
}
export const flagWord = (code: string): string => FLAG_WORDS[code] ?? code

/** Minutes from the deployment window start, as a person says it: "At the start", "30 min after the start", "30 min before the start". */
export function offsetText(min: number): string {
  if (min === 0) return 'At the start'
  const a = Math.abs(min), h = Math.floor(a / 60), m = a % 60
  const span = h > 0 ? `${h} h${m > 0 ? ` ${m} min` : ''}` : `${m} min`
  return `${span} ${min < 0 ? 'before' : 'after'} the start`
}

export const stateTone = (state: string): Tone => (state === 'Rejected' ? 'danger' : state.startsWith('Reviewed and rehearsed') || state === 'Rehearsed' ? 'success' : state === 'Not rehearsed' ? 'neutral' : 'warning')

/** One line a person reads first: how much of the plan needs them. */
export function planSummary(d: Pick<RunbookDraftView, 'steps' | 'flaggedCount' | 'unprotected' | 'readable' | 'parseError'>): string {
  if (!d.readable) return `The model's answer could not be read as a plan: ${d.parseError ?? 'unknown reason'}.`
  if (d.steps.length === 0) return 'The plan has no steps.'
  const base = `${d.steps.length} steps, ${d.flaggedCount === 0 ? 'none flagged' : `${d.flaggedCount} flagged for review`}.`
  return d.unprotected.length === 0 ? `${base} Every state-changing step has an undo step.` : `${base} ${d.unprotected.length} state-changing step${d.unprotected.length === 1 ? ' has' : 's have'} no usable undo path: ${d.unprotected.map(u => u.step.code).join(', ')}.`
}

/** May this person record the decision? The requester, or an RTE or Release Manager (the API checks again). */
export const canDecideRunbook = (d: Pick<RunbookDraftView, 'decision' | 'outcome' | 'requestedBy'>, me: { id: string; roles: string[] }): boolean =>
  d.outcome === 'Completed' && d.decision === 'Pending' && (d.requestedBy?.id === me.id || me.roles.includes('RTE') || me.roles.includes('ReleaseManager'))

/** Applying is for an RTE or Release Manager, once, and only for a draft a person has accepted. */
export const canApplyRunbook = (d: Pick<RunbookDraftView, 'decision' | 'applied' | 'hasHardFault'>, roles: string[]): boolean =>
  (d.decision === 'Accepted' || d.decision === 'Edited') && d.applied === null && !d.hasHardFault && (roles.includes('RTE') || roles.includes('ReleaseManager'))

/** The rehearsal line of the Runbook panel, in words. */
export function rehearsalSentence(s: Pick<RehearsalStatus, 'lastCompleted' | 'inProgress' | 'state'>): string {
  if (s.lastCompleted) return `Last rehearsed by ${s.lastCompleted.startedByName}`
  return s.inProgress ? `A rehearsal started by ${s.inProgress.startedByName} is in progress` : 'Never rehearsed'
}
