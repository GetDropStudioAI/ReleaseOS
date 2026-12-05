import { get, post, put } from '../api.ts'
import type { BillingSummary, Interval, PriceList } from './billingLogic.ts'

/**
 * Plans, entitlements and billing (REOS-203). The price list is public (no sign-in); everything else is Policies.Admin (RTE and Release Manager) and about the signed-in person's own organisation.
 * Every change answers the new BillingSummary. A change to an existing subscription carries its version as If-Match (0 when there is none): 409 is a stale version, 422 a refusal with `{guard, message, items}`.
 */
export const getPrices = () => get<PriceList>('/api/v1/billing/prices')
export const getBilling = () => get<BillingSummary>('/api/v1/billing')
export const startTrial = (planKey: string) => post<BillingSummary>('/api/v1/billing/trial', { planKey })
export const subscribe = (planKey: string, interval: Interval, extraBuilderSeats: number, version: number) => post<BillingSummary>('/api/v1/billing/subscription', { planKey, interval, extraBuilderSeats }, version)
export const changePlan = (planKey: string, version: number) => post<BillingSummary>('/api/v1/billing/subscription:change-plan', { planKey }, version)
export const cancelSubscription = (version: number) => post<BillingSummary>('/api/v1/billing/subscription:cancel', {}, version)
export const setSeats = (extraBuilderSeats: number, version: number) => put<BillingSummary>('/api/v1/billing/seats', { extraBuilderSeats }, version)
export const addAddOn = (moduleKey: string) => post<BillingSummary>(`/api/v1/billing/add-ons/${encodeURIComponent(moduleKey)}:add`, {})
export const cancelAddOn = (moduleKey: string) => post<BillingSummary>(`/api/v1/billing/add-ons/${encodeURIComponent(moduleKey)}:cancel`, {})
export const buyCreditPack = (packKey: string, workspaceId: string) => post<BillingSummary>('/api/v1/billing/credit-packs', { packKey, workspaceId })
export const reconcile = () => post<BillingSummary>('/api/v1/billing:reconcile', {})
