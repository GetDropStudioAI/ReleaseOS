import { useCallback, useEffect, useRef, useState } from 'react'
import { ApiError, type Me } from '../api.ts'
import { announce } from '../announce.tsx'
import { errMsg } from '../format.ts'
import { useAction } from '../useAction.ts'
import { isConflict } from '../Conflict.tsx'
import { Button, ConfirmDialog, ConflictNotice, DataTable, EmptyState, ErrorState, LoadingState, Notice, Panel, PropertyList, ScrollRegion, SidePanel, StatusChip, Time, type Column } from '../ui'
import { Field, Problem } from '../mgmt/forms.tsx'
import { decisionTone, decisionWord, keyText, type DraftSummary } from '../drafts/draftsLogic.ts'
import { applyRunbookDraft, createRunbookDraft, decideRunbookDraft, getRehearsal, getRunbookDraft, listRunbookDrafts } from './runbookDraftsApi.ts'
import { canApplyRunbook, canDecideRunbook, flagWord, offsetText, planSummary, stateTone, type RdChecked, type RdSource, type RehearsalStatus, type RunbookDraftView } from './runbookDraftsLogic.ts'
import './runbookDrafts.css'

/**
 * Drafted runbook and rollback plans (REOS-191, D58). Advisory: the draft is labelled "Draft (AI)", cites the template steps and earlier releases it came from, and lists every state-changing step that has no undo
 * path. A person reviews and accepts it (named, audited), then applies it as a separate act; the runbook then stays "Draft (AI)" for a Live run until a Rehearsal run has completed. Rehearsal tracking shows when it was last
 * rehearsed and by whom. Status is always a word; no checkboxes, no toggles; times are UTC with the person's local time beside them.
 */
export function RunbookDrafts({ me, trainId, canAsk }: { me: Me; trainId: string; canAsk: boolean }) {
  const [drafts, setDrafts] = useState<DraftSummary[] | null>(null)
  const [status, setStatus] = useState<RehearsalStatus | null>(null)
  const [openId, setOpenId] = useState<string | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [problem, setProblem] = useState<string | null>(null)
  const { run, pending } = useAction()

  // Only the answer to the latest request is shown: when the release is switched, the earlier release's (slower) answer must not replace the new one's.
  const latest = useRef(0)
  const reload = useCallback(() => {
    const mine = ++latest.current
    const current = () => mine === latest.current
    if (!trainId) { setDrafts([]); return }
    listRunbookDrafts(trainId).then(d => { if (current()) { setDrafts(d); setError(null) } }).catch(e => { if (current()) setError(errMsg(e, 'Could not load the runbook drafts.')) })
    getRehearsal(trainId).then(r => { if (current()) setStatus(r) }).catch(() => { if (current()) setStatus(null) })
  }, [trainId])
  useEffect(() => { setDrafts(null); setOpenId(null); reload() }, [reload])

  const ask = () => run('Drafting…', async () => {
    setProblem(null)
    try { const d = await createRunbookDraft(trainId); announce('The runbook draft is ready for review'); reload(); setOpenId(d.id) } catch (e) { setProblem(errMsg(e, 'The runbook could not be drafted.')) }
  })

  return (
    <>
      <div className="mg-stack">
        {status && <RehearsalPanel s={status} />}
        <Panel title="New runbook draft" subtitle="Reads the release's template steps and similar earlier releases of this workspace: their runbook steps, live run results and failed steps. No ticket text is sent.">
          {!canAsk && <Notice tone="neutral" title="You can read drafts but not ask for one">Release Train Engineers and Release Managers ask for drafts. You can open any draft below.</Notice>}
          <Problem message={problem} />
          <div className="mg-actions"><Button variant="primary" disabled={!canAsk || !!pending || !trainId} onClick={ask}>Draft runbook with AI</Button></div>
        </Panel>
        <Panel title="Runbook drafts for this release" subtitle="Newest first. The audit trail keeps every draft, decision and apply.">
          {error ? <ErrorState what="the runbook drafts" message={error} onRetry={reload} />
            : drafts === null ? <LoadingState what="the runbook drafts" />
            : drafts.length === 0 ? <EmptyState title="No runbook draft yet">Ask for one above.</EmptyState>
            : <ScrollRegion label="Runbook drafts"><DataTable<DraftSummary> caption="Runbook drafts" rows={drafts} rowKey={d => d.id} columns={columns} selectedKey={openId} onSelect={d => setOpenId(d.id)} /></ScrollRegion>}
        </Panel>
      </div>
      {openId && <RunbookDraftPanel id={openId} me={me} onClose={() => setOpenId(null)} onChanged={reload} />}
    </>
  )
}

