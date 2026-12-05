import { useEffect, useState } from 'react'
import { Notice, StatusChip, Time } from '../ui'
import './observability.css'
import { getPublicStatus } from './obsApi.ts'
import { overallWords, pct, sloWord, stateTone, windowWords, type PublicStatus } from './obsLogic.ts'

/**
 * The public status page (REOS-206), at /status and without sign-in. It shows whether the service is up, each component's state in words and the host-wide availability and speed over the
 * window. It never names a tenant, a customer or anyone's content: the data comes from /status.json, which holds none. It is drawn outside the signed-in app, so it works when sign-in does not.
 */
export function StatusPage() {
  const [status, setStatus] = useState<PublicStatus | null>(null)
  const [failed, setFailed] = useState(false)
  useEffect(() => {
    document.title = 'Service status'
    let live = true
    const load = () => getPublicStatus().then(s => { if (live) { setStatus(s); setFailed(false) } }).catch(() => { if (live) setFailed(true) })
    void load()
    const t = window.setInterval(() => void load(), 30_000)
    return () => { live = false; window.clearInterval(t) }
  }, [])

  return (
    <main className="st-page" aria-labelledby="st-title">
      <h1 id="st-title">Service status</h1>
      {failed && <Notice tone="warning" title="The status could not be loaded" live>The page is reachable but its data is not. Try again in a minute.</Notice>}
      {!status && !failed && <p role="status">Loading the status…</p>}
      {status && (
        <>
          <Notice tone={stateTone(status.overall)} title={overallWords(status.overall)}>Updated <Time at={status.generatedAt} />.</Notice>
          <section aria-labelledby="st-components">
            <h2 id="st-components">Components</h2>
            <ul className="st-list">
              {status.components.map(c => <li key={c.name} className="st-item"><span>{c.name}</span><StatusChip tone={stateTone(c.state)}>{c.state}</StatusChip></li>)}
            </ul>
          </section>
          <section aria-labelledby="st-targets">
            <h2 id="st-targets">Service levels, {windowWords(status.windowMinutes)}</h2>
            <ul className="st-list">
              <li className="st-item"><span>Availability: {status.availability.status === 'NoData' ? 'no requests yet' : pct(status.availability.sli)} (target {pct(status.availability.target)})</span><StatusChip tone={status.availability.status === 'NoData' ? 'neutral' : status.availability.status === 'Met' ? 'success' : status.availability.status === 'AtRisk' ? 'warning' : 'danger'}>{sloWord(status.availability.status)}</StatusChip></li>
              <li className="st-item"><span>Fast responses: {status.latency.status === 'NoData' ? 'no requests yet' : pct(status.latency.sli)} (target {pct(status.latency.target)})</span><StatusChip tone={status.latency.status === 'NoData' ? 'neutral' : status.latency.status === 'Met' ? 'success' : status.latency.status === 'AtRisk' ? 'warning' : 'danger'}>{sloWord(status.latency.status)}</StatusChip></li>
            </ul>
          </section>
          <p className="st-foot">Figures cover all customers together. Times are UTC with your local time beside them. Counts restart when the service restarts.</p>
        </>
      )}
    </main>
  )
}
