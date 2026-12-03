import { useCallback, useEffect, useRef, useState } from 'react'
import type { MouseEvent, ReactNode } from 'react'
import { announce } from '../announce.tsx'
import { errMsg } from '../format.ts'
import { Button, DataTable, EmptyState, ErrorState, ExportMenu, FilterSelect, LoadingState, MetricCard, Notice, PageHeading, Panel, StatusChip, TabPanel, Tabs, Time, TwoLine, type Column } from '../ui'
import { Field, Problem, SelectInput, TextInput } from '../mgmt/forms.tsx'
import '../mgmt/mgmt.css'
import './dataquality.css'
import { getDataQuality, muteFinding, unmuteFinding, type DataQualityReport, type Finding, type Rule } from './dataQualityApi.ts'
import { MUTE_DAYS, SEVERITY_WORD, byRule, groupsOf, reasonProblem, severityTone } from './dataQualityLogic.ts'

const GROUP = 'dq-tabs'

/**
 * Data quality (REOS-218): what is missing or stale in the data leaders rely on, found by named rules whose thresholds are printed here. Each finding says what is wrong in plain words, links to the row,
 * and says who can fix it. Read-only except muting: an administrator can mute one finding with a written reason for a number of days; the mute is audited, the finding stays counted under Muted,
 * and it comes back when the mute ends. A check that cannot run says why instead of passing.
 */
