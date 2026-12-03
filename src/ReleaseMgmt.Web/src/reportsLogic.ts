// REOS-213: the pure parts of the Export menu (no imports, so the unit tests load it directly)

/** REOS-213: the reports a person can take away by hand (GET /api/v1/reports). A module's reports are absent while the module is off. */
export interface ReportInfo { key: string; title: string; module: string | null; formats: string[]; sections: { key: string; title: string }[] }
export type ReportFormat = 'csv' | 'pdf' | 'html'
export const FORMAT_LABEL: Record<ReportFormat, string> = { csv: 'CSV', pdf: 'PDF', html: 'HTML' }

/** The query string of a report: the active filters, blanks left out, in a stable order. */
export function reportQuery(q: Record<string, string | null | undefined> = {}, section?: string): string {
  const p = new URLSearchParams()
  for (const k of Object.keys(q).sort()) { const v = q[k]; if (v !== undefined && v !== null && v !== '') p.set(k, v) }
  if (section) p.set('section', section)
  const s = p.toString()
  return s ? `?${s}` : ''
}

export const reportUrl = (key: string, format: ReportFormat, q?: Record<string, string | null | undefined>, section?: string) =>
  `/api/v1/reports/${encodeURIComponent(key)}.${format}${reportQuery(q, section)}`

