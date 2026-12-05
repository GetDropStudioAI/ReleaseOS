import { get, post } from '../api.ts'
import type { DraftSummary } from '../drafts/draftsLogic.ts'
import type { RehearsalStatus, RunbookDraftView } from './runbookDraftsLogic.ts'

/** REOS-191 (D58): drafted runbook and rollback plans. Behind the AI module: with it off every call here but the rehearsal read is 404. */
export const createRunbookDraft = (trainId: string) => post<RunbookDraftView>('/api/v1/runbook-drafts', { trainId })
export const listRunbookDrafts = (trainId: string) => get<DraftSummary[]>(`/api/v1/runbook-drafts?trainId=${encodeURIComponent(trainId)}`)
export const getRunbookDraft = (id: string) => get<RunbookDraftView>(`/api/v1/runbook-drafts/${id}`)
export const decideRunbookDraft = (id: string, body: { decision: 'Accepted' | 'Rejected'; note?: string; acknowledgeFlags?: boolean }, version: number) =>
  post<RunbookDraftView>(`/api/v1/runbook-drafts/${id}:decide`, body, version)
export const applyRunbookDraft = (id: string, version: number) => post<RunbookDraftView>(`/api/v1/runbook-drafts/${id}:apply`, {}, version)
/** Not part of the AI module: it reads run rows, and the Live-run rule holds with the module off. */
export const getRehearsal = (trainId: string) => get<RehearsalStatus>(`/api/v1/trains/${trainId}/runbook/rehearsal`)
