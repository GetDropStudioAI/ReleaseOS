import { useEffect, useRef, useState } from 'react'
import { Button, CountBadge, ErrorState, LoadingState, Notice, Panel, StatusChip, Time } from '../ui'
import { ApiError, getMe } from '../api.ts'
import { errMsg } from '../format'
import { announce } from '../announce'
import { enabledKeys } from '../mgmt/modulesLogic.ts'
import { listModules, onModulesChanged } from '../mgmt/modulesApi.ts'
import { useLoad } from '../release/useLoad'
import { decideWording } from '../risk/riskApi.ts'
import { narrateSummary, type SummaryResult } from './summaryApi.ts'
import { getSummary } from './summaryApi.ts'
import { bySection, headline, narrativeNotice, openLabel, pieces, stateTone, stateWord } from './summaryLogic.ts'
import './summary.css'

const AUDIT_ROLES = ['RTE', 'ReleaseManager', 'GovernanceOfficer']

/** Whether the AI module is on in this workspace; null until known. The panel draws nothing while it is off or unknown (the routes would answer 404). */
function useAiModule(refreshKey: number): boolean | null {
  const [on, setOn] = useState<boolean | null>(null)
  useEffect(() => {
    const load = () => { listModules().then(r => setOn(enabledKeys(r).has('ai'))).catch((e: Error) => { console.error('The modules could not be read', e); setOn(false) }) }
    load()
    return onModulesChanged(load)
  }, [refreshKey])
  return on
}

function go(path: string) {
  window.history.pushState(null, '', path)
  window.dispatchEvent(new PopStateEvent('popstate'))
}

/**
 * The one-page readiness and gate-evidence summary for Governance Officers (REOS-189, D58). The list is built from stored rows by rules: each claim says what it found, carries a state word and opens the row it came from;
 * anything that failed is marked and counted, never left out. RTEs, Release Managers and Governance Officers can also ask a model to put the claims into words: the words cite their claims, are labelled as AI-generated,
 * are held back if they leave a failure out, and a person records whether they helped. Advisory only: nothing here changes a release. Nothing is drawn while the AI module is off.
 */
