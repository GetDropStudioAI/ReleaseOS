import { useCallback, useEffect, useState } from 'react'
import { Download } from 'lucide-react'
import { ApiError, type Me } from '../api.ts'
import { announce } from '../announce.tsx'
import { errMsg } from '../format.ts'
import { useAction } from '../useAction.ts'
import { Button, DataTable, EmptyState, ErrorState, LoadingState, MetricCard, NoPermissionState, Notice, PageHeading, Panel, ProgressBar, StatusChip, Time, type Column } from '../ui'
import './observability.css'
import { getOperatorView, getSloReport, getTenantView } from './obsApi.ts'
import { alertWord, budgetText, pct, quotaTone, quotaWord, sloTone, sloWord, windowWords, type AlertRow, type OperatorView, type Quota, type Slo, type TenantSlo, type TenantView } from './obsLogic.ts'

/**
 * Observability (REOS-206), behind the Observability module (a page that is off is Page not found, and the API answers 404). RTE and Release Manager only. It shows the signed-in tenant's own
 * numbers: availability and latency against the service targets with the error budget left, integration quota used today, and the alerts raised for the tenant. Counts only, never customer content.
 * An administrator of the host's own tenant also sees every tenant (who is burning budget, who is noisy). A status is a dot and words; no checkbox, no switch; tokens only.
 */
const TRAIL = ['Management', 'Observability']
const WHO = 'Release Train Engineers and Release Managers'
const REFRESH_MS = 30_000

