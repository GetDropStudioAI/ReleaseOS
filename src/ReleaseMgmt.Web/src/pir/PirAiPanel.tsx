import { useCallback, useEffect, useState } from 'react'
import { ApiError, getMe, type Me } from '../api.ts'
import { announce } from '../announce'
import { errMsg } from '../format'
import { enabledKeys } from '../mgmt/modulesLogic.ts'
import { listModules, onModulesChanged } from '../mgmt/modulesApi.ts'
import { Button, ConfirmDialog, DataTable, EmptyState, ErrorState, LoadingState, Notice, Panel, ScrollRegion, StatusChip, Time, type Column } from '../ui'
import { Problem } from '../mgmt/forms.tsx'
import { DraftPanel } from '../drafts/ReleaseDrafts'
import { decisionTone, decisionWord, type DraftSummary } from '../drafts/draftsLogic.ts'
import { PIR_DRAFT_API, createPirDraft, getPirClusters, listPirDrafts } from './pirApi.ts'
import { DRAFT_LABEL, canDraftReview, reasonWords, reviewStatusWord, supportLine, termsLine, type PirCluster, type PirClusters } from './pirLogic.ts'
import './pir.css'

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

const draftColumns: Column<DraftSummary>[] = [
  { key: 'at', header: 'When', cell: d => <Time at={d.requestedAt} date /> },
  { key: 'decision', header: 'Review', cell: d => <StatusChip tone={decisionTone(d.decision)}>{decisionWord(d.decision)}</StatusChip> },
  { key: 'who', header: 'Asked by', cell: d => d.requestedBy?.name ?? 'The system' },
]

/**
 * AI help with a post-implementation review (REOS-192, D58), shown inside the review. Two parts, both advisory: a drafted summary the review owner reviews, edits and decides (every sentence cites its record and is
 * flagged when it cannot be supported; the decision is on the audit trail), and the causes that recur across reviews (shown only when enough reviews support them, with the reviews and the words behind each).
 * Using a draft puts its text in the summary box; saving it is the review's own, audited edit. Nothing is drawn while the AI module is off.
 * @param pirStatus Required, Scheduled, Held or Closed; a closed review's summary cannot change, so there is nothing to draft.
 * @param summaryEditing True while the summary box holds text the person typed: using a draft then asks before replacing it.
 */
