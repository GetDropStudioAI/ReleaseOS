import { del, get, post, put } from '../api.ts'
import type { Authorize, ItemRow, Overview, Settings } from './microsoft365Logic.ts'

/**
 * Microsoft 365 write-back (REOS-172). Reads are open to every signed-in role; everything that changes something is Policies.Admin (RTE and Release Manager). The client secret is sent once and never read back:
 * GET only says whether one is stored and whether a sign-in is. The consent runs at Microsoft: authorize gives the address, the page comes back with a code, exchange finishes it.
 */
export const getOverview = () => get<Overview>('/api/v1/connectors/Microsoft365/writeback')
export type SettingsBody = Partial<Pick<Settings, 'writeEnabled' | 'requireApproval' | 'outlookEnabled' | 'teamsEnabled'>> & Partial<Record<'entraTenantId' | 'clientId' | 'calendarId' | 'calendarLabel' | 'teamId' | 'channelId' | 'channelLabel', string>>
export const saveSettings = (b: SettingsBody, version: number | null) => put<Settings>('/api/v1/connectors/Microsoft365/writeback', b, version ?? undefined)
export const saveSecret = (clientSecret: string) => put<boolean>('/api/v1/connectors/Microsoft365/writeback/credentials', { clientSecret })
export const disconnect = () => del<boolean>('/api/v1/connectors/Microsoft365/writeback/credentials')
export const listItems = () => get<ItemRow[]>('/api/v1/microsoft365-items')
export const announce = (b: { trainId?: string; title: string; text: string }) => post<ItemRow>('/api/v1/microsoft365-items:announce', b)
export const approveAll = () => post<number>('/api/v1/microsoft365-items:approve', {})
export const retryItem = (id: string, version: number) => post<ItemRow>(`/api/v1/microsoft365-items/${id}:retry`, {}, version)
export const runNow = () => post<unknown>('/api/v1/connectors/Microsoft365/writeback:run', {})
export const authorizeUrl = (redirectUri: string) => get<Authorize>(`/api/v1/connectors/Microsoft365/oauth/authorize?redirectUri=${encodeURIComponent(redirectUri)}`)
export const exchangeCode = (b: { code: string; redirectUri: string; state: string }) => post<Settings>('/api/v1/connectors/Microsoft365/oauth:exchange', b)