export function Observability({ me }: { me: Me }) {
  const admin = me.roles.includes('RTE') || me.roles.includes('ReleaseManager')
  const [view, setView] = useState<TenantView | null>(null)
  const [operator, setOperator] = useState<OperatorView | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [denied, setDenied] = useState(!admin)
  const { run, pending } = useAction()

  const load = useCallback(async () => {
    try {
      const v = await getTenantView()
      setView(v); setError(null)
      setOperator(v.isOperator ? await getOperatorView() : null)
    } catch (e) {
      if (e instanceof ApiError && e.status === 403) setDenied(true)
      else setError(errMsg(e, 'Could not load the observability numbers.'))
    }
  }, [])
  useEffect(() => { if (!admin) return; void load(); const t = window.setInterval(() => void load(), REFRESH_MS); return () => window.clearInterval(t) }, [admin, load])

  if (denied) return <div className="os-page"><PageHeading trail={TRAIL} title="Observability" /><NoPermissionState what="see observability" who={WHO} /></div>
  if (error) return <div className="os-page"><PageHeading trail={TRAIL} title="Observability" /><ErrorState what="The observability numbers" message={error} onRetry={() => void load()} /></div>
  if (!view) return <div className="os-page"><PageHeading trail={TRAIL} title="Observability" /><LoadingState what="the observability numbers" /></div>

  const { slo, targets } = view
  const download = (all: boolean) => run('Making the report…', async () => {
    try {
      const text = await getSloReport(all)
      const url = URL.createObjectURL(new Blob([text], { type: 'text/markdown' }))
      const a = document.createElement('a'); a.href = url; a.download = all ? 'slo-report-all-tenants.md' : 'slo-report.md'; a.click(); URL.revokeObjectURL(url)
      announce('SLO report downloaded.')
    } catch (e) { announce(errMsg(e, 'The SLO report could not be made.')) }
  })

  const openAlerts = view.alerts.filter(a => !a.resolved)
  const sloRows: Slo[] = [slo.availability, slo.latency]
  const sloCols: Column<Slo>[] = [
    { key: 'name', header: 'Objective', cell: s => s.name === 'Availability' ? 'Availability: requests that do not fail' : `Latency: requests answered within ${targets.latencyThresholdMs} ms` },
    { key: 'target', header: 'Target', cell: s => pct(s.target), align: 'end' },
    { key: 'actual', header: 'Actual', cell: s => s.status === 'NoData' ? 'No data' : pct(s.sli), align: 'end' },
    { key: 'budget', header: 'Error budget', cell: s => budgetText(s) },
    { key: 'burn', header: 'Burn rate', cell: s => s.status === 'NoData' ? '–' : `${s.burnRate.toFixed(1)}×`, align: 'end' },
    { key: 'status', header: 'Status', cell: s => <StatusChip tone={sloTone(s.status)}>{sloWord(s.status)}</StatusChip> },
  ]
  const quotaCols: Column<Quota>[] = [
    { key: 'i', header: 'Integration', cell: q => q.integration, mono: true },
    { key: 'u', header: 'Calls today (UTC day)', cell: q => `${q.used.toLocaleString('en')} of ${q.limit.toLocaleString('en')}`, align: 'end' },
    { key: 'p', header: 'Used', cell: q => <ProgressBar value={Math.min(1, q.fraction)} label={`${q.integration} quota used`} tone={quotaTone(q.status)} /> },
    { key: 's', header: 'Status', cell: q => <StatusChip tone={quotaTone(q.status)}>{quotaWord(q.status)}</StatusChip> },
  ]
  const alertCols: Column<AlertRow>[] = [
    { key: 'k', header: 'Kind', cell: a => alertWord(a.kind) },
    { key: 'm', header: 'What happened', cell: a => a.message },
    { key: 'c', header: 'Times', cell: a => a.occurrenceCount, align: 'end' },
    { key: 'l', header: 'Last seen', cell: a => <Time at={a.lastAt} /> },
    { key: 's', header: 'Status', cell: a => <StatusChip tone={a.resolved ? 'neutral' : 'danger'}>{a.resolved ? 'Resolved' : 'Open'}</StatusChip> },
  ]

  return (
    <div className="os-page">
      <PageHeading trail={TRAIL} title="Observability"
        description={<>Your tenant's service levels over {windowWords(slo.windowMinutes)}, counted since the app last started. Counts only: nothing here holds a release, a person or any text of yours. Generated <Time at={view.generatedAt} />.</>}
        actions={<Button variant="secondary" icon={Download} disabled={pending !== null} onClick={() => void download(false)}>Download SLO report</Button>} />
      <div className="ob-page">
        {openAlerts.length > 0
          ? <Notice tone="danger" title={`${openAlerts.length} open ${openAlerts.length === 1 ? 'alert' : 'alerts'} for your tenant`} live>{openAlerts[0].message}</Notice>
          : <Notice tone="success" title="No open alerts for your tenant">Alerts also appear in Sync health and the Inbox when they are raised.</Notice>}
        <div className="ob-metrics">
          <MetricCard label="Availability" value={slo.availability.status === 'NoData' ? '–' : pct(slo.availability.sli)} detail={`${sloWord(slo.availability.status)}, target ${pct(targets.availability)}`} tone={sloTone(slo.availability.status)} />
          <MetricCard label="Fast requests" value={slo.latency.status === 'NoData' ? '–' : pct(slo.latency.sli)} detail={`${sloWord(slo.latency.status)}, target ${pct(targets.latency)}`} tone={sloTone(slo.latency.status)} />
          <MetricCard label="Requests" value={slo.requests.toLocaleString('en')} detail={slo.p95Ms > 0 ? `95% answered within ${slo.p95Ms} ms` : 'None yet'} />
          <MetricCard label="Error budget left" value={slo.availability.status === 'NoData' ? '–' : pct(slo.availability.budgetRemaining, 0)} detail={budgetText(slo.availability)} tone={sloTone(slo.availability.status)} />
        </div>
        <Panel title="Service level objectives" subtitle="The targets are provisional until the owner decides them; each is a configuration key.">
          <DataTable caption="Service level objectives" columns={sloCols} rows={sloRows} rowKey={s => s.name} />
        </Panel>
        <Panel title="Integration quota" subtitle="Outbound calls today (UTC day) against the quota for each integration.">
          <DataTable caption="Integration quota used today" columns={quotaCols} rows={view.quota} rowKey={q => q.integration} empty="No integration calls yet today." />
        </Panel>
        <Panel title="Alerts for your tenant">
          <DataTable caption="Alerts raised for your tenant" columns={alertCols} rows={view.alerts} rowKey={a => a.id} empty={<EmptyState title="No alerts">Nothing has burned its budget or used up a quota.</EmptyState>} />
        </Panel>
        {operator && <OperatorPanel view={operator} onReport={() => void download(true)} busy={pending !== null} />}
      </div>
    </div>
  )
}

function OperatorPanel({ view, onReport, busy }: { view: OperatorView; onReport: () => void; busy: boolean }) {
  const cols: Column<TenantSlo>[] = [
    { key: 't', header: 'Tenant', cell: t => t.tenant, mono: true },
    { key: 'r', header: 'Requests', cell: t => t.requests.toLocaleString('en'), align: 'end' },
    { key: 'a', header: 'Availability', cell: t => t.availability.status === 'NoData' ? 'No data' : pct(t.availability.sli), align: 'end' },
    { key: 'as', header: 'Status', cell: t => <StatusChip tone={sloTone(t.availability.status)}>{sloWord(t.availability.status)}</StatusChip> },
    { key: 'l', header: 'Fast requests', cell: t => t.latency.status === 'NoData' ? 'No data' : pct(t.latency.sli), align: 'end' },
    { key: 'ls', header: 'Status', cell: t => <StatusChip tone={sloTone(t.latency.status)}>{sloWord(t.latency.status)}</StatusChip> },
  ]
  const noisy = view.findings.filter(f => f.rule === 'NoisyNeighbour')
  return (
    <Panel title="All tenants (operator)" subtitle="Only administrators of the host's own tenant see this panel."
      meta={<Button variant="secondary" icon={Download} disabled={busy} onClick={onReport}>Download report for all tenants</Button>}>
      {noisy.length > 0 && <Notice tone="warning" title={`${noisy.length} noisy ${noisy.length === 1 ? 'neighbour' : 'neighbours'}`}>{noisy.map(n => n.message).join(' ')}</Notice>}
      <DataTable caption="Every tenant's service levels" columns={cols} rows={view.tenants} rowKey={t => t.tenant} empty="No tenant has made a request yet." />
    </Panel>
  )
}
