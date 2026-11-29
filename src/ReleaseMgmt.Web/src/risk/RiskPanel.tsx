import { useEffect, useState } from 'react'
import { Button, DataTable, ErrorState, LoadingState, Notice, Panel, StatusChip, Time, type Column } from '../ui'
import { ApiError, getMe } from '../api.ts'
import { errMsg } from '../format'
import { announce } from '../announce'
import { enabledKeys } from '../mgmt/modulesLogic.ts'
import { listModules, onModulesChanged } from '../mgmt/modulesApi.ts'
import { useLoad } from '../release/useLoad'
import { ROOT, buildPath } from '../route.ts'
import { decideWording, explainRisk, getAccuracy, getComputation, getRisk, type AccuracyBand, type RiskAccuracy, type RiskComputation, type RiskExplainResult, type RiskRuleInfo } from './riskApi.ts'
import { bandLine, evidencePath, levelTone, levelWord, outcomeWord, pointsTone, pointsWord, riskSentence, shortHash, wordingNotice } from './riskLogic.ts'
import './risk.css'

/** Whether the AI module is on in this workspace; null until known. The panel draws nothing at all while it is off or unknown (the routes would answer 404). */
function useAiModule(refreshKey: number): boolean | null {
  const [on, setOn] = useState<boolean | null>(null)
  useEffect(() => {
    const load = () => { listModules().then(r => setOn(enabledKeys(r).has('ai'))).catch((e: Error) => { console.error('The modules could not be read', e); setOn(false) }) }
    load()
    return onModulesChanged(load)
  }, [refreshKey])
  return on
}

const AUDIT_ROLES = ['RTE', 'ReleaseManager', 'GovernanceOfficer']

function go(path: string) {
  window.history.pushState(null, '', path)
  window.dispatchEvent(new PopStateEvent('popstate'))
}

/**
 * The release risk score (REOS-187, D58). Advisory only: it is a chip with its reasons and never blocks, approves or changes anything. Every factor is listed in words with its weight, its source and links to
 * its evidence. RTEs, Release Managers and Governance Officers can see how it was computed, ask a model to put it in plain words (the words may not contradict the list, and a person records whether they
 * helped) and read how the scores have compared with outcomes. Nothing is drawn while the AI module is off.
 */
