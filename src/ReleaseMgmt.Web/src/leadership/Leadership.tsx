import { useEffect, useState } from 'react'
import { ErrorState, ExportMenu, FilterSelect, LoadingState, MetricCard, Notice, PageHeading, Panel, ReadOnlyNotice, StaleBanner, StatusChip, Time } from '../ui'
import type { LiveState } from '../live.ts'
import { getLeadership } from './leadershipApi.ts'
import {
  SCOPES, changeText, changeTone, decisionInstant, figureText, figureWhy, healthShape, healthTone, moreText, plural, utcDate,
  type Figure, type GateLine, type Leadership as Data, type LeadRelease, type MilestoneLine,
} from './leadershipLogic.ts'
import './leadership.css'

/**
 * Leadership (REOS-219): the weekly executive digest's figures, live, on one read-only page. The figures come from GET /leadership, which calls the digest's own builder, so this page and Monday's email
 * agree to the figure. Every role reads it (a role sees only the releases it may read); there is no create, edit, approve or decide control: the only buttons are Refresh and the Export menu (CSV, PDF, HTML).
 * Health is a word and a shape, never colour alone; a figure that cannot be worked out is a dash with its reason. Times are UTC with the person's own time beside them (D44).
 */
export function Leadership({ live, refreshKey }: { live: LiveState; refreshKey: number }) {
  const [scope, setScope] = useState('Workspace')
  const [data, setData] = useState<Data | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [tick, setTick] = useState(0)
  const [loadedAt, setLoadedAt] = useState<string | undefined>()
  useEffect(() => {
    let current = true
    getLeadership(scope).then(d => { if (current) { setData(d); setError(null); setLoadedAt(new Date(d.model.generatedAtUtc).toUTCString().slice(17, 22) + ' UTC') } })
      .catch((e: Error) => { if (current) setError(e.message) })
    return () => { current = false }
  }, [scope, refreshKey, tick])

  const actions = <>
    <FilterSelect label="Scope" value={scope} options={SCOPES} onChange={setScope} />
    <ExportMenu report="leadership" query={{ scope }} name="Leadership" />
  </>
  const heading = <PageHeading trail={['Workspace', 'Leadership']} title="Leadership" description="The weekly release digest, live: where releases stand, what is coming in the next 30 days and what needs a decision." actions={actions} />
  if (error && !data) return <div className="os-page ld-page">{heading}<ErrorState what="The Leadership page" message={error} onRetry={() => setTick(n => n + 1)} /></div>
  if (!data) return <div className="os-page ld-page">{heading}<LoadingState what="the Leadership page" /></div>

  const m = data.model, h = m.headline
  return (
    <div className="os-page ld-page">
      {heading}
      {live !== 'live' && <StaleBanner offline since={loadedAt} onRefresh={() => setTick(n => n + 1)} />}
      {error && <ErrorState what="The Leadership page" message={`${error} The figures below are from the last successful read.`} onRetry={() => setTick(n => n + 1)} />}
      <div className="ld-noprint"><ReadOnlyNotice>This page only shows figures. To act on a release, a gate or a decision, open it from Releases, Gate board or Approvals.</ReadOnlyNotice></div>
      {m.noDataReason && <Notice tone="info" title="Nothing to report">{m.noDataReason}</Notice>}
      <p className="ld-asof">Read at <Time at={m.generatedAtUtc} date /> · {m.workspaces.join(', ')} · the week is the seven days to this time</p>

      <div className="ld-metrics">
        <MetricCard label="Releases in flight" value={h.inFlight} detail={changeText(h.inFlight, h.previousInFlight)} />
        <MetricCard label="On track" value={h.onTrack} detail={changeText(h.onTrack, h.previousOnTrack)} tone={changeTone(h.onTrack, h.previousOnTrack, false)} />
        <MetricCard label="At risk" value={h.atRisk} detail={changeText(h.atRisk, h.previousAtRisk)} tone={changeTone(h.atRisk, h.previousAtRisk, true)} />
        <MetricCard label="Off track" value={h.offTrack} detail={changeText(h.offTrack, h.previousOffTrack)} tone={changeTone(h.offTrack, h.previousOffTrack, true)} />
      </div>

      <Panel title="Releases in the next 30 days" subtitle="Health comes from the release risk score: Low or Medium is On track, High is At risk, Critical is Off track."
        meta={<span className="ld-sub">{plural(m.releases.length + m.releasesNotShown, 'release')}</span>}>
        {m.releases.length === 0 ? <p className="os-muted">No release in flight is due in the next 30 days.</p>
          : <ul className="ld-list" aria-label="Releases in the next 30 days">{m.releases.map(r => <ReleaseItem key={`${r.workspace}|${r.key}|${r.name}`} r={r} />)}</ul>}
      </Panel>

      <div className="ld-grid">
        <Panel title="Gates" subtitle="Gates of releases in flight">
          <ul className="ld-list" aria-label="Gate counts">
            <Count label="Passed or waived this week" n={m.gates.passedThisWeek} />
            <Count label="Waivers granted this week" n={m.gates.waiversGranted} />
            <Count label="Due in the next 7 days" n={m.gates.dueNextWeekCount} />
            <Count label="Overdue" n={m.gates.overdueCount} />
          </ul>
          <GateGroup title="Overdue" lines={m.gates.overdue} total={m.gates.overdueCount} />
          <GateGroup title="Due in the next 7 days" lines={m.gates.dueNextWeek} total={m.gates.dueNextWeekCount} />
        </Panel>
        <Panel title="Milestones" subtitle="Milestones of releases in flight">
          <ul className="ld-list" aria-label="Milestone counts">
            <Count label="Hit this week" n={m.milestones.hitThisWeek} />
            <Count label="Slipped (past their date, not done)" n={m.milestones.slippedCount} />
            <Count label="Due in the next 7 days" n={m.milestones.dueNextWeekCount} />
          </ul>
          <MilestoneGroup title="Slipped" lines={m.milestones.slipped} total={m.milestones.slippedCount} />
          <MilestoneGroup title="Due in the next 7 days" lines={m.milestones.dueNextWeek} total={m.milestones.dueNextWeekCount} />
        </Panel>
      </div>

      <Panel title="Delivery health" subtitle="This week against the weekly average of the four weeks before it (analytics M10 and M23)">
        <table className="ld-table">
          <caption className="sr-only">Delivery health, this week and the four-week trend</caption>
          <thead><tr><th scope="col">Measure</th><th scope="col">This week</th><th scope="col">Four-week trend</th></tr></thead>
          <tbody>
            <Row label="Change failure rate" a={m.delivery.changeFailureThisWeek} b={m.delivery.changeFailureTrend} unit="%" />
            <Row label="Rollbacks" a={m.delivery.rollbacksThisWeek} b={m.delivery.rollbacksWeeklyAverage} />
            <Row label="Deployments" a={m.delivery.deploymentsThisWeek} b={m.delivery.deploymentsWeeklyAverage} />
          </tbody>
        </table>
        <p className="ld-why">{plural(m.delivery.releasesFinishedThisWeek, 'release')} finished this week; {plural(m.delivery.releasesFinishedTrend, 'release')} in the four weeks before.</p>
      </Panel>

      <Panel title="Decisions needed" meta={<StatusChip tone={m.decisions.length ? 'warning' : 'success'}>{m.decisions.length ? plural(m.decisions.length + m.decisionsNotShown, 'decision') : 'None waiting'}</StatusChip>}>
        {m.decisions.length === 0 ? <p className="os-muted">No approval is waiting for a decision.</p>
          : <ul className="ld-list" aria-label="Decisions needed">
            {m.decisions.map((d, i) => {
              const at = decisionInstant(d.dueAtUtc)
              return (
                <li className="ld-item" key={i}>
                  <p className="ld-name">{d.title}</p>
                  <p className="ld-sub">{d.release}{d.actionBy ? ` · ${d.actionBy}` : ''}</p>
                  <p className="ld-reason">{d.detail}</p>
                  <p className="ld-facts"><span>Due {at ? <Time at={at} date /> : d.dueAtUtc}</span></p>
                </li>
              )
            })}
            {moreText(m.decisions.length, m.decisions.length + m.decisionsNotShown) && <li className="ld-sub">{moreText(m.decisions.length, m.decisions.length + m.decisionsNotShown)}. Open Approvals to see them all.</li>}
          </ul>}
      </Panel>

      <Panel title="Data quality" subtitle="Where the figures come from and what could not be worked out">
        <ul className="ld-quality" aria-label="Data sources">{data.quality.sources.map(s => <li key={s}>{s}</li>)}</ul>
        {data.quality.gaps.length === 0 ? <p className="ld-why">Every figure above was worked out.</p>
          : <ul className="ld-list" aria-label="Figures that could not be worked out">{data.quality.gaps.map(g => <li className="ld-item" key={g.figure}><p className="ld-name">{g.figure}: <span className="ld-dash">—</span></p><p className="ld-why">{g.why}</p></li>)}</ul>}
      </Panel>
    </div>
  )
}

