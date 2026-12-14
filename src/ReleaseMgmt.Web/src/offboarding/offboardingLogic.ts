// REOS-205: tenant export, deletion and offboarding: the words for each state (a status is always a word beside a dot, never colour alone), what a person must type and see before a deletion is recorded,
// the sizes and checksums as short readable text, and the refusal messages. Pure functions, no DOM: tests-unit/offboarding.test.ts.
import type { Tone } from '../ui/tone.ts'

export interface ChecklistItemView { key: string; title: string; mode: 'Manual' | 'Automatic' | 'Computed'; status: 'Pending' | 'Done' | 'Blocked'; detail: string | null; completedAt: string | null; completedBy: string | null; version: number | null }
export interface ExportView {
  id: string; offboardingId: string | null; status: 'Queued' | 'Running' | 'Done' | 'Failed' | 'Expired'; region: string; requestedAt: string; completedAt: string | null; expiresAt: string | null; fileName: string | null
  archiveBytes: number | null; archiveSha256: string | null; manifestSha256: string | null; dataSha256: string | null; tables: number | null; rows: number | null; files: number | null; error: string | null
  verifiedAt: string | null; verifyOutcome: string | null; downloadable: boolean; version: number
}
export interface HoldView { id: string; scope: 'Audit' | 'All'; status: 'Active' | 'Released'; placedAt: string; releasedAt: string | null; reference: string | null; reason: string | null; version: number }
export interface CertificateView {
  id: string; tenantSlug: string; tenantName: string; region: string; deletionRequestedAt: string; deleteNotBefore: string; deletedAt: string; tablesPurged: number; rowsPurged: number; filesPurged: number; rowsRetained: number
  retainedSummary: string; exportId: string | null; exportManifestSha256: string | null; backupsExpireAt: string; auditRetainUntil: string; contentSha256: string; issuedAt: string
}
export interface OffboardingView {
  id: string; status: 'Open' | 'DeletionRequested' | 'Deleted' | 'Canceled'; reason: string | null; region: string; retentionDays: number; backupWindowDays: number; auditRetentionYears: number; exportWaived: boolean
  requestedAt: string; deletionRequestedAt: string | null; deleteNotBefore: string | null; deletedAt: string | null; backupsExpireAt: string | null; auditRetainUntil: string | null; auditPurgedAt: string | null
  canceledAt: string | null; version: number; checklist: ChecklistItemView[]; canRequestDeletion: boolean; blockers: string[]
}
export interface OffboardingSummary {
  enabled: boolean; tenantId: string; tenantName: string; tenantSlug: string; region: string; settings: { retentionDays: number; backupWindowDays: number; exportDownloadDays: number; auditRetentionYears: number }
  current: OffboardingView | null; exports: ExportView[]; holds: HoldView[]; certificate: CertificateView | null; isDefaultTenant: boolean; now: string
}

export const OFF_OFF_TITLE = 'Tenant offboarding is switched off on this installation'
export const OFF_OFF_BODY = 'The administrator of this installation turns it on with the setting Offboarding:Enabled. Until then nothing can be exported for offboarding or deleted from here.'
export const DEFAULT_TENANT_NOTE = 'This is the installation’s own organisation. You can take an export of its data, but it cannot be offboarded or deleted from here.'

export type Word = { word: string; tone: Tone }

export function offboardingState(status: OffboardingView['status']): Word {
  switch (status) {
    case 'Open': return { word: 'In progress', tone: 'info' }
    case 'DeletionRequested': return { word: 'Deletion requested', tone: 'warning' }
    case 'Deleted': return { word: 'Deleted', tone: 'success' }
    case 'Canceled': return { word: 'Canceled', tone: 'neutral' }
  }
}

export function exportState(e: Pick<ExportView, 'status' | 'verifiedAt'>): Word {
  switch (e.status) {
    case 'Queued': return { word: 'Waiting', tone: 'neutral' }
    case 'Running': return { word: 'Running', tone: 'info' }
    case 'Done': return e.verifiedAt ? { word: 'Ready and checked', tone: 'success' } : { word: 'Ready', tone: 'warning' }
    case 'Failed': return { word: 'Failed', tone: 'danger' }
    case 'Expired': return { word: 'Expired', tone: 'neutral' }
  }
}