export function RiskPanel({ trainId, refreshKey }: { trainId: string; refreshKey: number }) {
  const on = useAiModule(refreshKey)
  const me = useLoad(() => (on ? getMe().catch(() => null) : Promise.resolve(null)), [on])
  const risk = useLoad(() => (on ? getRisk(trainId) : Promise.resolve(null)), [trainId, refreshKey, on])
  const [explained, setExplained] = useState<RiskExplainResult | null>(null)
  const [busy, setBusy] = useState(false)
  const [err, setErr] = useState<string | null>(null)
  const [decided, setDecided] = useState<string | null>(null)
  const [how, setHow] = useState(false)
  const [accuracy, setAccuracy] = useState(false)

  useEffect(() => { setExplained(null); setDecided(null); setErr(null) }, [trainId])

  if (!on) return null
  const canAudit = (me.data?.roles ?? []).some(r => AUDIT_ROLES.includes(r))
  const v = risk.data

  const ask = () => {
    setBusy(true); setErr(null); setDecided(null)
    explainRisk(trainId).then(r => { setExplained(r); announce(r.explanation.text ? 'The AI wording is ready.' : 'The AI wording is not available.') })
      .catch(e => setErr(errMsg(e))).finally(() => setBusy(false))
  }
  const decide = (decision: 'Accepted' | 'Rejected') => {
    const ex = explained?.explanation
    if (!ex?.actionId || ex.actionVersion === null) return
    decideWording(ex.actionId, decision, ex.actionVersion)
      .then(() => { setDecided(decision === 'Accepted' ? 'You marked this wording useful.' : 'You marked this wording not useful.'); announce('Your decision was recorded.') })
      .catch(e => setErr(e instanceof ApiError && e.body?.guard === 'AiActionDecided' ? 'A decision on this wording was already recorded.' : errMsg(e)))
  }

  return (
    <Panel label="Release risk" title="Release risk" subtitle="Advisory: a score from visible rules. It never blocks or approves anything."
      meta={v?.scored ? <StatusChip tone={levelTone(v.level)}>{levelWord(v.level)}</StatusChip> : undefined}>
      {risk.error && !v ? <ErrorState what="The risk score" message={risk.error} onRetry={risk.reload} />
        : !v ? <LoadingState what="the risk score" />
        : !v.scored ? <p className="rk-meta">{v.message}</p>
        : (
          <div className="rk-stack">
            <p className="rk-sum" data-testid="risk-sentence">{riskSentence(v)}</p>
            <ul className="rk-factors" aria-label="Risk factors">
              {v.factors.map(f => (
                <li key={f.rule} className={`rk-factor${f.applied ? '' : ' off'}`} data-rule={f.rule} data-applied={f.applied}>
                  <span className="rk-factor-name"><span>{f.label}</span><StatusChip tone={pointsTone(f)}>{pointsWord(f)}</StatusChip></span>
                  <div className="rk-factor-body">
                    <p className="rk-why">{f.why}</p>
                    <p className="rk-source">Source: {f.source}</p>
                    {f.evidence.length > 0 && (
                      <ul className="rk-evidence" aria-label={`Evidence for ${f.label}`}>
                        {f.evidence.map((e, i) => {
                          const path = evidencePath(e, trainId)
                          return <li key={`${e.type}-${e.id}-${i}`}>{path ? <button type="button" className="os-link" onClick={() => go(path)}>{e.text}</button> : <span className="rk-source">{e.text}</span>}</li>
                        })}
                      </ul>
                    )}
                  </div>
                </li>
              ))}
            </ul>
            <p className="rk-meta" data-testid="risk-history">{v.historyNote}</p>
            <p className="rk-meta">Computed <Time at={v.asOf} /> by {v.rulesVersion}; inputs <span className="rk-mono">{shortHash(v.inputHash)}</span>. The same inputs always give this score.</p>

            {canAudit && (
              <div className="rk-actions">
                <Button variant="primary" onClick={ask} disabled={busy}>{busy ? 'Asking…' : 'Explain in words (AI)'}</Button>
                <Button aria-expanded={how} onClick={() => setHow(h => !h)}>{how ? 'Hide how it was computed' : 'How it was computed'}</Button>
                <Button aria-expanded={accuracy} onClick={() => setAccuracy(a => !a)}>{accuracy ? 'Hide accuracy' : 'Accuracy so far'}</Button>
              </div>
            )}
            {err && <Notice tone="danger" title="The request failed" live>{err}</Notice>}
            {explained && <Wording r={explained} decided={decided} onDecide={decide} />}
            {canAudit && how && <Computation trainId={trainId} stamp={v.inputHash} />}
            {canAudit && accuracy && <Accuracy />}
          </div>
        )}
    </Panel>
  )
}

function Wording({ r, decided, onDecide }: { r: RiskExplainResult; decided: string | null; onDecide: (d: 'Accepted' | 'Rejected') => void }) {
  const ex = r.explanation
  const notice = wordingNotice(ex)
  return (
    <section className="rk-stack" aria-label="AI wording">
      <h3 className="rk-h">Plain-language wording <StatusChip tone="info">AI draft, advisory</StatusChip></h3>
      {notice ? <Notice tone={notice.tone} title={notice.title} live>{notice.body}</Notice> : (
        <>
          <p className="rk-wording" data-testid="risk-wording">{ex.text}</p>
          <p className="rk-meta">Written by a model from the factor list above; it cannot change the score. Recorded in the AI audit trail{ex.model ? ` (${ex.model})` : ''}.</p>
          {decided ? <p className="rk-meta" role="status">{decided}</p> : ex.actionId && ex.actionVersion !== null && (
            <div className="rk-actions">
              <Button onClick={() => onDecide('Accepted')}>This wording is useful</Button>
              <Button onClick={() => onDecide('Rejected')}>This wording is not useful</Button>
            </div>
          )}
        </>
      )}
    </section>
  )
}

