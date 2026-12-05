import { useCallback, useEffect, useRef, useState } from 'react'
import { ApiError, getStream, type Me, type StreamRow } from '../api.ts'
import { announce } from '../announce.tsx'
import { errMsg } from '../format.ts'
import { useAction } from '../useAction.ts'
import { isConflict } from '../Conflict.tsx'
import { Button, ConfirmDialog, ConflictNotice, DataTable, EmptyState, ErrorState, LoadingState, Notice, PageHeading, Panel, PropertyList, ScrollRegion, SidePanel, StatusChip, Time, type Column } from '../ui'
import { Field, Problem, SelectInput } from '../mgmt/forms.tsx'
import '../mgmt/mgmt.css'
import './drafts.css'
import { RELEASE_DRAFT_API, createDraft, getTemplate, listDrafts, listTemplates, saveTemplate, type DraftApi } from './draftsApi.ts'
import { RunbookDrafts } from '../runbooks/RunbookDrafts.tsx'
import { KINDS, canAskForDraft, canDecideDraft, decisionTone, decisionWord, flagWord, keyText, kindWord, reviewSummary, type DraftSentence, type DraftSource, type DraftSummary, type DraftView, type MessageTemplate } from './draftsLogic.ts'

/**
 * Drafted release notes and stakeholder messages (REOS-188, D58). The AI only drafts: a person reviews each sentence beside the source record it cites, edits, and accepts or rejects; nothing is sent, published or
 * changed by the draft. A flagged sentence (no source, an unknown source, a figure that is not in the cited record, or one the model was unsure of) says why in words, and accepting a draft that still has
 * flags asks the person to confirm they have looked. Both the draft and the person's edit are kept on the audit trail (AI inventory and Audit history). Status is always a word; no checkboxes, no toggles.
 */
