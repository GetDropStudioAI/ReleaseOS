import { get, post } from '../api.ts'
import type { DraftApi } from '../drafts/draftsApi.ts'
import type { DraftSummary, DraftView } from '../drafts/draftsLogic.ts'
import type { PirClusters } from './pirLogic.ts'

/** REOS-192 (D58): AI help with post-implementation reviews. Behind the AI module: with it off every call here is 404. Drafts need the audit-read roles; the patterns are readable by any role. */
export const createPirDraft = (trainId: string) => post<DraftView>('/api/v1/ai/pir/drafts', { trainId })
export const listPirDrafts = (trainId: string) => get<DraftSummary[]>(`/api/v1/ai/pir/drafts?trainId=${encodeURIComponent(trainId)}`)
export const getPirDraft = (id: string) => get<DraftView>(`/api/v1/ai/pir/drafts/${encodeURIComponent(id)}`)
export const decidePirDraft: DraftApi['decide'] = (id, body, version) => post<DraftView>(`/api/v1/ai/pir/drafts/${encodeURIComponent(id)}:decide`, body, version)
export const PIR_DRAFT_API: DraftApi = { get: getPirDraft, decide: decidePirDraft }
export const getPirClusters = () => get<PirClusters>('/api/v1/ai/pir/clusters')