function Computation({ trainId, stamp }: { trainId: string; stamp: string }) {
  const c = useLoad<RiskComputation>(() => getComputation(trainId), [trainId, stamp])
  const columns: Column<RiskRuleInfo>[] = [
    { key: 'rule', header: 'Rule', cell: r => r.label },
    { key: 'max', header: 'Most it adds', cell: r => String(r.maxPoints) },
    { key: 'points', header: 'How it adds', cell: r => r.points },
    { key: 'what', header: 'What it looks at', cell: r => `${r.description} Source: ${r.source}.` },
  ]
  if (c.error && !c.data) return <ErrorState what="The computation" message={c.error} onRetry={c.reload} />
  if (!c.data) return <LoadingState what="the computation" />
  const t = c.data.rules.thresholds
  return (
    <section className="rk-stack" aria-label="How the score was computed">
      <h3 className="rk-h">How it was computed</h3>
      <DataTable caption="Risk rules" columns={columns} rows={c.data.rules.rules} rowKey={r => r.rule} />
      <p className="rk-meta">{c.data.rules.levelRule} The score is the sum of the points that were added. Settings in force: freeze margin {t.nearFreezeHours} hours, prior-failure look-back {t.priorFailureLookbackDays} days, history needs {t.minHistory} closed releases of the tier (medium from {t.historyMediumRatePercent}% failed, high from {t.historyHighRatePercent}%).</p>
      <p className="rk-meta">The exact stored inputs the score was computed from ({c.data.rules.rulesVersion}); a person can recompute the score from this text.</p>
      <pre className="rk-pre" tabIndex={0} aria-label="Stored inputs">{c.data.canonicalInputs}</pre>
    </section>
  )
}

function Accuracy() {
  const a = useLoad<RiskAccuracy>(() => getAccuracy(), [])
  const columns: Column<AccuracyBand>[] = [
    { key: 'level', header: 'Level', cell: b => b.level },
    { key: 'n', header: 'Closed releases', cell: b => String(b.releases) },
    { key: 'failed', header: 'Failed', cell: b => String(b.failed) },
    { key: 'issues', header: 'With issues', cell: b => String(b.withIssues) },
    { key: 'rate', header: 'Failure rate', cell: b => (b.failureRatePercent === null ? 'No data' : `${b.failureRatePercent}%`) },
  ]
  if (a.error && !a.data) return <ErrorState what="The accuracy report" message={a.error} onRetry={a.reload} />
  if (!a.data) return <LoadingState what="the accuracy report" />
  return (
    <section className="rk-stack" aria-label="Accuracy against outcomes">
      <h3 className="rk-h">Accuracy so far</h3>
      <p className="rk-sum" data-testid="risk-accuracy-summary">{a.data.summary}</p>
      <DataTable caption="Failure rate by recorded level" columns={columns} rows={a.data.bands} rowKey={b => b.level} />
      <p className="rk-meta">{a.data.bands.map(bandLine).join(' · ')}</p>
      {a.data.rows.length > 0 && (
        <ul className="rk-evidence" aria-label="Compared releases">
          {a.data.rows.map(r => <li key={r.trainId}><button type="button" className="os-link" onClick={() => go(buildPath({ ...ROOT, view: 'trains', trainId: r.trainId }))}>{r.title}</button> <span className="rk-source">scored {r.level} ({r.score}), then {outcomeWord(r.outcome)}</span></li>)}
        </ul>
      )}
      <p className="rk-meta">{a.data.method}</p>
    </section>
  )
}

