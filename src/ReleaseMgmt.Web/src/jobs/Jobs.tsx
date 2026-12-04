import { useCallback, useEffect, useState } from 'react'
import { ApiError } from '../api.ts'
import { announce } from '../announce.tsx'
import { errMsg } from '../format.ts'
import { isConflict } from '../Conflict.tsx'
import { useAction } from '../useAction.ts'
import { Button, ConfirmDialog, DataTable, EmptyState, ErrorState, LoadingState, MetricCard, NoPermissionState, Notice, Panel, StatusChip, Time, TwoLine, type Column } from '../ui'
import { Field, Problem, SelectInput } from '../mgmt/forms.tsx'
import '../mgmt/mgmt.css'
import '../tokens/tokens.css'
import './jobs.css'
import { discardJob, getJobSummary, listJobs, requeueJob } from './jobsApi.ts'
import { STATUS_FILTERS, canDiscard, canRequeue, depthDetail, discardImpact, jobState, requeueImpact, typeLabel, type JobStatus, type JobSummary, type JobView } from './jobsLogic.ts'

/**
 * Background jobs (REOS-201), a tab of Integrations. RTE and Release Manager only (the API's Admin policy), for the signed-in person's own organisation. Shows the durable queue's depth (waiting, running, retrying, dead
 * letters), the jobs themselves, and lets a person requeue or discard a dead letter after a confirmation that says what will happen. A state is a word beside the dot; no checkbox or switch; times are UTC with your own beside them.
 * A job's payload is never shown: it is for the worker.
 */
const WHO = 'Release Train Engineers and Release Managers'
type Confirm = { kind: 'requeue'; row: JobView } | { kind: 'discard'; row: JobView } | null

