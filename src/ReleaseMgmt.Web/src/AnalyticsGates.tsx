import { lazy, Suspense, useCallback, useEffect, useRef, useState, type ReactNode } from 'react'
import { get } from './api'
import { normalize, type Metric, type MetricResponse, type Rec } from './analyticsFindings.ts'
import { execQuery, type WorkspaceChoice } from './analyticsExecutive.ts'
import { DEFINITIONS, DIMENSION_WORD, GATE_METRICS, MIN_GATES, findingCycle, findingOverdue, gateHeadlines, type GateMetricId } from './gateAnalyticsLogic.ts'
import { gateWord } from './gateBoardLogic'
import { ErrorState, LoadingState, MetricCard, Panel, ScrollRegion, StatusChip, Time, TwoLine } from './ui'
import { chipTone } from './ui/tone.ts'

// The same lazy chart module as the other Analytics views: ECharts is fetched when the first chart is about to draw.
const AnalyticsChart = lazy(() => import('./AnalyticsChart'))

/**
 * The Gates tab of Analytics (REOS-215): how gates actually behave across releases. Eight metrics, each from GET /api/v1/analytics/M29..M36 for the chosen period and workspaces, each with its
 * definition and the list it ties out to printed under its title, and its table (the text equivalent of the two charts). A figure built from fewer than 3 gates is a dash with the reason in words,
 * never 0. Every gate named in a list opens that gate on its release. Exports are the page's Export menu: a CSV per metric, one PDF, one HTML file, and the all-metrics workbook.
 */
interface Entry { metric?: Metric; error?: string }
type Loaded = Record<GateMetricId, Entry>

const TONE: Record<'neutral' | 'success' | 'warning' | 'danger', 'neutral' | 'success' | 'warning' | 'danger'> = { neutral: 'neutral', success: 'success', warning: 'warning', danger: 'danger' }
const str = (v: unknown) => (v == null ? '' : String(v))
const n = (v: unknown): number | null => (typeof v === 'number' && Number.isFinite(v) ? v : null)

/** A figure that has no value: a dash, with the reason said in words next to it (and "none" for a screen reader). */
function Dash({ why }: { why: string }) {
  return <><span aria-hidden="true">—</span><span className="sr-only">no figure: </span><span className="os-muted an-why"> {why}</span></>
}
const fewer = (count: number | null) => `fewer than ${MIN_GATES} gates${count ? ` (${count})` : ''}`

interface Table { headers: string[]; numeric: boolean[]; rows: ReactNode[][]; keys: string[] }