export function DataQuality({ refreshKey, canMute, onOpenPath }: { refreshKey: number; canMute: boolean; onOpenPath: (path: string) => void }) {
  const [data, setData] = useState<DataQualityReport | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [tick, setTick] = useState(0)
  const [tab, setTab] = useState('findings')
  const [severity, setSeverity] = useState('')
  const [group, setGroup] = useState('')
  const [muting, setMuting] = useState<Finding | null>(null)

  useEffect(() => {
    let live = true
    getDataQuality().then(d => { if (live) { setData(d); setError(null) } }).catch(e => { if (live) setError(errMsg(e)) })
    return () => { live = false }
  }, [refreshKey, tick])
  const reload = useCallback(() => setTick(n => n + 1), [])

  const heading = (
    <PageHeading trail={['Management', 'Data quality']} title="Data quality"
      description="What is missing or stale in the data leaders rely on, and who can fix it. Nothing here changes your data; you can only mute a finding for a while."
      actions={<ExportMenu report="data-quality" name="data quality findings" />} />
  )
  if (error && !data) return <div className="os-page dq-page">{heading}<ErrorState what="Data quality" message={error} onRetry={reload} /></div>
  if (!data) return <div className="os-page dq-page">{heading}<LoadingState what="data quality" /></div>

  const groups = byRule(data.rules, data.findings, severity, group)
  const tabs = [
    { id: 'findings', label: 'Findings', count: data.findings.length },
    { id: 'muted', label: 'Muted', count: data.mutedCount },
    { id: 'rules', label: 'Rules', count: data.rules.length },
  ]
  const open = (path: string) => (e: MouseEvent<HTMLAnchorElement>) => {
    if (e.button !== 0 || e.metaKey || e.ctrlKey || e.shiftKey || e.altKey) return   // a new tab keeps the browser's own behaviour
    e.preventDefault(); onOpenPath(path)
  }
  const subjectCell = (f: Finding) => (
    <span className="dq-subject"><a className="os-link" href={f.path} onClick={open(f.path)}>{f.subject}</a><span>{f.detail}</span></span>
  )

  return (
    <div className="os-page dq-page">
      {heading}
      {error && <ErrorState what="Data quality" message={`${error} The figures below are from the last successful read.`} onRetry={reload} />}
      <div className="os-metrics">
        <MetricCard label="Needs action" value={data.needsAction} detail={data.needsAction > 0 ? 'Fix these first' : 'Nothing needs action'} tone={data.needsAction > 0 ? 'danger' : 'success'} />
        <MetricCard label="Worth a look" value={data.worthALook} detail={data.worthALook > 0 ? 'Not urgent, but figures may mislead' : 'Nothing to look at'} tone={data.worthALook > 0 ? 'warning' : 'success'} />
        <MetricCard label="Muted" value={data.mutedCount} detail={data.mutedCount > 0 ? 'Still counted; back when the mute ends' : 'No finding is muted'} tone="neutral" />
        <MetricCard label="Checks that could not run" value={data.notEvaluated.length} detail={data.notEvaluated.length > 0 ? 'Not a pass: see below' : 'Every check ran'} tone={data.notEvaluated.length > 0 ? 'warning' : 'success'} />
      </div>
      {data.muteProblem && <Notice tone="warning" title="Mutes cannot be read" live>No mute is applied until this is fixed, so muted findings are shown again and a new mute cannot be saved. {data.muteProblem}</Notice>}
      {data.notEvaluated.map(n => <Notice key={n.ruleKey} tone="warning" title={`Could not check: ${n.ruleName}`}>{n.reason}</Notice>)}

      <Tabs tabs={tabs} value={tab} onChange={setTab} label="Data quality views" group={GROUP} />

      <TabPanel id="findings" group={GROUP}>
        {tab === 'findings' && <>
          <div className="dp-filters" role="group" aria-label="Filter findings">
            <FilterSelect label="Severity" value={severity} onChange={setSeverity} options={[{ value: '', label: 'All severities' }, { value: 'NeedsAction', label: SEVERITY_WORD.NeedsAction }, { value: 'WorthALook', label: SEVERITY_WORD.WorthALook }]} />
            <FilterSelect label="Group" value={group} onChange={setGroup} options={[{ value: '', label: 'All groups' }, ...groupsOf(data.rules).map(g => ({ value: g, label: g }))]} />
          </div>
          {muting && canMute && <MuteForm finding={muting} onCancel={() => setMuting(null)} onDone={() => { setMuting(null); reload() }} />}
          {data.findings.length === 0
            ? <EmptyState title="No findings">Every check that ran came back clean{data.notEvaluated.length > 0 ? ', except those listed above that could not run' : ''}.</EmptyState>
            : groups.length === 0 ? <EmptyState title="No finding matches these filters">Clear a filter to see the rest.</EmptyState>
            : groups.map(g => (
              <Panel key={g.rule.key} title={g.rule.name} subtitle={<span>{g.rule.group}</span>}
                meta={<span className="dq-rule-meta"><StatusChip tone={severityTone(g.rule.severity)}>{SEVERITY_WORD[g.rule.severity]}</StatusChip><span>{g.findings.length} {g.findings.length === 1 ? 'row' : 'rows'}</span></span>}>
                <p className="dq-explain">{g.rule.explanation}</p>
                <p className="dq-threshold">Rule: {g.rule.threshold}. Who can fix it: {g.rule.whoCanFix}.</p>
                <DataTable caption={`Affected rows: ${g.rule.name}`} rows={g.findings} rowKey={f => f.key}
                  columns={findingColumns(subjectCell, canMute, f => { setMuting(f); announce(`Muting ${f.subject}. Enter a reason.`) })} />
              </Panel>
            ))}
        </>}
      </TabPanel>

      <TabPanel id="muted" group={GROUP}>
        {tab === 'muted' && (data.muted.length === 0
          ? <EmptyState title="No finding is muted">A muted finding is listed here with its reason and when the mute ends.</EmptyState>
          : <Panel title="Muted findings" subtitle="Counted, never hidden. Each comes back by itself when its mute ends.">
              <DataTable caption="Muted findings" rows={data.muted} rowKey={f => f.key} columns={mutedColumns(data.rules, canMute, reload)} footer={`${data.muted.length} muted`} />
            </Panel>)}
      </TabPanel>

      <TabPanel id="rules" group={GROUP}>
        {tab === 'rules' && <Panel title="Rules and thresholds" subtitle="Every rule, its threshold, how serious it is and who can fix it">
          <DataTable caption="Rules" rows={data.rules} rowKey={r => r.key} columns={ruleColumns} footer={`${data.rules.length} rules`} />
        </Panel>}
      </TabPanel>
      <p className="dq-muted-note">As of <Time at={data.asOf} date />.</p>
    </div>
  )
}

function findingColumns(subjectCell: (f: Finding) => ReactNode, canMute: boolean, onMute: (f: Finding) => void): Column<Finding>[] {
  const cols: Column<Finding>[] = [{ key: 'row', header: 'Affected row', cell: subjectCell }]
  if (canMute) cols.push({ key: 'act', header: <span className="sr-only">Actions</span>, align: 'end', cell: f => <Button variant="secondary" onClick={() => onMute(f)} aria-label={`Mute: ${f.subject}`}>Mute…</Button> })
  return cols
}