export function Jobs() {
  const [summary, setSummary] = useState<JobSummary | null>(null)
  const [rows, setRows] = useState<JobView[] | null>(null)
  const [status, setStatus] = useState<'' | JobStatus>('')
  const [type, setType] = useState('')
  const [error, setError] = useState<string | null>(null)
  const [denied, setDenied] = useState(false)
  const [problem, setProblem] = useState<string | null>(null)
  const [confirm, setConfirm] = useState<Confirm>(null)
  const { run, pending } = useAction()
  const busy = pending !== null

  const load = useCallback(() => Promise.all([getJobSummary(), listJobs(status, type)]).then(([s, r]) => { setSummary(s); setRows(r); setError(null) })
    .catch(e => { if (e instanceof ApiError && e.status === 403) setDenied(true); else setError(errMsg(e, 'Could not load the background jobs.')) }), [status, type])
  useEffect(() => { void load() }, [load])
  useEffect(() => { const t = window.setInterval(() => { void load() }, 15_000); return () => window.clearInterval(t) }, [load])

  const act = (label: string, fn: () => Promise<unknown>, done: string) => run(label, async () => {
    setProblem(null)
    try { await fn(); announce(done); await load() } catch (e) { setProblem(isConflict(e) ? 'Someone else changed this job. It has been reloaded; look again and retry.' : errMsg(e)); if (isConflict(e)) await load() }
    setConfirm(null)
  })

  if (denied) return <NoPermissionState what="manage background jobs" who={WHO} />
  if (error) return <ErrorState what="The background jobs" message={error} onRetry={() => void load()} />
  if (!summary || !rows) return <LoadingState what="the background jobs" />

  const typeOptions = [{ value: '', label: 'All types' }, ...summary.types.map(t => ({ value: t.type, label: typeLabel(t.type) }))]
  const columns: Column<JobView>[] = [
    { key: 'type', header: 'Job', cell: j => <TwoLine primary={typeLabel(j.type)} secondary={<span className="mg-mono">{j.id.slice(-8)}</span>} /> },
    { key: 'state', header: 'State', cell: j => { const s = jobState(j); return <><StatusChip tone={s.tone}>{s.word}</StatusChip> <span className="os-muted">{s.detail}</span></> } },
    { key: 'run', header: 'Runs at', cell: j => j.status === 'Queued' || j.status === 'Retrying' ? <Time at={j.runAt} /> : j.finishedAt ? <Time at={j.finishedAt} /> : j.startedAt ? <Time at={j.startedAt} /> : <span className="os-muted">—</span> },
    { key: 'err', header: 'Last problem', cell: j => j.lastError ? <span className="jobs-error">{j.lastError}</span> : <span className="os-muted">None</span> },
    { key: 'act', header: 'Actions', cell: j => (
      <div className="mg-actions">
        {canRequeue(j) && <Button disabled={busy} onClick={() => setConfirm({ kind: 'requeue', row: j })}>Requeue</Button>}
        {canDiscard(j) && <Button disabled={busy} onClick={() => setConfirm({ kind: 'discard', row: j })}>Discard</Button>}
      </div>) },
  ]

  return (
    <div className="mg-stack">
      <Notice tone="info" title="Work that survives a restart">Mail sending and export rendering can run on a durable queue (set <span className="mg-mono">Jobs:Queue:Email</span> and <span className="mg-mono">Jobs:Queue:Exports</span>). A job whose worker stops is taken back and run again; a job that keeps failing is given up on and waits here for you.</Notice>
      {problem && <Problem message={problem} />}
      <div className="jobs-metrics">
        <MetricCard label="Waiting" value={summary.queued} detail={depthDetail(summary)} tone="neutral" />
        <MetricCard label="Running" value={summary.running} detail="Held by a worker right now" tone={summary.running > 0 ? 'info' : 'neutral'} />
        <MetricCard label="Retrying" value={summary.retrying} detail="Failed, will try again" tone={summary.retrying > 0 ? 'warning' : 'neutral'} />
        <MetricCard label="Dead letters" value={summary.deadLetter} detail={summary.deadLetter > 0 ? 'Waiting for you to requeue or discard' : 'None'} tone={summary.deadLetter > 0 ? 'danger' : 'success'} />
      </div>
      <Panel title="Jobs" subtitle={`${summary.doneLast24Hours} finished in the last 24 hours. Newest first, at most 100.`}>
        <div className="mg-stack">
          <div className="jobs-filters">
            <Field label="State"><SelectInput value={status} onChange={e => setStatus(e.target.value as '' | JobStatus)} options={STATUS_FILTERS} /></Field>
            <Field label="Type"><SelectInput value={type} onChange={e => setType(e.target.value)} options={typeOptions} /></Field>
            <Button disabled={busy} onClick={() => void load()}>Refresh</Button>
          </div>
          {rows.length === 0
            ? <EmptyState title="No jobs here">Nothing matches. When a service runs on the queue, its jobs appear here.</EmptyState>
            : <div className="mg-tablewrap"><DataTable caption="Background jobs" columns={columns} rows={rows} rowKey={j => j.id} empty="None." /></div>}
        </div>
      </Panel>
      <ConfirmDialog open={confirm?.kind === 'requeue'} title="Requeue this job?" confirmLabel="Requeue" pendingLabel="Requeueing…" pending={busy}
        onConfirm={() => confirm?.kind === 'requeue' && void act('Requeueing', () => requeueJob(confirm.row.id, confirm.row.version), 'The job is back in the queue.')} onCancel={() => setConfirm(null)}>{confirm?.kind === 'requeue' && requeueImpact(confirm.row)}</ConfirmDialog>
      <ConfirmDialog open={confirm?.kind === 'discard'} title="Discard this job?" confirmLabel="Discard job" pendingLabel="Discarding…" destructive pending={busy}
        onConfirm={() => confirm?.kind === 'discard' && void act('Discarding', () => discardJob(confirm.row.id, confirm.row.version), 'The job was discarded.')} onCancel={() => setConfirm(null)}>{confirm?.kind === 'discard' && discardImpact(confirm.row)}</ConfirmDialog>
    </div>
  )
}
