import { del, get, post, put } from '../api.ts'
import type { ChangeRow, CabInput, Overview, Settings, TrainServiceNow } from './serviceNowLogic.ts'

/**
 * ServiceNow write-back (REOS-169). Reads are open to every signed-in role; everything that changes something is Policies.Admin (RTE and Release Manager). The client secret is sent once and never read back:
 * GET only says whether a client is stored.
 */
export const getOverview = () => get<Overview>('/api/v1/connectors/ServiceNow/writeback')
export const saveSettings = (b: { writeEnabled?: boolean; requireApproval?: boolean; changeType?: string; changeModel?: string; standardTemplateId?: string; cabGateName?: string }, version: number | null) =>
  put<Settings>('/api/v1/connectors/ServiceNow/writeback', b, version ?? undefined)
export const saveClient = (clientId: string, clientSecret: string) => put<boolean>('/api/v1/connectors/ServiceNow/writeback/credentials', { clientId, clientSecret })
export const clearClient = () => del<boolean>('/api/v1/connectors/ServiceNow/writeback/credentials')
export const listChanges = () => get<ChangeRow[]>('/api/v1/servicenow-changes')
export const requestChange = (trainId: string) => post<ChangeRow>('/api/v1/servicenow-changes:request', { trainId })
export const approveAll = () => post<number>('/api/v1/servicenow-changes:approve', {})
export const retryChange = (id: string, version: number) => post<ChangeRow>(`/api/v1/servicenow-changes/${id}:retry`, {}, version)
export const runNow = () => post<unknown>('/api/v1/connectors/ServiceNow/writeback:run', {})
export const getTrainView = (trainId: string) => get<TrainServiceNow>(`/api/v1/trains/${trainId}/servicenow`)
export type { CabInput }