export default function AnalyticsGates({ choice, from, to, type, onWindow, onOpenGate }: {
  choice: WorkspaceChoice; from: string; to: string; type: string
  onWindow: (w: { from: string; to: string; asOf: string }) => void
  onOpenGate?: (trainId: string, gateId: string) => void
}) {
  const [data, setData] = useState<Loaded | null>(null)
  const [busy, setBusy] = useState(false)
  const seq = useRef(0)

  const load = useCallback(async () => {
    const my = ++seq.current
    setBusy(true)
    const q = execQuery({ from, to, choice, type })
    const res = await Promise.allSettled(GATE_METRICS.map(id => get<MetricResponse>(`/api/v1/analytics/${id}${q}`)))
    if (my !== seq.current) return
    const out = {} as Loaded
    res.forEach((r, i) => { out[GATE_METRICS[i]] = r.status === 'fulfilled' ? { metric: normalize(r.value) } : { error: r.reason instanceof Error ? r.reason.message : String(r.reason) } })
    setData(out); setBusy(false)
    const any = Object.values(out).find(e => e.metric)?.metric
    if (any) onWindow({ from: any.from, to: any.to, asOf: any.asOf })
  }, [from, to, choice, type, onWindow])
  // eslint-disable-next-line react-hooks/exhaustive-deps
  useEffect(() => { void load() }, [choice, from, to, type])

  if (!data) return <LoadingState what="the gate analytics" />
  const recs = (id: GateMetricId) => data[id]?.metric?.recs
  const failed = Object.values(data).filter(e => e.error).length
  const everything = failed === GATE_METRICS.length
  const cards = gateHeadlines({ M29: recs('M29'), M30: recs('M30'), M31: recs('M31'), M35: recs('M35'), M36: recs('M36') })

  const gateLink = (r: Rec) => {
    const trainId = str(r.TrainId), gateId = str(r.GateId)
    return <a href={`/trains/${encodeURIComponent(trainId)}/gates/${encodeURIComponent(gateId)}`} aria-label={`Open ${str(r.GateName)}, release ${str(r.Title)}`}
      onClick={e => { if (onOpenGate) { e.preventDefault(); onOpenGate(trainId, gateId) } }}>{str(r.GateName)}</a>
  }
  const release = (r: Rec) => <TwoLine primary={str(r.Title)} secondary={str(r.ReleaseKey) || undefined} />
  const gateCell = (r: Rec) => <TwoLine primary={gateLink(r)} secondary={str(r.GateClass)} />
  const status = (r: Rec) => <StatusChip tone={chipTone(gateWord(str(r.Status)))}>{gateWord(str(r.Status))}</StatusChip>
  const hours = (v: unknown, count: number | null) => (n(v) === null ? <Dash why={fewer(count)} /> : <>{n(v)}</>)

  const tables: Record<GateMetricId, (m: Metric) => Table> = {
    M29: m => ({ keys: m.recs.map(r => `${str(r.dimension)}|${str(r.value)}`), headers: ['By', 'Value', 'Gates', 'Median (hours)', 'p90 (hours)'], numeric: [false, false, true, true, true],
      rows: m.recs.map(r => [DIMENSION_WORD[str(r.dimension)] ?? str(r.dimension), str(r.value), n(r.samples), hours(r.median_h, n(r.samples)), hours(r.p90_h, n(r.samples))]) }),
    M30: m => ({ keys: m.recs.map(r => str(r.GateName)), headers: ['Gate', 'Certified', 'First time', 'Not first time', 'First-pass rate'], numeric: [false, true, true, true, true],
      rows: m.recs.map(r => [str(r.GateName), n(r.certified), n(r.first_pass), n(r.not_first_pass), n(r.first_pass_pct) === null ? <Dash why={fewer(n(r.certified))} /> : `${n(r.first_pass_pct)}%`]) }),
    M31: m => ({ keys: m.recs.map(r => str(r.GateName)), headers: ['Gate', 'Gates decided', 'Waivers granted', 'Waiver rate'], numeric: [false, true, true, true],
      rows: m.recs.map(r => [str(r.GateName), n(r.decided), n(r.waivers_granted), n(r.waiver_pct) === null ? <Dash why={fewer(n(r.decided))} /> : `${n(r.waiver_pct)}%`]) }),
    M32: m => ({ keys: m.recs.map(r => str(r.reason)), headers: ['Reason as written', 'Waivers', 'Gates'], numeric: [false, true, true], rows: m.recs.map(r => [str(r.reason), n(r.waivers), n(r.gates)]) }),
    M33: m => ({ keys: m.recs.map(r => str(r.GateId)), headers: ['Release', 'Gate', 'Requested', 'Waiting (days)'], numeric: [false, false, false, true],
      rows: m.recs.map(r => [release(r), gateCell(r), <Time key="t" at={str(r.requested_at)} date />, n(r.age_days)]) }),
    M34: m => ({ keys: m.recs.map(r => str(r.GateId)), headers: ['Release', 'Gate', 'Owner', 'Status', 'Due (UTC day)', 'Days overdue', 'Business days overdue', 'Bucket'], numeric: [false, false, false, false, false, true, true, false],
      rows: m.recs.map(r => [release(r), gateCell(r), str(r.Owner) || <span className="os-muted">None</span>, status(r), str(r.due_on), n(r.days_overdue), n(r.business_days) ?? <Dash why="not counted" />, str(r.bucket) || '—']) }),
    M35: m => ({ keys: m.recs.map(r => str(r.bucket)), headers: ['Business days overdue', 'Gates', 'Oldest (business days)'], numeric: [false, true, true],
      rows: m.recs.map(r => [`${str(r.bucket)} days`, n(r.gates), n(r.oldest_business_days) === null ? <Dash why="none in this bucket" /> : n(r.oldest_business_days)]) }),
    M36: m => ({ keys: m.recs.map(r => str(r.GateId)), headers: ['Release', 'Gate', 'Owner', 'Status', 'Due (UTC day)', 'In (days)', 'Horizon'], numeric: [false, false, false, false, false, true, false],
      rows: m.recs.map(r => [release(r), gateCell(r), str(r.Owner) || <span className="os-muted">None</span>, status(r), str(r.due_on), n(r.days_until), str(r.horizon)]) }),
  }
  const EMPTY: Partial<Record<GateMetricId, string>> = {
    M33: 'No waiver is waiting for a decision.', M34: 'No gate is overdue.', M36: 'No open gate is due in the next 14 days.',
  }

  const panel = (id: GateMetricId, chart?: ReactNode) => {
    const entry = data[id]; const m = entry.metric; const d = DEFINITIONS[id]
    return <div className="an-card" data-testid="exec-panel" data-metric={id} key={id}>
      <Panel title={d.title} subtitle={`${d.sub} · ${id}`}>
        {entry.error && <ErrorState what={d.title} message={entry.error} />}
        <p className="an-note" data-testid="gate-definition"><strong>Definition.</strong> {d.definition} <strong>Ties out to:</strong> {d.tiesTo}</p>
        {m && m.recs.length === 0 && <p className="an-note" data-testid="chart-empty">{EMPTY[id] ?? 'No data in this window'}</p>}
        {m && m.recs.length > 0 && <>
          {chart}
          <GateTable label={d.title} table={tables[id](m)} />
        </>}
      </Panel>
    </div>
  }

  const cycleChart = recs('M29') && recs('M29')!.some(r => r.dimension === 'gate' && n(r.median_h) !== null)
    ? <ChartBox id="GATE_CYCLE" recs={recs('M29')!} finding={findingCycle(recs('M29')!)} height={Math.max(160, 44 + 34 * recs('M29')!.filter(r => r.dimension === 'gate' && n(r.median_h) !== null).length)} /> : null
  const overdueChart = recs('M35') && recs('M35')!.some(r => (n(r.gates) ?? 0) > 0)
    ? <ChartBox id="GATE_OVERDUE" recs={recs('M35')!} finding={findingOverdue(recs('M35')!)} height={200} /> : null

  return <>
    {everything && <ErrorState what="Gate analytics" message={Object.values(data)[0].error ?? 'The gate analytics could not be loaded'} onRetry={busy ? undefined : () => void load()} />}
    {!everything && failed > 0 && <ErrorState what={`${failed} ${failed === 1 ? 'panel' : 'panels'}`} message={`${failed === 1 ? 'It' : 'They'} did not load; the others are current.`} onRetry={busy ? undefined : () => void load()} />}
    <section className="os-metrics an-metrics" aria-label="Headline figures">
      {cards.map(k => <div key={k.key} data-testid="kpi" data-kpi={k.key}><MetricCard label={k.label} value={k.value} tone={TONE[k.tone]} detail={k.detail} /></div>)}
    </section>
    <section className="an-exec" aria-label="Gate panels">
      {panel('M29', cycleChart)}
      {panel('M30')}
      {panel('M31')}
      {panel('M32')}
      {panel('M33')}
      {panel('M34', overdueChart)}
      {panel('M35')}
      {panel('M36')}
    </section>
  </>
}

function ChartBox({ id, recs, finding, height }: { id: string; recs: Rec[]; finding: string; height: number }) {
  const svgRef = useRef<(() => string) | null>(null)
  return <div data-testid="chart" data-metric={id}>
    <p className="an-finding" data-testid="chart-title">{finding}</p>
    <Suspense fallback={<div className="an-canvas" style={{ height }}><LoadingState what="the chart" /></div>}>
      <AnalyticsChart id={id} recs={recs} finding={finding} height={height} svgRef={svgRef} />
    </Suspense>
  </div>
}

function GateTable({ label, table }: { label: string; table: Table }) {
  return <ScrollRegion label={label}>
    <table className="os-table" data-testid="exec-table" aria-label={`${label}: data`}>
      <thead><tr>{table.headers.map((h, i) => <th key={h + i} scope="col" className={table.numeric[i] ? 'end' : undefined}>{h}</th>)}</tr></thead>
      <tbody>{table.rows.map((r, ri) => <tr key={table.keys[ri] ?? ri}>{r.map((c, ci) => <td key={ci} className={table.numeric[ci] ? 'end mono' : undefined}>{c}</td>)}</tr>)}</tbody>
    </table>
  </ScrollRegion>
}
