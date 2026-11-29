import { useCallback, useEffect, useState } from 'react'
import type { Me } from '../api.ts'
import { errMsg } from '../format.ts'
import { onCabChanged } from '../live.ts'
import { Button, DataTable, EmptyState, ErrorState, LoadingState, PageHeading, Panel, StatusChip, TimeRange, TwoLine, type Column } from '../ui'
import { listMeetings, type Meeting } from './workbenchApi.ts'
import { canPlan } from './cabLogic.ts'
import { meetingStatusWord, meetingTone } from './workbenchLogic.ts'
import { mineOf, responseTone, responseWord, seriesHint } from './schedulingLogic.ts'
import './cab.css'

/** The CAB meetings (REOS-179): open one to run it in the workbench. An RTE or Release Manager schedules a new one (REOS-178); a repeating meeting says which one of its series it is, and each row shows the signed-in person's own answer. */
export function MeetingList({ me, onOpen, onBack, onSchedule }: { me: Me; onOpen: (id: string) => void; onBack: () => void; onSchedule: () => void }) {
  const [rows, setRows] = useState<Meeting[] | null>(null)
  const [error, setError] = useState<string | null>(null)
  const reload = useCallback(() => { listMeetings().then(r => { setRows(r); setError(null) }).catch(e => setError(errMsg(e))) }, [])
  useEffect(() => { reload() }, [reload])
  useEffect(() => onCabChanged(reload), [reload])
  const columns: Column<Meeting>[] = [
    { key: 'meeting', header: 'Meeting', cell: r => <TwoLine primary={r.title} secondary={[r.location, seriesHint(r)].filter(Boolean).join(' · ') || undefined} /> },
    { key: 'status', header: 'Status', cell: r => <StatusChip tone={meetingTone(r.status)}>{meetingStatusWord(r.status)}</StatusChip> },
    { key: 'when', header: 'When', cell: r => <TimeRange from={r.startsAt} to={r.endsAt} /> },
    { key: 'chair', header: 'Chair', cell: r => r.chair.name },
    { key: 'agenda', header: 'Agenda', cell: r => `${r.agenda.length} change${r.agenda.length === 1 ? '' : 's'}` },
    { key: 'mine', header: 'Your response', cell: r => { const a = mineOf(r, me.id); return a ? <StatusChip tone={responseTone(a.response)}>{responseWord(a.response)}</StatusChip> : <span className="os-muted">Not invited</span> } },
    { key: 'people', header: 'Attendees', cell: r => String(r.attendees.length) },
  ]
  return (
    <div className="os-page">
      <PageHeading trail={['Workspace', 'Change advisory board', 'Meetings']} title="CAB meetings" description="Open a meeting to run its agenda, record decisions and keep the roll." actions={<span className="mg-actions">{canPlan(me) && <Button variant="primary" onClick={onSchedule}>Schedule a meeting</Button>}<Button onClick={onBack}>All changes</Button></span>} />
      <Panel title="Meetings" subtitle="Newest first">
        {error && !rows ? <ErrorState what="CAB meetings" message={error} onRetry={reload} />
          : !rows ? <LoadingState what="CAB meetings" />
          : rows.length === 0 ? <EmptyState title="No CAB meetings yet" action={canPlan(me) ? <Button variant="primary" onClick={onSchedule}>Schedule a meeting</Button> : undefined}>{canPlan(me) ? 'There is no meeting to run. Choose Schedule a meeting to set one up; it appears here once it is scheduled.' : 'There is no meeting to run. An RTE or Release Manager schedules meetings; once one is scheduled it appears here.'}</EmptyState>
          : <DataTable caption="CAB meetings" columns={columns} rows={rows} rowKey={r => r.id} onSelect={r => onOpen(r.id)} empty="No meetings." />}
      </Panel>
    </div>
  )
}