function mutedColumns(rules: Rule[], canMute: boolean, reload: () => void): Column<Finding>[] {
  const name = (f: Finding) => rules.find(r => r.key === f.ruleKey)?.name ?? f.ruleKey
  const cols: Column<Finding>[] = [
    { key: 'row', header: 'Finding', cell: f => <TwoLine primary={f.subject} secondary={name(f)} /> },
    { key: 'sev', header: 'Severity', cell: f => <StatusChip tone={severityTone(f.severity)}>{SEVERITY_WORD[f.severity]}</StatusChip> },
    { key: 'reason', header: 'Reason', cell: f => f.mute?.reason },
    { key: 'by', header: 'Muted by', cell: f => f.mute ? <TwoLine primary={f.mute.mutedBy} secondary={<Time at={f.mute.mutedAt} date />} /> : null },
    { key: 'ends', header: 'Ends (UTC)', cell: f => f.mute ? <Time at={f.mute.expiresAt} date /> : null },
  ]
  if (canMute) cols.push({ key: 'act', header: <span className="sr-only">Actions</span>, align: 'end', cell: f => <EndMute finding={f} onDone={reload} /> })
  return cols
}

const ruleColumns: Column<Rule>[] = [
  { key: 'rule', header: 'Rule', cell: r => <TwoLine primary={r.name} secondary={r.group} /> },
  { key: 'sev', header: 'Severity', cell: r => <StatusChip tone={severityTone(r.severity)}>{SEVERITY_WORD[r.severity]}</StatusChip> },
  { key: 'threshold', header: 'Threshold', cell: r => r.threshold },
  { key: 'what', header: 'What it means', cell: r => r.explanation },
  { key: 'who', header: 'Who can fix it', cell: r => r.whoCanFix },
]

function EndMute({ finding, onDone }: { finding: Finding; onDone: () => void }) {
  const [busy, setBusy] = useState(false)
  const [err, setErr] = useState<string | null>(null)
  const end = async () => {
    setBusy(true); setErr(null)
    try { await unmuteFinding(finding.key); announce(`Mute ended: ${finding.subject}. The finding is back on the list.`); onDone() } catch (e) { setErr(errMsg(e)) } finally { setBusy(false) }
  }
  return <span className="dq-actions"><Button variant="secondary" disabled={busy} onClick={() => void end()} aria-label={`End mute: ${finding.subject}`}>End mute</Button><Problem message={err} /></span>
}

function MuteForm({ finding, onCancel, onDone }: { finding: Finding; onCancel: () => void; onDone: () => void }) {
  const [reason, setReason] = useState('')
  const [days, setDays] = useState('14')
  const [busy, setBusy] = useState(false)
  const [err, setErr] = useState<string | null>(null)
  const [touched, setTouched] = useState(false)
  const ref = useRef<HTMLInputElement>(null)
  useEffect(() => { ref.current?.focus() }, [finding.key])
  const problem = reasonProblem(reason)
  const submit = async () => {
    setTouched(true)
    if (problem) { ref.current?.focus(); return }
    setBusy(true); setErr(null)
    try { await muteFinding(finding.key, reason.trim(), Number(days)); announce(`Muted for ${days} days: ${finding.subject}. It stays counted under Muted.`); onDone() } catch (e) { setErr(errMsg(e)) } finally { setBusy(false) }
  }
  return (
    <Panel title={`Mute: ${finding.subject}`} subtitle="The finding leaves the list for this long, stays counted under Muted, is audited, and comes back by itself.">
      <form className="dq-form" onSubmit={e => { e.preventDefault(); void submit() }} onKeyDown={e => { if (e.key === 'Escape') onCancel() }}>
        <div className="dq-form-row">
          <Field label="Reason" hint="Say what was decided, so the next person knows (10 to 500 characters).">
            <TextInput ref={ref} value={reason} maxLength={500} onChange={e => setReason(e.target.value)} aria-invalid={touched && problem ? true : undefined} />
          </Field>
          <Field label="Mute for">
            <SelectInput value={days} onChange={e => setDays(e.target.value)} options={MUTE_DAYS} />
          </Field>
        </div>
        <Problem message={touched ? problem : null} />
        <Problem message={err} />
        <div className="dq-actions">
          <Button variant="primary" type="submit" disabled={busy}>{busy ? 'Muting…' : 'Mute finding'}</Button>
          <Button variant="secondary" onClick={onCancel} disabled={busy}>Cancel</Button>
        </div>
      </form>
    </Panel>
  )
}