export function ReleaseDraftsPage({ me, trainId }: { me: Me; trainId?: string | null }) {
  const [trains, setTrains] = useState<StreamRow[] | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [train, setTrain] = useState<string>(trainId ?? '')
  const [kind, setKind] = useState('release-notes')
  const [templates, setTemplates] = useState<MessageTemplate[]>([])
  const [template, setTemplate] = useState('')
  const [drafts, setDrafts] = useState<DraftSummary[] | null>(null)
  const [openId, setOpenId] = useState<string | null>(null)
  const [problem, setProblem] = useState<string | null>(null)
  const { run, pending } = useAction()
  const canAsk = canAskForDraft(me.roles)

  const loadTrains = useCallback(() => { getStream().then(r => { setTrains(r); setError(null); setTrain(t => t || r[0]?.id || '') }).catch(e => setError(errMsg(e, 'Could not load the releases.'))) }, [])
  useEffect(() => { loadTrains() }, [loadTrains])
  const latest = useRef(0)   // only the answer to the latest request is shown: switching release or kind must not let a slower earlier answer replace it
  const reload = useCallback(() => {
    const mine = ++latest.current
    if (train && kind !== 'runbook') listDrafts(train).then(d => { if (mine === latest.current) setDrafts(d) }).catch(e => { if (mine === latest.current) setError(errMsg(e, 'Could not load the drafts.')) })
    else setDrafts([])
  }, [train, kind])
  useEffect(() => { setDrafts(null); reload() }, [reload])
  useEffect(() => {
    setTemplate(''); setTemplates([])
    if (train && kind === 'comms') listTemplates(train).then(t => { setTemplates(t); setTemplate(t[0]?.id ?? '') }).catch(e => setError(errMsg(e, 'Could not load the message templates.')))
  }, [train, kind])

  const heading = <PageHeading trail={['Release', 'Drafted notes and messages']} title="Drafted notes and messages" description="AI drafts, a person decides. Every sentence cites the record it comes from; anything it cannot support is flagged. Nothing is sent or published by a draft, and no status changes." />
  if (error && !trains) return <div className="os-page">{heading}<ErrorState what="the drafts" message={error} onRetry={loadTrains} /></div>
  if (!trains) return <div className="os-page">{heading}<LoadingState what="the drafts" /></div>
  if (trains.length === 0) return <div className="os-page">{heading}<EmptyState title="No releases yet">Drafts are written about a release.</EmptyState></div>

  const ask = () => run('Drafting…', async () => {
    setProblem(null)
    try {
      const d = await createDraft({ trainId: train, kind, templateId: kind === 'comms' ? template : undefined })
      announce('The draft is ready for review'); reload(); setOpenId(d.id)
    } catch (e) { setProblem(errMsg(e, 'The draft could not be made.')) }
  })

  return (
    <div className="os-page">
      {heading}
      <div className="mg-stack">
        {kind === 'runbook' && <Panel title="Choose a release" subtitle="A runbook and rollback plan is drafted for one release"><div className="dr-form">
          <Field label="Release"><SelectInput value={train} onChange={e => { setTrain(e.target.value); setOpenId(null) }} options={trains.map(t => ({ value: t.id, label: t.title }))} /></Field>
          <Field label="Draft"><SelectInput value={kind} onChange={e => { setKind(e.target.value); setOpenId(null) }} options={KINDS} /></Field></div></Panel>}
        {kind === 'runbook' && <RunbookDrafts me={me} trainId={train} canAsk={canAsk} />}
        {kind !== 'runbook' && <Panel title="New draft" subtitle="Reads the release's gates, runs, blockers and known issues; links carry the ticket key only">
          {!canAsk && <Notice tone="neutral" title="You can read drafts but not ask for one">Release Train Engineers and Release Managers ask for drafts. You can open any draft below.</Notice>}
          <div className="dr-form">
            <Field label="Release"><SelectInput value={train} onChange={e => { setTrain(e.target.value); setOpenId(null) }} options={trains.map(t => ({ value: t.id, label: t.title }))} /></Field>
            <Field label="Draft"><SelectInput value={kind} onChange={e => { setKind(e.target.value); setOpenId(null) }} options={KINDS} /></Field>
            {kind === 'comms' && (
              <Field label="Message template" hint="Gives the audience and tone; the draft states its facts itself, each with its source.">
                <SelectInput value={template} onChange={e => setTemplate(e.target.value)} disabled={templates.length === 0}
                  options={templates.length === 0 ? [{ value: '', label: 'This release has no message templates' }] : templates.map(t => ({ value: t.id, label: `${t.audience}: ${t.subjectLine}` }))} />
              </Field>
            )}
          </div>
          <Problem message={problem} />
          <div className="mg-actions">
            <Button variant="primary" disabled={!canAsk || !!pending || !train || (kind === 'comms' && !template)} onClick={ask}>Draft with AI</Button>
          </div>
        </Panel>}
        {kind !== 'runbook' && <Panel title="Drafts for this release" subtitle="Newest first. The audit trail keeps every draft and every edit.">
          {drafts === null ? <LoadingState what="the drafts" />
            : drafts.length === 0 ? <EmptyState title="No draft yet">Ask for one above.</EmptyState>
            : <ScrollRegion label="Drafts"><DataTable<DraftSummary> caption="Drafts" rows={drafts} rowKey={d => d.id} columns={columns} selectedKey={openId} onSelect={d => setOpenId(d.id)} /></ScrollRegion>}
        </Panel>}
      </div>
      {openId && kind !== 'runbook' && <DraftPanel id={openId} me={me} onClose={() => setOpenId(null)} onChanged={reload} />}
    </div>
  )
}

const columns: Column<DraftSummary>[] = [
  { key: 'at', header: 'When', cell: d => <Time at={d.requestedAt} date /> },
  { key: 'kind', header: 'Draft', cell: d => d.featureName },
  { key: 'decision', header: 'Review', cell: d => <StatusChip tone={decisionTone(d.decision)}>{decisionWord(d.decision)}</StatusChip> },
  { key: 'who', header: 'Asked by', cell: d => d.requestedBy?.name ?? 'The system' },
  { key: 'model', header: 'Model', cell: d => d.model ?? 'None', mono: true },
]

type Pending = { decision: 'Accepted' | 'Edited'; items: string[] } | null

/** What a person may do with the approved text besides copying it (REOS-192: put it in a review's summary box, where they still edit and save it through the review's own audited edit). */
export interface DraftUse { label: string; hint: string; run: (cleanText: string) => void }