export function stepState(status: ChecklistItemView['status']): Word {
  return status === 'Done' ? { word: 'Done', tone: 'success' } : status === 'Blocked' ? { word: 'Blocked', tone: 'danger' } : { word: 'To do', tone: 'neutral' }
}

export function holdState(h: Pick<HoldView, 'status' | 'scope'>): Word {
  return h.status === 'Released' ? { word: 'Released', tone: 'neutral' } : h.scope === 'All' ? { word: 'Hold: deletion stopped', tone: 'danger' } : { word: 'Hold: audit data kept', tone: 'warning' }
}

/** Something is still being rendered: the screen refreshes every few seconds until it is not. */
export const isBusy = (s: OffboardingSummary | null): boolean => !!s && s.exports.some(e => e.status === 'Queued' || e.status === 'Running')

export function formatBytes(n: number | null): string {
  if (n === null) return '—'
  if (n < 1024) return `${n} bytes`
  const units = ['KB', 'MB', 'GB', 'TB']; let v = n / 1024, i = 0
  while (v >= 1024 && i < units.length - 1) { v /= 1024; i++ }
  return `${v < 10 ? v.toFixed(1) : Math.round(v)} ${units[i]}`
}

export const shortHash = (h: string | null): string => (h ? `${h.slice(0, 12)}…` : '—')

/** The typed confirmation: the organisation's short name, any case, spaces at the ends ignored. */
export const typedMatches = (typed: string, slug: string): boolean => typed.trim().length > 0 && typed.trim().toLowerCase() === slug.toLowerCase()

export function deletionImpact(s: OffboardingSummary, withoutExport: boolean): string {
  const o = s.current
  const days = o?.retentionDays ?? s.settings.retentionDays
  const when = days === 0 ? 'as soon as the server next looks' : `after ${days} day${days === 1 ? '' : 's'}`
  return `All data of ${s.tenantName} (people, workspaces, releases, runbooks, evidence files and exports) will be permanently deleted ${when}, and only then. `
    + `Until that time you can cancel the offboarding and nothing is lost. ${withoutExport ? 'You chose to continue without a checked export: after deletion there is no copy of your data. ' : ''}`
    + `Audit records are kept for ${o?.auditRetentionYears ?? s.settings.auditRetentionYears} years for compliance, and backups age out within ${o?.backupWindowDays ?? s.settings.backupWindowDays} days. A deletion certificate is issued when it is done. A legal hold, if one is placed, stops the deletion.`
}

export const cancelImpact = (o: OffboardingView): string => o.status === 'DeletionRequested'
  ? 'The recorded deletion request is withdrawn and nothing is deleted. You can start a new offboarding later.'
  : 'The offboarding is closed. Nothing is deleted and your exports stay available until their download window ends.'

export function refusalOf(body: { guard?: string; message?: string; items?: unknown } | null): { title: string; message: string; items: string[] } {
  const items = Array.isArray(body?.items) ? (body!.items as unknown[]).filter((x): x is string => typeof x === 'string') : []
  switch (body?.guard) {
    case 'OffboardingConfirmation': return { title: 'The name does not match', message: body.message ?? '', items }
    case 'OffboardingChecklist': return { title: 'The checklist is not finished', message: body.message ?? '', items }
    case 'OffboardingResidency': return { title: 'This installation does not serve your region', message: body.message ?? '', items }
    case 'OffboardingDisabled': return { title: OFF_OFF_TITLE, message: body.message ?? OFF_OFF_BODY, items }
    case 'NotOperator': return { title: 'Only the operator can do that', message: body.message ?? '', items }
    default: return { title: 'That was refused', message: body?.message ?? 'The server refused the request.', items }
  }
}

/** The certificate as a file the person keeps: exactly what the server issued, readable. */
export const certificateFile = (c: CertificateView): { name: string; text: string } => ({ name: `deletion-certificate-${c.tenantSlug}.json`, text: JSON.stringify(c, null, 2) })

/** A tenant id for the operator's hold calls: the server's id (letters, digits and hyphens); anything else is refused before a request is made. */
export const validTenantId = (id: string): boolean => /^[a-z0-9][a-z0-9-]{0,63}$/.test(id.trim())
