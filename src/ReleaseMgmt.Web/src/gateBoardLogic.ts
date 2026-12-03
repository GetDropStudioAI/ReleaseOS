/** One row of GET /api/v1/gates (REOS-213): a gate of a release, with the days it is overdue (0 when it is not, or is certified or waived). */
export interface GateBoardRow {
  gateId: string; gateName: string; gateClass: string; status: string; dueOn: string; overdueDays: number; owner: string | null
  trainId: string; trainTitle: string; releaseKey: string | null; trainStatus: string; order: number
}

/** "InProgress" is read as "In progress", the word the chip shows. */
export const gateWord = (s: string) => s.replace(/([a-z])([A-Z])/g, '$1 $2').replace(/^(\w)(.*)$/, (_, a: string, b: string) => a + b.toLowerCase())

export function gateBoardQuery(f: { status?: string; class?: string; overdue?: string }): string {
  const p = new URLSearchParams()
  if (f.status) p.set('status', f.status)
  if (f.class) p.set('class', f.class)
  if (f.overdue) p.set('overdue', f.overdue)
  const s = p.toString()
  return s ? `?${s}` : ''
}