function ReleaseItem({ r }: { r: LeadRelease }) {
  return (
    <li className="ld-item">
      <div className="ld-item-head">
        <p className="ld-name">{r.name}</p>
        <span className={`ld-health ${healthTone(r.health)}`}><span aria-hidden="true">{healthShape(r.health)}</span> {r.health}</span>
      </div>
      <p className="ld-sub">{r.key}</p>
      <p className="ld-reason">{r.reason}</p>
      <p className="ld-facts"><span>Status: {r.status}</span><span>Target {utcDate(r.target)} (UTC date){r.overdue ? ', past its target date' : ''}</span><span>Owner: {r.owner}</span></p>
    </li>
  )
}

function Count({ label, n }: { label: string; n: number }) {
  return <li className="ld-item"><div className="ld-item-head"><p className="ld-reason">{label}</p><p className="ld-name num">{n}</p></div></li>
}

function GateGroup({ title, lines, total }: { title: string; lines: GateLine[]; total: number }) {
  if (lines.length === 0) return null
  return <><h3 className="ld-group">{title}</h3><ul className="ld-list" aria-label={title}>{lines.map((g, i) => <li className="ld-item" key={i}><p className="ld-name">{g.gate}</p><p className="ld-sub">{g.release}{g.dueOn ? ` · due ${utcDate(g.dueOn)} (UTC date)` : ''}</p></li>)}{moreText(lines.length, total) && <li className="ld-sub">{moreText(lines.length, total)}.</li>}</ul></>
}

function MilestoneGroup({ title, lines, total }: { title: string; lines: MilestoneLine[]; total: number }) {
  if (lines.length === 0) return null
  return <><h3 className="ld-group">{title}</h3><ul className="ld-list" aria-label={title}>{lines.map((x, i) => <li className="ld-item" key={i}><p className="ld-name">{x.milestone}</p><p className="ld-sub">{x.release} · due {utcDate(x.dueOn)} (UTC date){x.daysLate ? `, ${plural(x.daysLate, 'day')} late` : ''}</p></li>)}{moreText(lines.length, total) && <li className="ld-sub">{moreText(lines.length, total)}.</li>}</ul></>
}

function Row({ label, a, b, unit }: { label: string; a: Figure; b: Figure; unit?: string }) {
  const cell = (f: Figure) => f.value === null
    ? <><span className="ld-dash" aria-label="not available">—</span><p className="ld-why">{figureWhy(f)}</p></>
    : <span className="num">{figureText(f, unit)}</span>
  return <tr><th scope="row">{label}</th><td>{cell(a)}</td><td>{cell(b)}</td></tr>
}

