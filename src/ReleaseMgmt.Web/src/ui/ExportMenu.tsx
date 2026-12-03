import { useCallback, useEffect, useId, useRef, useState } from 'react'
import { ChevronDown, Download } from 'lucide-react'
import { announce } from '../announce'
import { exportReport, FORMAT_LABEL, getReportCatalog, type ReportFormat, type ReportInfo } from '../reportsApi'
import { Button } from './controls'
import { Notice } from './status'

/** An export that existed before the shared menu (the portfolio PDF, the audit CSV, the CAB minutes PDF, the grid files): it moves under the menu and does what it did. */
export interface ExtraExport { id: string; label: string; run: () => Promise<void> }

interface Props {
  /** The report key of GET /api/v1/reports (portfolio, gates, approvals, analytics-ops, ...). Omit for a menu that has only <c>extras</c>. */
  report?: string
  /** The active filters of the screen, sent with every export: the file holds the rows the screen shows. */
  query?: Record<string, string | null | undefined>
  /** What the report is called in the button's accessible name and in the announcements. Defaults to the catalogue title. */
  name?: string
  extras?: ExtraExport[]
  /** Called with the file name after an export (tests and callers that want to know). */
  onExported?: (name: string) => void
}

type Item = { id: string; label: string; run: () => Promise<{ name: string; rows: number | null } | void>; separatorBefore?: boolean }

/**
 * REOS-213: the one Export menu (CSV, PDF, HTML) every report screen uses (D41: an outlined button that opens a menu, no toggles and no checkboxes). It is not rendered while the report is
 * not in the catalogue (a module that is off), and nothing is shown for a report the person may not read. A report with several tables lists a CSV per table; PDF and HTML hold them all.
 * A failure is said in words below the button (a PDF without a QuestPDF licence shows the server's readable message), never swallowed. Keys: Enter or Down opens, Up and Down move,
 * Home and End jump, Escape closes and returns focus to the button.
 */
export function ExportMenu({ report, query, name, extras = [], onExported }: Props) {
  const [info, setInfo] = useState<ReportInfo | null | 'unknown' | 'absent'>(report ? null : 'unknown')   // null = asking; 'unknown' = no catalogue entry needed or none readable
  const [open, setOpen] = useState(false)
  const [busy, setBusy] = useState<string | null>(null)
  const [error, setError] = useState<{ title: string; message: string } | null>(null)
  const button = useRef<HTMLButtonElement>(null)
  const box = useRef<HTMLSpanElement>(null)
  const menuId = useId()

  useEffect(() => {
    if (!report) return
    let live = true
    getReportCatalog().then(list => { if (live) setInfo(list.find(r => r.key === report) ?? 'absent') })
      .catch(() => { if (live) setInfo('unknown') })   // the catalogue could not be read: the menu stays, and the endpoint itself refuses what it must
    return () => { live = false }
  }, [report])

  const close = useCallback((refocus: boolean) => { setOpen(false); if (refocus) button.current?.focus() }, [])
  useEffect(() => {
    if (!open) return
    const onDown = (e: PointerEvent) => { if (!box.current?.contains(e.target as Node)) setOpen(false) }
    window.addEventListener('pointerdown', onDown)
    return () => window.removeEventListener('pointerdown', onDown)
  }, [open])
  useEffect(() => { if (open) box.current?.querySelector<HTMLElement>('[role="menuitem"]')?.focus() }, [open])

  if (info === null || info === 'absent') return null   // not known yet, or not in the catalogue (a module that is off): no menu, nothing flashes in and out
  const known = info !== 'unknown' ? info : null
  const title = name ?? known?.title ?? 'report'

  const items: Item[] = []
  if (report) {
    const one = (fmt: ReportFormat, section?: string, label = FORMAT_LABEL[fmt]): Item => ({
      id: `${fmt}${section ? ':' + section : ''}`, label,
      run: () => exportReport(report, fmt, query, section),
    })
    const sections = known?.sections ?? []
    if (sections.length > 1) for (const s of sections) items.push(one('csv', s.key, `CSV: ${s.title}`))
    else items.push(one('csv'))
    items.push(one('pdf', undefined, 'PDF'), one('html', undefined, 'HTML (standalone page)'))
  }
  extras.forEach((x, i) => items.push({ id: `x:${x.id}`, label: x.label, run: async () => { await x.run() }, separatorBefore: i === 0 && items.length > 0 }))
  if (items.length === 0) return null

  const choose = async (item: Item) => {
    close(true); setError(null); setBusy(item.label)
    try {
      const done = await item.run()
      const file = done && 'name' in done ? done.name : item.label
      announce(done && 'rows' in done && done.rows !== null ? `Exported ${title}: ${file}, ${done.rows} ${done.rows === 1 ? 'row' : 'rows'}.` : `Exported ${title}: ${file}.`)
      if (done && 'name' in done) onExported?.(done.name)
    } catch (e) {
      setError({ title: `${item.label.split(':')[0]} export failed`, message: (e as Error).message })
    } finally { setBusy(null) }
  }

  const onKey = (e: React.KeyboardEvent) => {
    const els = [...(box.current?.querySelectorAll<HTMLElement>('[role="menuitem"]') ?? [])]
    const at = els.indexOf(document.activeElement as HTMLElement)
    const go = (i: number) => { e.preventDefault(); els[(i + els.length) % els.length]?.focus() }
    if (e.key === 'Escape') { e.preventDefault(); e.stopPropagation(); close(true) }
    else if (e.key === 'ArrowDown') go(at + 1)
    else if (e.key === 'ArrowUp') go(at - 1)
    else if (e.key === 'Home') go(0)
    else if (e.key === 'End') go(els.length - 1)
    else if (e.key === 'Tab') setOpen(false)
  }

  return (
    <span className="os-export" ref={box} data-testid="export-menu" data-report={report}>
      <Button ref={button} icon={Download} aria-haspopup="menu" aria-expanded={open} aria-controls={open ? menuId : undefined} disabled={busy !== null}
        aria-label={`Export ${title}`} onClick={() => setOpen(o => !o)}
        onKeyDown={e => { if (e.key === 'ArrowDown' && !open) { e.preventDefault(); setOpen(true) } }}>
        {busy ? 'Exporting…' : <>Export <ChevronDown aria-hidden="true" size={14} strokeWidth={1.6} /></>}
      </Button>
      {open && (
        <div className="os-export-menu" id={menuId} role="menu" aria-label={`Export ${title}`} onKeyDown={onKey}>
          {items.map((i, n) => (
            <span key={i.id} role="none">
              {i.separatorBefore && <hr className="os-export-sep" />}
              <button type="button" role="menuitem" className="os-export-item" data-export={i.id} tabIndex={n === 0 ? 0 : -1} onClick={() => void choose(i)}>{i.label}</button>
            </span>
          ))}
        </div>
      )}
      {error && <div className="os-export-error" role="alert"><Notice tone="danger" title={error.title}>{error.message}</Notice></div>}
    </span>
  )
}
