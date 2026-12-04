import { useEffect, useState } from 'react'
import { Panel, PropertyList, StatusChip, Time, chipTone } from '../ui'
import '../mgmt/mgmt.css'
import './servicenow.css'
import { getTrainView } from './serviceNowApi.ts'
import { CAB_NOTE, cabState, type TrainServiceNow } from './serviceNowLogic.ts'

/**
 * REOS-169: the CAB approval ServiceNow reported for this release's change request, on the release's Approvals tab beside the gates. It is an INPUT: the approval, when it was read, the gate it is shown beside (with that
 * gate's own status, whatever a person made it) and a hash of ServiceNow's answer. It never certifies, waives or fails a gate. A release without a ServiceNow change request from write-back shows nothing here.
 */
export function CabInputPanel({ trainId, refreshKey }: { trainId: string; refreshKey: number }) {
  const [view, setView] = useState<TrainServiceNow | null>(null)
  useEffect(() => {
    let live = true
    getTrainView(trainId).then(v => { if (live) setView(v) }).catch(() => { if (live) setView(null) })   // a failure here is not the release's problem: Sync health carries the alert
    return () => { live = false }
  }, [trainId, refreshKey])

  if (!view?.change?.changeNumber) return null
  const latest = view.observations[0]
  const s = cabState(latest?.approval)
  return (
    <Panel title="CAB approval in ServiceNow" subtitle={CAB_NOTE} meta={<StatusChip tone={s.tone}>{s.word}</StatusChip>}>
      <div className="mg-stack">
        <PropertyList items={[
          { label: 'Change request', value: <span className="mg-mono">{view.change.changeNumber}</span> },
          { label: 'Change state in ServiceNow', value: latest?.changeState ?? 'Not read yet' },
          { label: 'Shown beside gate', value: view.gateInput ? <>{view.gateInput.gateName} <StatusChip tone={chipTone(view.gateInput.gateStatus)}>{view.gateInput.gateStatus}</StatusChip></> : 'The release only (no gate is named in the settings)' },
          { label: 'Read', value: latest ? <Time at={latest.observedAt} /> : 'Nothing read yet' },
          { label: 'Evidence (SHA-256 of the answer)', value: latest ? <span className="sn-hash">{latest.evidenceHash}</span> : 'None' },
        ]} />
        {view.observations.length > 1 && (
          <details>
            <summary>{`History (${view.observations.length} readings)`}</summary>
            <ul>{view.observations.slice(0, 10).map(o => <li key={o.id}>{cabState(o.approval).word}, <Time at={o.observedAt} /></li>)}</ul>
          </details>
        )}
      </div>
    </Panel>
  )
}
