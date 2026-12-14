import { get, post } from '../api.ts'
import type { OffboardingSummary, HoldView } from './offboardingLogic.ts'

/**
 * Tenant export, deletion and offboarding (REOS-205). Everything is Policies.Admin (RTE and Release Manager) and about the signed-in person's own organisation: no value names a tenant. There is no call that deletes:
 * `requestDeletion` records a request (typed confirmation, If-Match = the offboarding's version) that the server carries out only after the retention period and never under a legal hold. The operator's legal-hold
 * calls name a tenant on purpose and answer 403 to anyone who is not an administrator of the default tenant.
 */
export const getOffboarding = () => get<OffboardingSummary>('/api/v1/offboarding')
export const openOffboarding = (reason: string) => post<OffboardingSummary>('/api/v1/offboarding', { reason })
export const completeStep = (key: string, note: string, version: number) => post<OffboardingSummary>(`/api/v1/offboarding/steps/${encodeURIComponent(key)}:complete`, { note }, version)
export const cancelOffboarding = (version: number) => post<OffboardingSummary>('/api/v1/offboarding:cancel', {}, version)
export const requestDeletion = (confirmation: string, continueWithoutExport: boolean, version: number) => post<OffboardingSummary>('/api/v1/offboarding/deletion-request', { confirmation, continueWithoutExport }, version)
export const requestExport = () => post<unknown>('/api/v1/offboarding/exports', {})
export const exportFileUrl = (id: string) => `/api/v1/offboarding/exports/${encodeURIComponent(id)}/file`

export const listHolds = (tenantId: string) => get<HoldView[]>(`/api/v1/operator/tenants/${encodeURIComponent(tenantId)}/legal-holds`)
export const placeHold = (tenantId: string, scope: string, reference: string, reason: string) => post<HoldView>(`/api/v1/operator/tenants/${encodeURIComponent(tenantId)}/legal-holds`, { scope, reference, reason })
export const releaseHold = (tenantId: string, holdId: string, note: string, version: number) => post<HoldView>(`/api/v1/operator/tenants/${encodeURIComponent(tenantId)}/legal-holds/${encodeURIComponent(holdId)}:release`, { note }, version)
