import { useEffect, useState } from 'react'
import { Time } from '../ui'
import { getRehearsal } from './runbookDraftsApi.ts'
import { rehearsalSentence, type RehearsalStatus } from './runbookDraftsLogic.ts'
import './runbookDrafts.css'

/** REOS-191: one line under the Runbook panel heading: when the runbook was last rehearsed and by whom, and, for an AI-drafted runbook, why a Live run is not allowed yet. Not part of the AI module: it reads run rows. */
export function RehearsalLine({ trainId, refreshKey }: { trainId: string; refreshKey: number }) {
  const [s, setS] = useState<RehearsalStatus | null>(null)
  useEffect(() => { let live = true; getRehearsal(trainId).then(x => { if (live) setS(x) }).catch(() => { if (live) setS(null) }); return () => { live = false } }, [trainId, refreshKey])
  if (!s || s.stepCount === 0) return null
  return (
    <p className="muted rd2-rehearsal" data-testid="rehearsal-line">
      <strong>Rehearsal: {s.state}.</strong> {rehearsalSentence(s)}{s.lastCompleted && <> on <Time at={s.lastCompleted.endedAt ?? s.lastCompleted.startedAt} date /></>}.
      {!s.liveAllowed && s.liveBlockedReason && <> <span className="warn">{s.liveBlockedReason}</span></>}
    </p>
  )
}
