import { useEffect, useState } from 'react'
import { errMsg } from '../format.ts'
import { Button, EmptyState, ErrorState, Panel, StatusChip } from '../ui'
import './dataquality.css'
import { getDataQualitySummary, type DataQualitySummary } from './dataQualityApi.ts'

/**
 * The Overview's Data quality panel (REOS-218): the counts of findings, so a reader knows how far to trust the figures above, and a way into the full screen. Read-only; every number is a word
 * inside a chip (a dot and the word), never colour alone.
 */
export function DataQualityPanel({ refreshKey, onOpen }: { refreshKey: number; onOpen: () => void }) {
  const [s, setS] = useState<DataQualitySummary | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [tick, setTick] = useState(0)
  useEffect(() => {
    let live = true
    getDataQualitySummary().then(r => { if (live) { setS(r); setError(null) } }).catch(e => { if (live) setError(errMsg(e)) })
    return () => { live = false }
  }, [refreshKey, tick])
  const open = <Button variant="secondary" onClick={onOpen}>Open data quality</Button>
  return (
    <Panel title="Data quality" subtitle="What is missing or stale behind the figures on this page"
      meta={s ? <StatusChip tone={s.needsAction > 0 ? 'danger' : 'success'}>{s.needsAction > 0 ? `${s.needsAction} need action` : 'Nothing needs action'}</StatusChip> : undefined}>
      {error && !s ? <ErrorState what="Data quality" message={error} onRetry={() => setTick(n => n + 1)} />
        : !s ? <p role="status">Loading data quality…</p>
        : s.needsAction === 0 && s.worthALook === 0 && s.notEvaluated === 0
          ? <EmptyState title="No findings" action={open}>{s.muted > 0 ? `${s.muted} muted ${s.muted === 1 ? 'finding is' : 'findings are'} still counted on the full screen.` : 'Every data-quality check came back clean.'}</EmptyState>
          : <>
            <p className="dq-panel-counts">
              <StatusChip tone="danger">{`Needs action: ${s.needsAction}`}</StatusChip>
              <StatusChip tone="warning">{`Worth a look: ${s.worthALook}`}</StatusChip>
              <StatusChip tone="neutral">{`Muted: ${s.muted}`}</StatusChip>
              {s.notEvaluated > 0 && <StatusChip tone="warning">{`Could not check: ${s.notEvaluated}`}</StatusChip>}
            </p>
            {open}
          </>}
    </Panel>
  )
}
