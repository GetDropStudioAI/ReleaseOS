import { del, get, post, put } from '../api.ts'
import type { CatalogReport, Detail, Overview, Preview, Recipient, Schedule, SendCopy, SendRow } from './scheduleLogic.ts'

/** Everything here is Policies.Admin (RTE and Release Manager). The unsubscribe routes are anonymous, are the link in each mail and have no screen call. A status changes only through activate and pause; there is no PATCH. */
const base = '/api/v1/scheduled-reports'
export const listSchedules = () => get<Overview>(base)
export const getCatalog = () => get<CatalogReport[]>(`${base}/catalog`)
export const getSchedule = (id: string) => get<Detail>(`${base}/${id}`)
export const createSchedule = (b: Record<string, unknown>) => post<Schedule>(base, b)
export const updateSchedule = (id: string, b: Record<string, unknown>, version: number) => put<Schedule>(`${base}/${id}`, b, version)
export const activate = (id: string, version: number) => post<Schedule>(`${base}/${id}:activate`, {}, version)
export const pause = (id: string, reason: string, version: number) => post<Schedule>(`${base}/${id}:pause`, { reason }, version)
export const takeOver = (id: string, version: number) => post<Schedule>(`${base}/${id}:take-over`, {}, version)
export const getPreview = (id: string) => get<Preview>(`${base}/${id}/preview`)
export const sendNow = (id: string) => post<SendRow>(`${base}/${id}:send`, {})
export const sendTest = (id: string) => post<SendRow>(`${base}/${id}:test`, {})
export const addRecipient = (id: string, b: { userId?: string; address?: string }) => post<Recipient>(`${base}/${id}/recipients`, b)
export const removeRecipient = (id: string, recipientId: string, version: number) => del<boolean>(`${base}/${id}/recipients/${recipientId}`, version)
export const listSends = (scheduleId: string | null) => get<{ sends: SendRow[] }>(`${base}/send-log?take=50${scheduleId ? `&scheduleId=${encodeURIComponent(scheduleId)}` : ''}`)
export const getSend = (id: string) => get<SendCopy>(`${base}/send-log/${id}`)
export const attachmentUrl = (id: string) => `${base}/send-log/${id}/attachment`