const columns: Column<DraftSummary>[] = [
  { key: 'at', header: 'When', cell: d => <Time at={d.requestedAt} date /> },
  { key: 'label', header: 'Label', cell: () => <StatusChip tone="warning">Draft (AI)</StatusChip> },
  { key: 'decision', header: 'Review', cell: d => <StatusChip tone={decisionTone(d.decision)}>{decisionWord(d.decision)}</StatusChip> },
  { key: 'who', header: 'Asked by', cell: d => d.requestedBy?.name ?? 'The system' },
  { key: 'model', header: 'Model', cell: d => d.model ?? 'None', mono: true },
]

/** When the runbook was last rehearsed and by whom, and whether a Live run may start. Also what the Live-run rule is waiting for. */
export function RehearsalPanel({ s }: { s: RehearsalStatus }) {
  return (
    <Panel title="Rehearsal" subtitle="When this release's runbook was last rehearsed, and by whom" meta={<StatusChip tone={stateTone(s.state)}>{s.state}</StatusChip>}>
      <PropertyList items={[
        { label: 'Last completed rehearsal', value: s.lastCompleted ? <><Time at={s.lastCompleted.endedAt ?? s.lastCompleted.startedAt} date /> by {s.lastCompleted.startedByName}</> : 'Never' },
        { label: 'Last rehearsal attempt', value: s.lastAttempt ? <><Time at={s.lastAttempt.startedAt} date /> by {s.lastAttempt.startedByName}, {s.lastAttempt.outcome ?? 'in progress'}</> : 'None' },
        { label: 'Completed rehearsals', value: String(s.completedRehearsals) },
        { label: 'Runbook source', value: s.aiDrafted ? <>AI draft accepted by {s.aiDrafted.acceptedByName ?? 'nobody yet'}, applied <Time at={s.aiDrafted.appliedAt} date /></> : 'Written by hand' },
        { label: 'Live run', value: s.liveAllowed ? 'Allowed' : 'Not yet allowed' },
      ]} />
      {!s.liveAllowed && s.liveBlockedReason && <Notice tone="warning" title="A Live run is not allowed yet">{s.liveBlockedReason}</Notice>}
    </Panel>
  )
}

type Confirm = { items: string[] } | null

