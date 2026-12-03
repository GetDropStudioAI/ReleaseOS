import { useCallback, useEffect, useMemo, useState } from 'react'
import { get } from './api'
import { errMsg } from './format'
import { gateWord, type GateBoardRow, gateBoardQuery } from './gateBoardLogic'
import { DataTable, EmptyState, ErrorState, ExportMenu, FilterSelect, LoadingState, MetricCard, PageHeading, StatusChip, TwoLine, type Column } from './ui'
import { chipTone } from './ui/tone.ts'

/**
 * The Gate board (REOS-213): one row per gate across the workspace's releases, with its status, owner, due day and the days it is overdue. Read-only: opening a row goes to the gate on its
 * release, where it is decided. The filters (status, class, overdue only) go to GET /api/v1/gates, and the Export menu carries the same filters to the report, so the file holds the rows shown here.
 * Status is a chip with its word, and an overdue gate says "N days" in text.
 */
const STATUSES = ['Pending', 'InProgress', 'Certified', 'Failed', 'Waived']
const ALL = ''

export function GateBoard({ refreshKey, onOpen }: { refreshKey: number; onOpen: (trainId: string, gateId: string) => void }) {
  const [rows, setRows] = useState<GateBoardRow[] | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [status, setStatus] = useState(ALL)
  const [gateClass, setGateClass] = useState(ALL)
  const [overdue, setOverdue] = useState(ALL)

  const filter = useMemo(() => ({ status: status || undefined, class: gateClass || undefined, overdue: overdue === 'only' ? 'true' : undefined }), [status, gateClass, overdue])
  const load = useCallback(() => {
    get<GateBoardRow[]>(`/api/v1/gates${gateBoardQuery(filter)}`).then(r => { setRows(r); setError(null) }).catch(e => setError(errMsg(e)))
  }, [filter])
  useEffect(load, [load, refreshKey])

  const late = (rows ?? []).filter(r => r.overdueDays > 0)
  const columns: Column<GateBoardRow>[] = [
    { key: 'release', header: 'Release', cell: r => <TwoLine primary={r.trainTitle} secondary={r.releaseKey ?? undefined} /> },
    { key: 'gate', header: 'Gate', cell: r => <TwoLine primary={r.gateName} secondary={r.gateClass} /> },
    { key: 'status', header: 'Status', cell: r => <StatusChip tone={chipTone(gateWord(r.status))}>{gateWord(r.status)}</StatusChip> },
    { key: 'owner', header: 'Owner', cell: r => r.owner ?? <span className="os-muted">None</span> },
    { key: 'due', header: 'Due (UTC day)', cell: r => r.dueOn, mono: true },
    { key: 'overdue', header: 'Overdue', cell: r => r.overdueDays > 0 ? <span className="mono">{r.overdueDays} {r.overdueDays === 1 ? 'day' : 'days'} overdue</span> : <span className="os-muted">On time</span> },
  ]
  const filtered = status !== ALL || gateClass !== ALL || overdue !== ALL
  return (
    <div className="os-page">
      <PageHeading trail={['Workspace', 'Gate board']} title="Gate board" description="Every gate of every release, with its status, owner and due day. Overdue gates are counted in days."
        actions={<ExportMenu report="gates" name="the gate board" query={filter} />} />
      {error && <ErrorState what="The gate board" message={error} onRetry={load} />}
      {!rows && !error && <LoadingState what="the gate board" />}
      {rows && <>
        <div className="ap-metrics">
          <MetricCard label="Gates listed" value={rows.length} detail={filtered ? 'With the filters below' : 'Across all releases'} tone="neutral" />
          <MetricCard label="Overdue" value={late.length} detail={late.length > 0 ? `${late.reduce((a, r) => a + r.overdueDays, 0)} overdue days in total` : 'None overdue'} tone={late.length > 0 ? 'danger' : 'success'} />
        </div>
        <div className="dp-filters" role="group" aria-label="Filter gates">
          <FilterSelect label="Status" value={status} onChange={setStatus} options={[{ value: ALL, label: 'All statuses' }, ...STATUSES.map(s => ({ value: s, label: gateWord(s) }))]} />
          <FilterSelect label="Class" value={gateClass} onChange={setGateClass} options={[{ value: ALL, label: 'All classes' }, { value: 'Standard', label: 'Standard' }, { value: 'Compliance', label: 'Compliance' }]} />
          <FilterSelect label="Overdue" value={overdue} onChange={setOverdue} options={[{ value: ALL, label: 'Overdue or not' }, { value: 'only', label: 'Overdue only' }]} />
        </div>
        {rows.length === 0 && !filtered
          ? <EmptyState title="No gates yet">Gates appear here when a release has them.</EmptyState>
          : <DataTable columns={columns} rows={rows} rowKey={r => r.gateId} caption="Gates across releases" onSelect={r => onOpen(r.trainId, r.gateId)}
              empty="No gate matches these filters." footer={`${rows.length} ${rows.length === 1 ? 'gate' : 'gates'}`} />}
      </>}
    </div>
  )
}
