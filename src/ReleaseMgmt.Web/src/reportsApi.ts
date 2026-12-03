import { ApiError } from './api'
import { download } from './analyticsExport.ts'
import { currentWorkspace } from './workspace'
import { reportUrl, type ReportFormat, type ReportInfo } from './reportsLogic.ts'

export { FORMAT_LABEL, reportQuery, reportUrl, type ReportFormat, type ReportInfo } from './reportsLogic.ts'

const TTL_MS = 15_000
let cache: { at: number; workspace: string | null; promise: Promise<ReportInfo[]> } | null = null

/** The catalogue, shared by every menu on the page for a few seconds (and per workspace), so a screen with several menus asks once. */
export function getReportCatalog(force = false): Promise<ReportInfo[]> {
  const ws = currentWorkspace()
  if (!force && cache && cache.workspace === ws && Date.now() - cache.at < TTL_MS) return cache.promise
  const promise = fetch('/api/v1/reports').then(async r => {
    if (!r.ok) throw new ApiError(r.status, await r.json().catch(() => null))
    return (await r.json()) as ReportInfo[]
  })
  cache = { at: Date.now(), workspace: ws, promise }
  promise.catch(() => { if (cache?.promise === promise) cache = null })   // a failed answer is not kept
  return promise
}

export const resetReportCatalog = () => { cache = null }

export interface Exported { name: string; rows: number | null }

/** Fetches one report file and saves it. Throws an Error whose message is the server's reason (the readable licence problem of a PDF included). */
export async function exportReport(key: string, format: ReportFormat, q?: Record<string, string | null | undefined>, section?: string): Promise<Exported> {
  const r = await fetch(reportUrl(key, format, q, section))
  if (!r.ok) throw new ApiError(r.status, await r.json().catch(() => null))
  const cd = r.headers.get('Content-Disposition') ?? ''
  const name = /filename\*?=(?:UTF-8'')?"?([^";]+)"?/i.exec(cd)?.[1] ?? `${key}.${format}`
  const rows = r.headers.get('X-Export-Rows')
  download(decodeURIComponent(name), await r.blob())
  return { name: decodeURIComponent(name), rows: rows === null ? null : Number(rows) }
}