/**
 * One draft for review, shared by release notes, stakeholder messages and review summaries. `api` says where to read and decide (default: /drafts); `label` is an always-visible statement that the text is AI-generated;
 * `use` adds one more action on approved text.
 */
export function DraftPanel({ id, me, onClose, onChanged, api = RELEASE_DRAFT_API, label, use }: { id: string; me: Me; onClose: () => void; onChanged: () => void; api?: DraftApi; label?: string; use?: DraftUse }) {
  const [d, setD] = useState<DraftView | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [problem, setProblem] = useState<string | null>(null)
  const [conflict, setConflict] = useState<ApiError | null>(null)
  const [editing, setEditing] = useState(false)
  const [text, setText] = useState('')
  const [rejecting, setRejecting] = useState(false)
  const [note, setNote] = useState('')
  const [confirm, setConfirm] = useState<Pending>(null)
  const [applying, setApplying] = useState<MessageTemplate | null>(null)
  const [applied, setApplied] = useState(false)
  const { run, pending } = useAction()
  const title = useRef<HTMLHeadingElement>(null)

  const load = useCallback(() => { setD(null); api.get(id).then(x => { setD(x); setError(null); setText(x.draftText ?? '') }).catch(e => setError(errMsg(e, 'Could not load the draft.'))) }, [id, api])
  useEffect(() => { load(); setEditing(false); setRejecting(false); setProblem(null); setConflict(null); setConfirm(null); setApplied(false) }, [load])
  useEffect(() => { if (d) title.current?.focus() }, [d?.id])   // eslint-disable-line react-hooks/exhaustive-deps

  const decide = (decision: 'Accepted' | 'Edited' | 'Rejected', acknowledgeFlags = false) => run('Saving…', async () => {
    if (!d) return
    setProblem(null); setConflict(null)
    try {
      const next = await api.decide(d.id, { decision, finalText: decision === 'Edited' ? text : undefined, note: decision === 'Rejected' ? note.trim() || undefined : undefined, acknowledgeFlags }, d.version)
      setD(next); setEditing(false); setRejecting(false); setConfirm(null); announce(`The draft was ${decisionWord(next.decision).toLowerCase()}`); onChanged()
    } catch (e) {
      const body = (e as ApiError).body as { guard?: string; items?: string[] } | null
      if (e instanceof ApiError && body?.guard === 'DraftFlagsOpen' && decision !== 'Rejected') setConfirm({ decision, items: body.items ?? [] })
      else if (isConflict(e)) setConflict(e as ApiError)
      else setProblem(errMsg(e))
    }
  })

  const prepareApply = () => run('Loading…', async () => {
    if (!d?.templateId) return
    try { setApplying(await getTemplate(d.templateId)) } catch (e) { setProblem(errMsg(e, 'Could not load the message.')) }
  })
  const apply = () => run('Saving…', async () => {
    if (!applying || !d?.cleanText) return
    try {
      await saveTemplate(applying.id, { audience: applying.audience, subjectLine: applying.subjectLine, markdownBody: d.cleanText }, applying.version)
      setApplying(null); setApplied(true); announce('The message text was replaced. Nothing was sent.')
    } catch (e) { setApplying(null); setProblem(errMsg(e, 'The message could not be changed.')) }
  })

  if (error) return <SidePanel title="Draft" closeLabel="Close the draft" onClose={onClose}><ErrorState what="the draft" message={error} onRetry={load} /></SidePanel>
  if (!d) return <SidePanel title="Draft" closeLabel="Close the draft" onClose={onClose}><LoadingState what="the draft" /></SidePanel>
  const decidable = canDecideDraft(d, me)
  const cited = new Map(d.sources.map(s => [s.key, s]))
  const approved = d.decision === 'Accepted' || d.decision === 'Edited'
  return (
    <>
      <SidePanel title={`${kindWord(d.kind)}: ${d.trainTitle ?? d.trainId}`} titleRef={title} subtitle={<>Asked <Time at={d.requestedAt} date /> by {d.requestedBy?.name ?? 'the system'}</>} closeLabel="Close the draft" onClose={onClose}
        meta={<StatusChip tone={decisionTone(d.decision)}>{decisionWord(d.decision)}</StatusChip>}>
        <div className="mg-stack">
          {label && <p className="mg-note" data-testid="ai-label"><strong>{label}</strong></p>}
          {!d.integrityOk && <Notice tone="danger" title="This record does not match its audit rows" live>Treat the draft as untrusted and tell the audit owner.</Notice>}
          {d.outcome !== 'Completed' || d.draftText === null
            ? <Notice tone="neutral" title="No draft was produced">{d.detail ?? 'The call produced no text.'}</Notice>
            : <>
                {d.stale && d.decision === 'Pending' && <Notice tone="warning" title="The release has changed since this draft was written" live>Accepting is blocked: draft it again from the current data, or reject this one. The checks below run against today's data.</Notice>}
                {d.kind !== 'pir' && !d.manifestConnected && <p className="mg-note">No GitHub manifest is connected, so this draft has no list of individual changes.</p>}
                <p className="dr-summary" aria-live="polite"><strong>{reviewSummary(d)}</strong></p>
                <SentenceList label="Draft sentences" sentences={d.sentences} sources={cited} />
              </>}
          {d.finalText !== null && (
            <>
              <Field label="Your edit, as it was approved"><textarea className="mg-input" readOnly rows={7} value={d.finalText} aria-label="Human edit" /></Field>
              <p className="mg-note">{d.finalFlaggedCount === 0 ? 'No sentence of the edit is flagged.' : `${d.finalFlaggedCount} sentence(s) of the edit are flagged; the approver confirmed them.`}</p>
            </>
          )}
          {d.decisionNote && <p className="mg-note">Note: {d.decisionNote}</p>}
          {d.decidedBy && d.decidedAt && <p className="mg-note">{decisionWord(d.decision)} by {d.decidedBy.name} at <Time at={d.decidedAt} date />. The decision is final; the draft and any edit stay on the audit trail.</p>}
          {approved && d.cleanText && (
            <div className="mg-stack">
              <Field label="Approved text without citations" hint="What you may paste into a message. Nothing has been sent."><textarea className="mg-input" readOnly rows={6} value={d.cleanText} aria-label="Approved text" /></Field>
              <div className="mg-actions">
                <Button onClick={() => { void navigator.clipboard?.writeText(d.cleanText ?? ''); announce('Copied') }}>Copy text</Button>
                {d.kind === 'comms' && d.templateId && <Button disabled={!!pending} onClick={prepareApply}>Use as message text</Button>}
                {use && <Button onClick={() => { use.run(d.cleanText ?? ''); announce(use.hint) }}>{use.label}</Button>}
              </div>
              {applied && <Notice tone="success" title="The message text was replaced" live>It was saved through the message editor and audited there. Nothing was sent: sending keeps its own rules.</Notice>}
            </div>
          )}
          {conflict && <ConflictNotice onUseTheirs={load} />}
          <Problem message={problem} />
          {decidable && d.draftText !== null && !editing && (
            <div className="mg-actions">
              <Button variant="primary" disabled={!!pending || (d.stale && d.decision === 'Pending')} onClick={() => decide('Accepted')}>Accept draft</Button>
              <Button disabled={!!pending || d.stale} onClick={() => setEditing(true)}>Edit and accept</Button>
              <Button disabled={!!pending} onClick={() => setRejecting(true)}>Reject draft</Button>
            </div>
          )}
          {decidable && editing && (
            <div className="mg-stack">
              <Field label="Your edit" hint="Keep each sentence's source in square brackets, like [Gate:…]. Both the draft and your edit are kept on the audit trail."><textarea className="mg-input" rows={10} value={text} onChange={e => setText(e.target.value)} /></Field>
              <div className="mg-actions">
                <Button variant="primary" disabled={!!pending || !text.trim() || text === d.draftText} onClick={() => decide('Edited')}>Save edit and accept</Button>
                <Button disabled={!!pending} onClick={() => { setEditing(false); setText(d.draftText ?? '') }}>Cancel edit</Button>
              </div>
            </div>
          )}
          {!decidable && d.decision === 'Pending' && <p className="mg-note">Only the person who asked for this draft, or an RTE or Release Manager, can decide it.</p>}
          <Panel title="Source records" subtitle={`${d.factsGiven} records were given to the model; the ones this draft cites come first`}>
            <ScrollRegion label="Source records"><DataTable<DraftSource> caption="Source records" rows={d.sources} rowKey={s => s.key} columns={sourceColumns} /></ScrollRegion>
          </Panel>
          <PropertyList items={[
            { label: 'Model', value: d.model ?? 'None', mono: true }, { label: 'Prompt version', value: d.promptVersion, mono: true }, { label: 'Matches the audit chain', value: d.integrityOk ? 'Yes' : 'No' },
          ]} />
        </div>
      </SidePanel>
      <ConfirmDialog open={confirm !== null} title="Some sentences are flagged" confirmLabel={confirm?.decision === 'Edited' ? 'I reviewed them: save edit' : 'I reviewed them: accept'} pendingLabel="Saving…" pending={!!pending}
        onCancel={() => setConfirm(null)} onConfirm={() => confirm && decide(confirm.decision, true)}>
        <p>These sentences are not fully supported by a cited record. Accept only if you have checked them. The audit trail records how many were flagged.</p>
        <ul className="dr-items">{(confirm?.items ?? []).map((i, n) => <li key={n}>{i}</li>)}</ul>
      </ConfirmDialog>
      <ConfirmDialog open={rejecting} title="Reject this draft?" confirmLabel="Reject draft" pendingLabel="Saving…" destructive pending={!!pending} onCancel={() => setRejecting(false)} onConfirm={() => decide('Rejected')}>
        <p>The draft is thrown away and the decision is final. It stays on the audit trail.</p>
        <Field label="Why (optional)"><textarea className="mg-input" rows={3} value={note} onChange={e => setNote(e.target.value)} maxLength={1000} /></Field>
      </ConfirmDialog>
      <ConfirmDialog open={applying !== null} title="Replace the message text?" confirmLabel="Replace message text" pendingLabel="Saving…" pending={!!pending} onCancel={() => setApplying(null)} onConfirm={apply}>
        <p>This replaces the body of the message for <strong>{applying?.audience}</strong> with the approved text. It sends nothing: a message is still sent the way it always is, and one that was already sent cannot be changed.</p>
      </ConfirmDialog>
    </>
  )
}

function SentenceList({ label, sentences, sources }: { label: string; sentences: DraftSentence[]; sources: Map<string, DraftSource> }) {
  return (
    <ol className="dr-sentences" aria-label={label}>
      {sentences.map(s => s.heading
        ? <li key={s.index} className="dr-heading"><h3>{s.text}</h3></li>
        : (
          <li key={s.index} className={s.flags.length > 0 ? 'dr-sentence dr-flagged' : 'dr-sentence'}>
            <p>{s.text}</p>
            <div className="dr-marks">
              {s.citations.map(c => <StatusChip key={c.key} tone={c.known ? 'neutral' : 'danger'}>{c.known ? `Source: ${keyText(c.key)}` : `Unknown source: ${keyText(c.key)}`}</StatusChip>)}
              {s.flags.map(f => <StatusChip key={f.code + f.message} tone="warning">{flagWord(f.code)}</StatusChip>)}
            </div>
            {s.flags.length > 0 && <ul className="dr-why">{s.flags.map(f => <li key={f.code + f.message}>{f.message}</li>)}</ul>}
            {s.citations.filter(c => c.known).map(c => sources.get(c.key) && <p key={c.key} className="dr-quote"><span className="os-muted">{keyText(c.key)}: </span>{sources.get(c.key)!.text}</p>)}
          </li>
        ))}
    </ol>
  )
}

const sourceColumns: Column<DraftSource>[] = [
  { key: 'kind', header: 'Record', cell: s => keyText(s.key), mono: true },
  { key: 'text', header: 'What the model was shown', cell: s => s.text },
  { key: 'cited', header: 'Cited', cell: s => (s.cited ? 'Yes' : 'No') },
]