export function SummaryPanel({ trainId, refreshKey }: { trainId: string; refreshKey: number }) {
  const on = useAiModule(refreshKey)
  const me = useLoad(() => (on ? getMe().catch(() => null) : Promise.resolve(null)), [on])
  const facts = useLoad(() => (on ? getSummary(trainId) : Promise.resolve(null)), [trainId, refreshKey, on])
  const [result, setResult] = useState<SummaryResult | null>(null)
  const [busy, setBusy] = useState(false)
  const [err, setErr] = useState<string | null>(null)
  const [decided, setDecided] = useState<string | null>(null)
  const claimRefs = useRef(new Map<string, HTMLLIElement>())

  useEffect(() => { setResult(null); setDecided(null); setErr(null) }, [trainId])

  if (!on) return null
  const canAsk = (me.data?.roles ?? []).some(r => AUDIT_ROLES.includes(r))
  const f = facts.data

  const ask = () => {
    setBusy(true); setErr(null); setDecided(null)
    narrateSummary(trainId).then(r => { setResult(r); announce(r.narrative.text ? 'The AI wording is ready.' : 'The AI wording is not available.') })
      .catch(e => setErr(errMsg(e))).finally(() => setBusy(false))
  }
  const decide = (decision: 'Accepted' | 'Rejected') => {
    const n = result?.narrative
    if (!n?.actionId || n.actionVersion === null) return
    decideWording(n.actionId, decision, n.actionVersion)
      .then(() => { setDecided(decision === 'Accepted' ? 'You marked this wording useful.' : 'You marked this wording not useful.'); announce('Your decision was recorded.') })
      .catch(e => setErr(e instanceof ApiError && e.body?.guard === 'AiActionDecided' ? 'A decision on this wording was already recorded.' : errMsg(e)))
  }
  const toClaim = (id: string) => { const el = claimRefs.current.get(id); el?.scrollIntoView({ block: 'center' }); el?.focus() }

  const attention = f?.claims.filter(c => c.state === 'Attention').length ?? 0
  return (
    <Panel label="Readiness summary" title="Readiness and evidence summary" subtitle="Advisory: generated from the release's stored data. It approves and changes nothing."
      meta={f?.summarised ? <StatusChip tone={attention > 0 ? 'danger' : 'success'}>{attention > 0 ? `${attention} need attention` : 'Nothing needs attention'}</StatusChip> : undefined}>
      {facts.error && !f ? <ErrorState what="The summary" message={facts.error} onRetry={facts.reload} />
        : !f ? <LoadingState what="the summary" />
        : !f.summarised ? <p className="sm-meta">{f.message}</p>
        : (
          <div className="sm-stack">
            <p className="sm-sum" data-testid="summary-headline">{headline(f)}</p>
            <p className="sm-meta">{f.label} Built <Time at={f.asOf} />; inputs <span className="sm-mono">{f.inputHash.slice(0, 12)}</span>. The same stored data always gives the same list.</p>
            {bySection(f).map(s => (
              <section key={s.section} className="sm-section" aria-label={s.section} data-section={s.section}>
                <h3 className="sm-h">{s.section} <CountBadge count={s.total} label={`${s.total} items`} />{s.attention > 0 && <StatusChip tone="danger">{`${s.attention} need attention`}</StatusChip>}</h3>
                {s.claims.length === 0 ? <p className="sm-meta">Nothing recorded.</p> : (
                  <ul className="sm-claims" aria-label={`${s.section} claims`}>
                    {s.claims.map(c => (
                      <li key={c.id} id={`sm-${c.id}`} tabIndex={-1} ref={el => { if (el) claimRefs.current.set(c.id, el); else claimRefs.current.delete(c.id) }} className="sm-claim" data-claim={c.id} data-state={c.state}>
                        <span className="sm-claim-state"><StatusChip tone={stateTone(c.state)}>{stateWord(c.state)}</StatusChip><span className="sm-id">{c.id}</span></span>
                        <div className="sm-claim-body">
                          <p className="sm-text">{c.text}</p>
                          <div className="sm-actions"><button type="button" className="os-link" onClick={() => go(c.ref.link)}>{openLabel(c)}</button></div>
                        </div>
                      </li>
                    ))}
                  </ul>
                )}
              </section>
            ))}

            {canAsk && <div className="sm-actions"><Button variant="primary" onClick={ask} disabled={busy}>{busy ? 'Asking…' : 'Write the summary in words (AI)'}</Button></div>}
            {err && <Notice tone="danger" title="The request failed" live>{err}</Notice>}
            {result && <Wording r={result} known={new Set(f.claims.map(c => c.id))} decided={decided} onDecide={decide} onCite={toClaim} />}
          </div>
        )}
    </Panel>
  )
}

function Wording({ r, known, decided, onDecide, onCite }: { r: SummaryResult; known: ReadonlySet<string>; decided: string | null; onDecide: (d: 'Accepted' | 'Rejected') => void; onCite: (id: string) => void }) {
  const n = r.narrative
  const notice = narrativeNotice(n)
  return (
    <section className="sm-stack" aria-label="AI summary wording">
      <h3 className="sm-h">Summary in words <StatusChip tone="info">AI-generated, advisory</StatusChip></h3>
      {notice ? <Notice tone={notice.tone} title={notice.title} live>{notice.body}</Notice> : (
        <>
          <p className="sm-wording" data-testid="summary-wording">{pieces(n.text ?? '', known).map((p, i) => p.kind === 'text' ? <span key={i}>{p.text}</span> : <button key={i} type="button" className="os-link" onClick={() => onCite(p.id)} aria-label={`Go to claim ${p.id}`}>[{p.id}]</button>)}</p>
          <p className="sm-meta">Written by a model from the list above; every citation opens the claim it names. {n.fromCache ? 'The stored data has not changed since this wording was written, so no new AI call was made. ' : ''}Recorded in the AI audit trail{n.model ? ` (${n.model})` : ''}.</p>
          {decided ? <p className="sm-meta" role="status">{decided}</p> : n.actionId && n.actionVersion !== null && (
            <div className="sm-actions">
              <Button onClick={() => onDecide('Accepted')}>This wording is useful</Button>
              <Button onClick={() => onDecide('Rejected')}>This wording is not useful</Button>
            </div>
          )}
        </>
      )}
    </section>
  )
}