export function PirAiPanel({ trainId, pirStatus, summaryEditing, onUseText, refreshKey = 0 }: { trainId: string; pirStatus: string; summaryEditing: boolean; onUseText: (text: string) => void; refreshKey?: number }) {
  const on = useAiModule(refreshKey)
  const [me, setMe] = useState<Me | null>(null)
  const [drafts, setDrafts] = useState<DraftSummary[] | null>(null)
  const [clusters, setClusters] = useState<PirClusters | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [problem, setProblem] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)
  const [openId, setOpenId] = useState<string | null>(null)
  const [replace, setReplace] = useState<string | null>(null)

  const roles = me?.roles ?? []
  const canDraft = canDraftReview(roles, pirStatus)
  const canSeeDrafts = roles.some(r => ['RTE', 'ReleaseManager', 'GovernanceOfficer'].includes(r))

  useEffect(() => { if (on) getMe().then(setMe).catch(() => setMe(null)) }, [on])
  const loadDrafts = useCallback(() => { if (on && canSeeDrafts) listPirDrafts(trainId).then(setDrafts).catch(e => setError(errMsg(e, 'Could not load the drafts.'))) }, [on, canSeeDrafts, trainId])
  useEffect(() => { setDrafts(null); setOpenId(null); loadDrafts() }, [loadDrafts])
  const loadClusters = useCallback(() => { if (on) getPirClusters().then(c => { setClusters(c); setError(null) }).catch(e => setError(errMsg(e, 'Could not load the recurring causes.'))) }, [on])
  useEffect(() => { loadClusters() }, [loadClusters, refreshKey])

  if (!on) return null

  const ask = () => {
    setBusy(true); setProblem(null)
    createPirDraft(trainId).then(d => { announce('The draft is ready for review'); loadDrafts(); setOpenId(d.id) })
      .catch(e => setProblem(e instanceof ApiError ? errMsg(e) : errMsg(e, 'The draft could not be made.'))).finally(() => setBusy(false))
  }
  const use = (text: string) => { if (summaryEditing) setReplace(text); else onUseText(text) }

  return (
    <>
      <Panel title="AI help with this review" subtitle="Advisory only: it drafts and points out patterns, and people decide. Nothing here changes a status or the review.">
        <div className="pr-stack">
          <h3 className="pr-h">Draft the summary</h3>
          <p className="pr-meta">Written from this release's timeline, step actuals, rollbacks and alerts. Each sentence cites the record it comes from; a sentence the records do not support is flagged. {DRAFT_LABEL}</p>
          {!canSeeDrafts && me && <Notice tone="neutral" title="You can read this review but not draft it">RTEs, Release Managers and Governance Officers draft review summaries.</Notice>}
          {canSeeDrafts && pirStatus === 'Closed' && <Notice tone="neutral" title="This review is closed">A closed review's summary can no longer change, so there is nothing to draft.</Notice>}
          {canDraft && (
            <div className="pr-actions">
              <Button variant="primary" disabled={busy} onClick={ask}>{busy ? 'Drafting…' : 'Draft summary with AI'}</Button>
            </div>
          )}
          <Problem message={problem} />
          {canSeeDrafts && (drafts === null ? <LoadingState what="the drafts" />
            : drafts.length === 0 ? <EmptyState title="No draft yet">Ask for one above. Every draft and every decision stays on the audit trail.</EmptyState>
            : <ScrollRegion label="Review drafts"><DataTable<DraftSummary> caption="Review drafts" rows={drafts} rowKey={d => d.id} columns={draftColumns} selectedKey={openId} onSelect={d => setOpenId(d.id)} /></ScrollRegion>)}
        </div>
      </Panel>
      <Panel title="Recurring causes across reviews" subtitle="Found by matching words in held and closed reviews. A group is shown only when enough reviews share it.">
        {error && !clusters ? <ErrorState what="the recurring causes" message={error} onRetry={loadClusters} />
          : !clusters ? <LoadingState what="the recurring causes" />
          : (
            <div className="pr-stack">
              <p className="pr-meta" aria-live="polite"><strong>{clusters.message}</strong></p>
              <p className="pr-meta">{clusters.method} As of <Time at={clusters.asOf} date />.</p>
              {clusters.clusters.length > 0 && (
                <ul className="pr-clusters" aria-label="Recurring causes">
                  {clusters.clusters.map(c => <ClusterItem key={c.id} cluster={c} total={clusters.reviews} />)}
                </ul>
              )}
            </div>
          )}
      </Panel>
      {openId && me && <DraftPanel id={openId} me={me} onClose={() => setOpenId(null)} onChanged={loadDrafts} api={PIR_DRAFT_API} label={DRAFT_LABEL}
        use={pirStatus === 'Closed' ? undefined : { label: 'Use as review summary', hint: 'The text is in the summary box. Edit it and press Save summary; nothing is saved until you do.', run: use }} />}
      <ConfirmDialog open={replace !== null} title="Replace what you have typed?" confirmLabel="Replace summary text" onCancel={() => setReplace(null)} destructive
        onConfirm={() => { if (replace !== null) onUseText(replace); setReplace(null) }}>
        <p>The summary box already holds text you have not saved. Using the draft replaces it. Nothing is saved until you press Save summary.</p>
      </ConfirmDialog>
    </>
  )
}

function ClusterItem({ cluster: c, total }: { cluster: PirCluster; total: number }) {
  const reason = reasonWords(c.commonReason)
  return (
    <li className="pr-cluster">
      <h4>{supportLine(c, total)} <StatusChip tone="neutral">{`Shared words: ${termsLine(c)}`}</StatusChip></h4>
      <p className="pr-meta">{c.statement}{reason ? ` Every one of these reviews was required because ${reason}.` : ''}</p>
      <ul className="pr-members" aria-label={`Reviews behind ${termsLine(c)}`}>
        {c.members.map(m => (
          <li key={m.pirId} className="pr-member">
            <span><a href={m.link} onClick={e => { e.preventDefault(); go(m.link) }}>{m.trainTitle}</a> <StatusChip tone="neutral">{reviewStatusWord(m.status)}</StatusChip></span>
            <ul className="pr-evidence">{m.evidence.map((e, i) => <li key={i}><span className="pr-field">{e.field}, "{e.term}": </span>{e.excerpt}</li>)}</ul>
          </li>
        ))}
      </ul>
    </li>
  )
}
