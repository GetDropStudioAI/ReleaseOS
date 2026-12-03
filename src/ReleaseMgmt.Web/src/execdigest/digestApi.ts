import { del, get, post, put } from '../api.ts'
import type { DigestOverview, DigestPreview, DigestSend, DigestSendCopy, DigestSettings } from './digestLogic.ts'

/** Everything here is Policies.Admin (RTE and Release Manager). The unsubscribe routes are anonymous, are the link in each mail and have no screen call. */
export const getDigest = () => get<DigestOverview>('/api/v1/exec-digest')
export const saveSettings = (b: { scope: string; weekDay: number; sendTime: string; zoneId: string; subject: string }, version: number | null) => put<DigestSettings>('/api/v1/exec-digest', b, version ?? undefined)
export const setEnabled = (enabled: boolean, version: number) => put<DigestSettings>('/api/v1/exec-digest/enabled', { enabled }, version)
export const getPreview = () => get<DigestPreview>('/api/v1/exec-digest/preview')
export const sendNow = () => post<DigestSend>('/api/v1/exec-digest:send', {})
export const sendTest = () => post<DigestSend>('/api/v1/exec-digest:test', {})
export const addRecipient = (b: { userId?: string; address?: string }) => post<unknown>('/api/v1/exec-digest/recipients', b)
export const removeRecipient = (id: string, version: number) => del<boolean>(`/api/v1/exec-digest/recipients/${id}`, version)
export const listSends = () => get<{ sends: DigestSend[] }>('/api/v1/exec-digest/sends?take=50')
export const getSend = (id: string) => get<DigestSendCopy>(`/api/v1/exec-digest/sends/${id}`)