function RunbookDraftPanel({ id, me, onClose, onChanged }: { id: string; me: Me; onClose: () => void; onChanged: () => void }) {
  const [d, setD] = useState<RunbookDraftView | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [problem, setProblem] = useState<string | null>(null)
  const [conflict, setConflict] = useState<ApiError | null>(null)
  const [rejecting, setRejecting] = useState(false)
  const [note, setNote] = useState('')
  const [confirm, setConfirm] = useState<Confirm>(null)
  const [applying, setApplying] = useState(false)
  const { run, pending } = useAction()
  const title = useRef<HTMLHeadingElement>(null)

  const load = useCallback(() => { setD(null); getRunbookDraft(id).then(x => { setD(x); setError(null) }).catch(e => setError(errMsg(e, 'Could not load the runbook draft.'))) }, [id])
  useEffect(() => { load(); setRejecting(false); setProblem(null); setConflict(null); setConfirm(null); setApplying(false) }, [load])
  useEffect(() => { if (d) title.current?.focus() }, [d?.id])   // eslint-disable-line react-hooks/exhaustive-deps

  const decide = (decision: 'Accepted' | 'Rejected', acknowledgeFlags = false) => run('Saving…', async () => {
    if (!d) return
    setProblem(null); setConflict(null)
    try {
      const next = await decideRunbookDraft(d.id, { decision, note: decision === 'Rejected' ? note.trim() || undefined : undefined, acknowledgeFlags }, d.version)
      setD(next); setRejecting(false); setConfirm(null); announce(`The runbook draft was ${decisionWord(next.decision).toLowerCase()}`); onChanged()
    } catch (e) {
      const body = (e as ApiError).body as { guard?: string; items?: string[] } | null
      if (e instanceof ApiError && body?.guard === 'RunbookDraftFlagsOpen' && decision === 'Accepted') setConfirm({ items: body.items ?? [] })
      else if (isConflict(e)) setConflict(e as ApiError)
      else setProblem(errMsg(e))
    }
  })

  const apply = () => run('Applying…', async () => {
    if (!d) return
    setProblem(null); setConflict(null)
    try { const next = await applyRunbookDraft(d.id, d.version); setD(next); setApplying(false); announce(`${next.applied?.steps ?? 0} steps were added to the runbook`); onChanged() }
    catch (e) { setApplying(false); if (isConflict(e)) setConflict(e as ApiError); else setProblem(errMsg(e)) }
  })

  if (error) return <SidePanel title="Runbook draft" closeLabel="Close the runbook draft" onClose={onClose}><ErrorState what="the runbook draft" message={error} onRetry={load} /></SidePanel>
  if (!d) return <SidePanel title="Runbook draft" closeLabel="Close the runbook draft" onClose={onClose}><LoadingState what="the runbook draft" /></SidePanel>
  const decidable = canDecideRunbook(d, me)
  const applicable = canApplyRunbook(d, me.roles)
  const approved = d.decision === 'Accepted' || d.decision === 'Edited'
  return (
    <>
      <SidePanel title={`Runbook and rollback plan: ${d.trainTitle ?? d.trainId}`} titleRef={title} subtitle={<>Asked <Time at={d.requestedAt} date /> by {d.requestedBy?.name ?? 'the system'}</>} closeLabel="Close the runbook draft" onClose={onClose}
        meta={<><StatusChip tone="warning">{d.label}</StatusChip><StatusChip tone={decisionTone(d.decision)}>{decisionWord(d.decision)}</StatusChip></>}>
        <div className="mg-stack">
          {!d.integrityOk && <Notice tone="danger" title="This record does not match its audit rows" live>Treat the draft as untrusted and tell the audit owner.</Notice>}
          <Notice tone="neutral" title="AI-generated and advisory">
            {approved ? `${d.decidedBy?.name ?? 'A person'} reviewed and accepted this plan. ${d.applied ? 'It is in the runbook; a Live run still needs a completed Rehearsal run.' : 'It is not in the runbook until you apply it.'}`
              : d.decision === 'Rejected' ? 'This draft was rejected and can never be applied.'
              : 'This draft cannot be run or become part of the release until a person reviews and accepts it, and then a Rehearsal run must complete before a Live run.'}
          </Notice>
          {d.outcome !== 'Completed' || d.draftText === null
            ? <Notice tone="neutral" title="No draft was produced">{d.detail ?? 'The call produced no text.'}</Notice>
            : <>
                {d.stale && d.decision === 'Pending' && <Notice tone="warning" title="The release has changed since this plan was drafted" live>Accepting is blocked: draft it again from the current data, or reject this one.</Notice>}
                <p className="rd2-summary" aria-live="polite"><strong>{planSummary(d)}</strong></p>
                {d.unprotected.length > 0 && (
                  <Notice tone="warning" title={`${d.unprotected.length} state-changing step${d.unprotected.length === 1 ? '' : 's'} without an undo path`}>
                    <ul className="rd2-list" aria-label="Steps without an undo path">{d.unprotected.map(u => <li key={u.step.code}><strong>{u.step.code}</strong> {u.step.title}: {u.flags.filter(f => f.code === 'NoUndoPath' || f.code === 'BadUndo').map(f => f.message).join(' ')}</li>)}</ul>
                  </Notice>
                )}
                {d.hasHardFault && <Notice tone="danger" title="This plan cannot be applied as it stands">{d.planFlags.filter(f => ['UnknownDependency', 'DependencyCycle', 'DuplicateCode', 'BadStep'].includes(f.code)).map(f => f.message).join(' ') || 'A step has a fault that prevents applying it.'} Draft it again, or reject this one.</Notice>}
                {d.planFlags.filter(f => f.code === 'NoRollbackSection').map(f => <p key={f.message} className="mg-note">{f.message}.</p>)}
                <StepsTable steps={d.steps} sources={d.sources} />
              </>}
          {d.decisionNote && <p className="mg-note">Note: {d.decisionNote}</p>}
          {d.decidedBy && d.decidedAt && <p className="mg-note">{decisionWord(d.decision)} by {d.decidedBy.name} at <Time at={d.decidedAt} date />. The decision is final and stays on the audit trail.</p>}
          {d.applied && <Notice tone="success" title="Applied to the runbook" live>{d.applied.steps} steps were added{d.applied.byName ? ` by ${d.applied.byName}` : ''} at <Time at={d.applied.at} date />, owned by the person who applied them. Reassign owners in the Runbook panel, then rehearse.</Notice>}
          {conflict && <ConflictNotice onUseTheirs={load} />}
          <Problem message={problem} />
          {decidable && d.draftText !== null && (
            <div className="mg-actions">
              <Button variant="primary" disabled={!!pending || d.stale} onClick={() => decide('Accepted')}>Accept plan</Button>
              <Button disabled={!!pending} onClick={() => setRejecting(true)}>Reject plan</Button>
            </div>
          )}
          {approved && !d.applied && <div className="mg-actions"><Button variant="primary" disabled={!applicable || !!pending} onClick={() => setApplying(true)}>Apply to runbook</Button></div>}
          {approved && !d.applied && !applicable && <p className="mg-note">Only an RTE or Release Manager applies an accepted plan.</p>}
          {!decidable && d.decision === 'Pending' && <p className="mg-note">Only the person who asked for this draft, or an RTE or Release Manager, can decide it. Steps can be edited in the Runbook panel once the plan is applied.</p>}
          <Panel title="Source records" subtitle={`${d.factsGiven} records were given to the model; the ones this plan cites come first`}>
            <ScrollRegion label="Source records"><DataTable<RdSource> caption="Source records" rows={d.sources} rowKey={s => s.key} columns={sourceColumns} /></ScrollRegion>
          </Panel>
          <PropertyList items={[{ label: 'Model', value: d.model ?? 'None', mono: true }, { label: 'Prompt version', value: d.promptVersion, mono: true }, { label: 'Matches the audit chain', value: d.integrityOk ? 'Yes' : 'No' }]} />
        </div>
      </SidePanel>
      <ConfirmDialog open={confirm !== null} title="Some steps are flagged" confirmLabel="I reviewed them: accept" pendingLabel="Saving…" pending={!!pending} onCancel={() => setConfirm(null)} onConfirm={() => decide('Accepted', true)}>
        <p>These steps are not fully supported, or cannot be undone. Accept only if you have checked them. The audit trail records your name and what was flagged.</p>
        <ul className="rd2-list">{(confirm?.items ?? []).map((i, n) => <li key={n}>{i}</li>)}</ul>
      </ConfirmDialog>
      <ConfirmDialog open={rejecting} title="Reject this plan?" confirmLabel="Reject plan" pendingLabel="Saving…" destructive pending={!!pending} onCancel={() => setRejecting(false)} onConfirm={() => decide('Rejected')}>
        <p>The plan is thrown away and the decision is final. It stays on the audit trail.</p>
        <Field label="Why (optional)"><textarea className="mg-input" rows={3} value={note} onChange={e => setNote(e.target.value)} maxLength={1000} /></Field>
      </ConfirmDialog>
      <ConfirmDialog open={applying} title="Add these steps to the runbook?" confirmLabel="Add steps to runbook" pendingLabel="Applying…" pending={!!pending} onCancel={() => setApplying(false)} onConfirm={apply}>
        <p>This adds {d.steps.length} steps and their dependencies to the release's runbook, planned from the start of its deployment window and owned by you. The runbook then stays "Draft (AI)": a Live run needs a completed Rehearsal run first.</p>
        {d.unprotected.length > 0 && <p>{d.unprotected.length} of them change state and have no undo path: {d.unprotected.map(u => u.step.code).join(', ')}. This is written into each step.</p>}
      </ConfirmDialog>
    </>
  )
}

