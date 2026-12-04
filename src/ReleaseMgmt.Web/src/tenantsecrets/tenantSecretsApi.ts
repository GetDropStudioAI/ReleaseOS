import { get, post } from '../api.ts'
import type { AccessEntry, KeyRow, KeyStatus, RewrapSummary, ShredResult, SweepSummary } from './tenantSecretsLogic.ts'

/** Everything under /tenant-secrets is the Admin policy (RTE and Release Manager) and the tenant is the signed-in person's own: no call names one, and none returns a key or a secret. */
const base = '/api/v1/tenant-secrets'
export const getKeys = () => get<KeyStatus>(`${base}/keys`)
export const getAccessLog = (limit = 50) => get<AccessEntry[]>(`${base}/access-log?limit=${limit}`)
/** `version` is the active key's version (If-Match): a 409 means somebody rotated first. */
export const rotateKey = (version: number) => post<KeyRow>(`${base}/keys:rotate`, {}, version)
export const rewrapKeys = () => post<RewrapSummary>(`${base}/keys:rewrap`, {})
export const sweepSecrets = () => post<SweepSummary>(`${base}/keys:sweep`, {})
export const shredKeys = (confirmSlug: string, reason: string) => post<ShredResult>(`${base}/keys:shred`, { confirmSlug, reason })
