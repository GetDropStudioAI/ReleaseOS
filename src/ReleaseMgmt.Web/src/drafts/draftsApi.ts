import { get, post, put } from '../api.ts'
import type { DraftSummary, DraftView, MessageTemplate } from './draftsLogic.ts'

/** REOS-188 (D58): drafted release notes and stakeholder messages. Behind the AI module: with it off every call here is 404. */
export const createDraft = (body: { trainId: string; kind: string; templateId?: string }) => post<DraftView>('/api/v1/drafts', body)
export const listDrafts = (trainId: string) => get<DraftSummary[]>(`/api/v1/drafts?trainId=${encodeURIComponent(trainId)}`)
export const getDraft = (id: string) => get<DraftView>(`/api/v1/drafts/${id}`)
export const decideDraft = (id: string, body: { decision: 'Accepted' | 'Edited' | 'Rejected'; finalText?: string; note?: string; acknowledgeFlags?: boolean }, version: number) =>
  post<DraftView>(`/api/v1/drafts/${id}:decide`, body, version)

/** The release's message templates (existing endpoint) and the existing edit of one, used only when a person presses "Use as message text". */
export const listTemplates = (trainId: string) => get<MessageTemplate[]>(`/api/v1/trains/${trainId}/comms`)
export const getTemplate = (id: string) => get<MessageTemplate>(`/api/v1/comm-templates/${id}`)
export const saveTemplate = (id: string, body: { audience: string; subjectLine: string; markdownBody: string }, version: number) => put<MessageTemplate>(`/api/v1/comm-templates/${id}`, body, version)

/** The calls a draft panel needs. Release notes and messages use /drafts; a post-implementation review summary (REOS-192) uses /ai/pir/drafts (audit-read roles only). */
export interface DraftApi {
  get: (id: string) => Promise<DraftView>
  decide: (id: string, body: { decision: 'Accepted' | 'Edited' | 'Rejected'; finalText?: string; note?: string; acknowledgeFlags?: boolean }, version: number) => Promise<DraftView>
}
export const RELEASE_DRAFT_API: DraftApi = { get: getDraft, decide: decideDraft }