const stepColumns: Column<RdChecked>[] = [
  { key: 'code', header: 'Step', cell: c => c.step.code, mono: true },
  { key: 'section', header: 'Section', cell: c => c.step.section },
  { key: 'title', header: 'What happens', cell: c => <><span>{c.step.title}</span>{c.step.instructions && c.step.instructions !== `${c.step.title}.` && <span className="rd2-sub">{c.step.instructions}</span>}</> },
  { key: 'when', header: 'Planned', cell: c => `${offsetText(c.step.offsetMinutes)}, ${c.step.durationMin} min` },
  { key: 'dep', header: 'After', cell: c => (c.step.dependsOn.length === 0 ? 'Nothing' : c.step.dependsOn.join(', ')), mono: true },
  { key: 'undo', header: 'Undo', cell: c => (c.step.undoStep ? `Step ${c.step.undoStep}` : c.needsUndo ? 'None' : 'Not needed') },
  { key: 'src', header: 'Sources and checks', cell: c => (
    <span className="rd2-marks">
      {c.citations.map(x => <StatusChip key={x.key} tone={x.known ? 'neutral' : 'danger'}>{x.known ? `Source: ${keyText(x.key)}` : `Unknown source: ${keyText(x.key)}`}</StatusChip>)}
      {c.flags.filter(f => f.code !== 'UnknownSource').map(f => <StatusChip key={f.code + f.message} tone="warning">{flagWord(f.code)}</StatusChip>)}
    </span>) },
]

function StepsTable({ steps, sources }: { steps: RdChecked[]; sources: RdSource[] }) {
  void sources
  return <ScrollRegion label="Plan steps"><DataTable<RdChecked> caption="Plan steps" rows={steps} rowKey={c => c.step.code + c.step.title} columns={stepColumns} rowClass={c => (c.flagged ? 'rd2-flagged' : '')} /></ScrollRegion>
}

const sourceColumns: Column<RdSource>[] = [
  { key: 'kind', header: 'Record', cell: s => keyText(s.key), mono: true },
  { key: 'text', header: 'What the model was shown', cell: s => s.text },
  { key: 'cited', header: 'Cited', cell: s => (s.cited ? 'Yes' : 'No') },
]

