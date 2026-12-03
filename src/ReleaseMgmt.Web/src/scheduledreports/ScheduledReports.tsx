import { useCallback, useEffect, useRef, useState } from 'react'
import { Eye, Plus, Send, SendHorizontal } from 'lucide-react'
import { ApiError, get, type Me, type UserRow } from '../api.ts'
import { announce } from '../announce.tsx'
import { errMsg } from '../format.ts'
import { isConflict } from '../Conflict.tsx'
import { useAction } from '../useAction.ts'
import { Button, ConfirmDialog, DataTable, DisabledAction, EmptyState, ErrorState, LoadingState, MetricCard, NoPermissionState, Notice, Panel, PropertyList, StatusChip, Time, TwoLine, type Column } from '../ui'
import { Field, Problem, SelectInput, TextInput, When } from '../mgmt/forms.tsx'
import '../mgmt/mgmt.css'
import '../tokens/tokens.css'
import './scheduledreports.css'
import { activate, addRecipient, attachmentUrl, createSchedule, getCatalog, getPreview, getSchedule, getSend, listSchedules, listSends, pause, removeRecipient, sendNow, sendTest, takeOver, updateSchedule } from './scheduleApi.ts'
import {
  DAYS, DAYS_OF_MONTH, FILTER_HINT, FORMATS, FREQUENCIES, KIND_WORDS, NO_URL, OFF_EMAIL, OWNER_NOTE, addExternalImpact, bytesWords, draftOf, emptyDraft, isDirty, knownZones, pauseImpact, recipientState, removeImpact, scheduleBody,
  scheduleState, sendNowImpact, sendState, switchOnImpact, takeOverImpact, testImpact, whoGetsIt,
  type CatalogReport, type Detail, type Draft, type Overview, type Preview, type Recipient, type Schedule, type SendCopy, type SendRow,
} from './scheduleLogic.ts'

/**
 * Scheduled reports (REOS-217, D61), a tab of Integrations. RTE and Release Manager only (the API's Admin policy). Any report of the Export catalogue can be sent on a schedule (weekly, monthly or once) as HTML in the email, or as a PDF or CSV attachment,
 * to people of the workspace and outside addresses. A schedule is off until its owner switches it on (a button that asks first and says who gets it); the report is built with the owner's access, never wider. A preview shows exactly what is sent;
 * "Send me a test" and "Send now" each ask first (Send now says how many people get it, and how many of them are outside addresses); the send log keeps a copy of every send with its SHA-256. If email is off the screen says so and offers no send.
 * Every state is words beside the dot; no checkbox or switch.
 */
const WHO = 'Release Train Engineers and Release Managers'
type Confirm = { kind: 'on' } | { kind: 'pause' } | { kind: 'now' } | { kind: 'test' } | { kind: 'takeover' } | { kind: 'remove'; row: Recipient } | { kind: 'external'; address: string } | null

export function ScheduledReports({ me }: { me: Me }) {
  const [overview, setOverview] = useState<Overview | null>(null)
  const [catalog, setCatalog] = useState<CatalogReport[]>([])
  const [users, setUsers] = useState<UserRow[]>([])
  const [error, setError] = useState<string | null>(null)
  const [denied, setDenied] = useState(false)
  const [problem, setProblem] = useState<string | null>(null)
  const [selected, setSelected] = useState<string | null>(null)
  const [detail, setDetail] = useState<Detail | null>(null)
  const [draft, setDraft] = useState<Draft | null>(null)
  const [creating, setCreating] = useState<Draft | null>(null)
  const [preview, setPreview] = useState<Preview | null>(null)
  const [previewProblem, setPreviewProblem] = useState<string | null>(null)
  const [sends, setSends] = useState<SendRow[]>([])
  const [copy, setCopy] = useState<SendCopy | null>(null)
  const [person, setPerson] = useState('')
  const [address, setAddress] = useState('')
  const [confirm, setConfirm] = useState<Confirm>(null)
  const { run, pending } = useAction()
  const busy = pending !== null

  const loadOverview = useCallback(() => listSchedules().then(o => { setOverview(o); setError(null) })
    .catch(e => { if (e instanceof ApiError && e.status === 403) setDenied(true); else setError(errMsg(e, 'Could not load the scheduled reports.')) }), [])
  const selectedRef = useRef<string | null>(null)
  const loadDetail = useCallback((id: string) => Promise.all([getSchedule(id), listSends(id)]).then(([d, s]) => {
    setDetail(d); setSends(s.sends)
    setDraft(cur => (cur && isDirty(d.schedule, cur) && selectedRef.current === id ? cur : draftOf(d.schedule)))   // an edit in progress is kept when the same schedule reloads
  }).catch(e => setProblem(errMsg(e, 'Could not load the schedule.'))), [])
  const choose = (id: string | null) => { selectedRef.current = id; setPreview(null); setPreviewProblem(null); setCopy(null); if (!id) { setDetail(null); setDraft(null); setSends([]) } setSelected(id) }
  useEffect(() => { void loadOverview(); getCatalog().then(setCatalog).catch(() => setCatalog([])) }, [loadOverview])
  useEffect(() => { get<UserRow[]>('/api/v1/users').then(u => setUsers(u.filter(x => x.isActive))).catch(() => setUsers([])) }, [])
  useEffect(() => { if (selected) void loadDetail(selected) }, [selected, loadDetail])

  const refreshPreview = useCallback((id: string) => getPreview(id).then(p => { setPreview(p); setPreviewProblem(null) }).catch(e => { setPreview(null); setPreviewProblem(errMsg(e, 'The preview could not be built.')) }), [])
  useEffect(() => { if (detail && detail.schedule.ownedByViewer) void refreshPreview(detail.schedule.id) }, [detail?.schedule.version, detail?.recipients.length, detail?.schedule.id, detail?.schedule.ownedByViewer, refreshPreview])   // eslint-disable-line react-hooks/exhaustive-deps

  const fail = (e: unknown) => { setProblem(isConflict(e) ? 'Someone else changed this. It has been reloaded; try again.' : errMsg(e)); if (isConflict(e)) { void loadOverview(); if (selected) void loadDetail(selected) } }
  const reload = async () => { await loadOverview(); if (selected) await loadDetail(selected) }

  if (denied) return <NoPermissionState what="manage scheduled reports" who={WHO} />
  if (error) return <ErrorState what="The scheduled reports" message={error} onRetry={() => void loadOverview()} />
  if (!overview) return <LoadingState what="the scheduled reports" />

  const { schedules, status } = overview
  const zones = knownZones()
  const defaultZone = Intl.DateTimeFormat().resolvedOptions().timeZone || 'UTC'
  const s = detail?.schedule ?? null
  const mine = users.find(u => u.id === me.id)
  const report = (key: string) => catalog.find(r => r.key === key)

  const create = () => creating && run('Saving…', async () => {
    setProblem(null)
    const { body, error: bad } = scheduleBody(creating)
    if (bad) { setProblem(bad); return }
    try { const made = await createSchedule(body); announce(`Schedule “${made.name}” made. It is off until you switch it on.`); setCreating(null); await loadOverview(); choose(made.id) } catch (e) { fail(e) }
  })
  const save = () => s && draft && run('Saving…', async () => {
    setProblem(null)
    const { body, error: bad } = scheduleBody(draft)
    if (bad) { setProblem(bad); return }
    try { await updateSchedule(s.id, body, s.version); announce('Schedule saved.'); await reload() } catch (e) { fail(e) }
  })
  const act = (label: string, fn: () => Promise<unknown>, done: string) => run(label, async () => {
    setProblem(null)
    try { await fn(); setConfirm(null); announce(done); await reload() } catch (e) { setConfirm(null); fail(e) }
  })
  const add = (body: { userId?: string; address?: string }) => s && run('Adding…', async () => {
    setProblem(null)
    try { await addRecipient(s.id, body); setPerson(''); setAddress(''); setConfirm(null); announce('Recipient added.'); await reload() } catch (e) { setConfirm(null); fail(e) }
  })
  const send = (kind: 'now' | 'test') => s && run('Sending…', async () => {
    setProblem(null)
    try {
      const r = await (kind === 'now' ? sendNow(s.id) : sendTest(s.id))
      setConfirm(null)
      const st = sendState(r)
      announce(kind === 'now' ? `Report: ${st.word.toLowerCase()}. ${st.detail}.` : 'A test was queued to you.')
      await reload()
    } catch (e) { setConfirm(null); fail(e) }
  })
  const showCopy = (r: SendRow) => run('Loading…', async () => { try { setCopy(await getSend(r.id)) } catch (e) { fail(e) } })

  const disabledSend = status.cannotSendBecause ?? 'The report cannot be sent right now.'
  const next = schedules.map(x => x.nextFireAt).filter((x): x is string => !!x).sort()[0] ?? null
  const columns: Column<Schedule>[] = [
    { key: 'name', header: 'Schedule', cell: x => <TwoLine primary={x.name} secondary={x.reportTitle} /> },
    { key: 'what', header: 'Format', cell: x => `${x.format === 'Html' ? 'In the email' : x.format.toUpperCase() + ' attachment'}` },
    { key: 'when', header: 'When', cell: x => x.when },
    { key: 'owner', header: 'Owner', cell: x => <TwoLine primary={x.ownerName} secondary={x.ownedByViewer ? 'You' : undefined} /> },
    { key: 'state', header: 'State', cell: x => { const st = scheduleState(x); return <TwoLine primary={<StatusChip tone={st.tone}>{st.word}</StatusChip>} secondary={x.status === 'Paused' ? st.detail : undefined} /> } },
    { key: 'next', header: 'Next send', cell: x => (x.nextFireAt ? <Time at={x.nextFireAt} /> : 'None') },
    { key: 'to', header: 'To', cell: x => whoGetsIt(x.activeRecipientCount, x.externalRecipientCount) },
    { key: 'open', header: '', cell: x => <Button disabled={busy} onClick={() => { setProblem(null); setCreating(null); choose(x.id) }}>{`Open ${x.name}`}</Button> },
  ]
  const recipientColumns: Column<Recipient>[] = [
    { key: 'name', header: 'Recipient', cell: r => <TwoLine primary={r.name} secondary={r.kind === 'Internal' ? r.address : 'Outside address'} /> },
    { key: 'kind', header: 'Kind', cell: r => (r.kind === 'Internal' ? 'Person in this workspace' : 'Outside address') },
    { key: 'state', header: 'State', cell: r => { const st = recipientState(r); return <TwoLine primary={<StatusChip tone={st.tone}>{st.word}</StatusChip>} secondary={r.unsubscribedAt ? <>Since <When iso={r.unsubscribedAt} /></> : undefined} /> } },
    { key: 'act', header: '', cell: r => <Button disabled={busy} onClick={() => setConfirm({ kind: 'remove', row: r })}>{`Remove ${r.name}`}</Button> },
  ]
  const logColumns: Column<SendRow>[] = [
    { key: 'time', header: 'Started', cell: r => <When iso={r.createdAt} /> },
    { key: 'kind', header: 'How', cell: r => KIND_WORDS[r.kind] ?? r.kind },
    { key: 'status', header: 'Result', cell: r => { const st = sendState(r); return <TwoLine primary={<StatusChip tone={st.tone}>{st.word}</StatusChip>} secondary={st.detail} /> } },
    { key: 'rows', header: 'Rows', cell: r => (r.rowCount === null ? 'Not built yet' : String(r.rowCount)) },
    { key: 'to', header: 'To', cell: r => (r.recipientCount === null ? 'Not built yet' : `${r.recipientCount} ${r.recipientCount === 1 ? 'recipient' : 'recipients'}`) },
    { key: 'why', header: 'Note', cell: r => <TwoLine primary={r.lastError ?? 'None'} secondary={r.attachmentName ? `${r.attachmentName} (${bytesWords(r.attachmentSize ?? 0)})` : undefined} /> },
    { key: 'copy', header: '', cell: r => (r.bodyHash ? <Button disabled={busy} onClick={() => void showCopy(r)}>{`Show copy of ${r.createdAt.slice(0, 16).replace('T', ' ')}`}</Button> : null) },
  ]

  const form = (d: Draft, set: (d: Draft) => void, fixedReport: boolean) => {
    const rep = report(d.reportKey)
    return (
      <div className="sr-form">
        <Field label="Name"><TextInput maxLength={100} value={d.name} onChange={e => set({ ...d, name: e.target.value })} /></Field>
        <Field label="Report" hint={fixedReport ? 'A schedule keeps its report. Make a new schedule for another.' : 'Any report of the Export menu'}>
          <SelectInput disabled={fixedReport} value={d.reportKey} onChange={e => set({ ...d, reportKey: e.target.value, section: '' })} options={[{ value: '', label: 'Choose a report' }, ...catalog.map(r => ({ value: r.key, label: r.title }))]} />
        </Field>
        <Field label="Format" hint="The attachment may not be larger than the limit set on this host"><SelectInput value={d.format} onChange={e => set({ ...d, format: e.target.value as Draft['format'] })} options={FORMATS} /></Field>
        {d.format === 'Csv' && (rep?.sections.length ?? 0) > 1 &&
          <Field label="Table" hint="A CSV holds one table of the report"><SelectInput value={d.section} onChange={e => set({ ...d, section: e.target.value })} options={[{ value: '', label: `${rep?.sections[0]?.title ?? 'First table'} (the first)` }, ...(rep?.sections.slice(1) ?? []).map(x => ({ value: x.key, label: x.title }))]} /></Field>}
        <Field label="How often"><SelectInput value={d.frequency} onChange={e => set({ ...d, frequency: e.target.value as Draft['frequency'] })} options={FREQUENCIES} /></Field>
        {d.frequency === 'Weekly' && <Field label="Day of the week"><SelectInput value={d.weekDay} onChange={e => set({ ...d, weekDay: e.target.value })} options={DAYS} /></Field>}
        {d.frequency === 'Monthly' && <Field label="Day of the month" hint="1 to 28, so every month has it"><SelectInput value={d.dayOfMonth} onChange={e => set({ ...d, dayOfMonth: e.target.value })} options={DAYS_OF_MONTH} /></Field>}
        {d.frequency === 'Once' && <Field label="Day" hint="The calendar day in the time zone below"><TextInput type="date" value={d.runOn} onChange={e => set({ ...d, runOn: e.target.value })} /></Field>}
        <Field label="Time" hint="24-hour clock, in the time zone below"><TextInput type="time" value={d.sendTime} onChange={e => set({ ...d, sendTime: e.target.value })} /></Field>
        <Field label="Time zone" hint="A zone name such as America/Chicago or Europe/London. Times in the mail are UTC with this zone beside them.">
          <TextInput list="sr-zones" value={d.zoneId} autoComplete="off" onChange={e => set({ ...d, zoneId: e.target.value })} />
          <datalist id="sr-zones">{zones.map(z => <option key={z} value={z} />)}</datalist>
        </Field>
        <Field label="Subject" hint="The date is added: “Gate status (2026-12-07)”."><TextInput maxLength={150} value={d.subject} onChange={e => set({ ...d, subject: e.target.value })} /></Field>
        <div className="wide"><Field label="Filters" hint={FILTER_HINT}><textarea className="mg-input" rows={4} value={d.filters} onChange={e => set({ ...d, filters: e.target.value })} /></Field></div>
      </div>
    )
  }

  const st = s ? scheduleState(s) : null
  const dirty = s && draft ? isDirty(s, draft) : false
  const isOwner = !!s?.ownedByViewer
  const canSwitchOn = !!s && s.status !== 'Active' && s.status !== 'Completed'

  return (
    <div className="sr-page">
      {!status.emailEnabled && <Notice tone="warning" title="Email delivery is off">{OFF_EMAIL}</Notice>}
      {status.emailEnabled && !status.publicUrlSet && <Notice tone="warning" title="The public address is not set">{NO_URL}</Notice>}
      {problem && <Problem message={problem} />}
      <div className="sr-metrics">
        <MetricCard label="Schedules" value={schedules.length} detail={`${schedules.filter(x => x.status === 'Active').length} on, ${schedules.filter(x => x.status === 'Paused').length} paused`} tone="neutral" />
        <MetricCard label="Next send" value={next ? <Time at={next} /> : 'None'} detail={next ? 'The earliest of the schedules that are on' : 'No schedule is on'} tone="neutral" />
        <MetricCard label="Attachment limit" value={bytesWords(status.maxAttachmentBytes)} detail="A larger file is not sent; the failure is raised on Sync health" tone="neutral" />
      </div>

      <Panel title="Scheduled reports" subtitle="Any report of the Export menu, sent on a schedule. A schedule is off until you switch it on."
        meta={<Button variant="primary" icon={Plus} disabled={busy} onClick={() => { setProblem(null); choose(null); setCreating(emptyDraft(defaultZone)) }}>New schedule</Button>}>
        {schedules.length === 0
          ? <EmptyState title="No scheduled reports yet">Make a schedule to send a report by email every week or month, or once. Nothing is sent until you switch it on.</EmptyState>
          : <div className="mg-tablewrap"><DataTable caption="Scheduled reports" columns={columns} rows={schedules} rowKey={x => x.id} empty="None." /></div>}
      </Panel>

      {creating && (
        <Panel title="New schedule" subtitle="It is made off. You are its owner: the report is built with your access.">
          <div className="mg-stack">
            {form(creating, setCreating, false)}
            <div className="sr-actions">
              <Button variant="primary" disabled={busy || creating.name.trim() === '' || creating.reportKey === ''} onClick={() => void create()}>Save schedule</Button>
              <Button disabled={busy} onClick={() => setCreating(null)}>Cancel</Button>
            </div>
          </div>
        </Panel>
      )}

      {s && st && draft && detail && (
        <>
          <Panel title={s.name} subtitle={`${s.reportTitle}. ${s.when}.`} meta={<StatusChip tone={st.tone}>{st.word}</StatusChip>}>
            <div className="mg-stack">
              {s.status === 'Paused' && <Notice tone="warning" title="Paused">{s.pauseReason}</Notice>}
              {!isOwner && <Notice tone="info" title={`Owned by ${s.ownerName}`}>{OWNER_NOTE} Only the owner can preview, send, test or switch it on; you can pause it, change its recipients or take it over.</Notice>}
              {form(draft, setDraft, true)}
              <PropertyList items={[
                { label: 'Owner', value: `${s.ownerName}${isOwner ? ' (you)' : ''}: ${OWNER_NOTE}` },
                { label: 'Next send', value: s.nextFireAt ? <Time at={s.nextFireAt} /> : 'None planned' },
                { label: 'Goes to', value: whoGetsIt(s.activeRecipientCount, s.externalRecipientCount) },
              ]} />
              <div className="sr-actions">
                <Button variant="primary" disabled={busy || !dirty || s.status === 'Completed'} onClick={() => void save()}>Save changes</Button>
                {s.status === 'Active' && <Button disabled={busy || dirty} onClick={() => setConfirm({ kind: 'pause' })}>Pause this schedule</Button>}
                {canSwitchOn && (!isOwner ? <DisabledAction reason="Only the owner can switch it on: the report is built with their access. Take it over first.">Switch it on</DisabledAction>
                  : dirty ? <DisabledAction reason="Save your changes first.">Switch it on</DisabledAction>
                  : !status.emailEnabled ? <DisabledAction reason="Email delivery is off on this host.">Switch it on</DisabledAction>
                  : !status.publicUrlSet ? <DisabledAction reason="App:PublicBaseUrl is not set.">Switch it on</DisabledAction>
                  : s.activeRecipientCount === 0 ? <DisabledAction reason="Add a recipient first.">Switch it on</DisabledAction>
                  : <Button disabled={busy} onClick={() => setConfirm({ kind: 'on' })}>{s.status === 'Paused' ? 'Switch it on again' : 'Switch it on'}</Button>)}
                {!isOwner && s.status !== 'Completed' && <Button disabled={busy} onClick={() => setConfirm({ kind: 'takeover' })}>Take over this schedule</Button>}
                <Button disabled={busy} onClick={() => { choose(null); setProblem(null) }}>Close</Button>
              </div>
            </div>
          </Panel>

          <Panel title="Recipients" subtitle="People in this workspace who may read the report, and outside addresses. Every copy has its own unsubscribe link.">
            <div className="mg-stack">
              <div className="sr-inline">
                <Field label="Add a person of this workspace"><SelectInput value={person} onChange={e => setPerson(e.target.value)} options={[{ value: '', label: 'Choose a person' }, ...users.filter(u => !detail.recipients.some(r => r.userId === u.id)).map(u => ({ value: u.id, label: `${u.displayName} (${u.email})` }))]} /></Field>
                <Button disabled={busy || person === '' || s.status === 'Completed'} onClick={() => void add({ userId: person })}>Add person</Button>
              </div>
              <div className="sr-inline">
                <Field label="Add an outside address" hint="For someone who is not a user, such as a board member. You are asked to confirm."><TextInput type="email" autoComplete="off" value={address} onChange={e => setAddress(e.target.value)} /></Field>
                <Button disabled={busy || address.trim() === '' || s.status === 'Completed'} onClick={() => setConfirm({ kind: 'external', address: address.trim() })}>Add address</Button>
              </div>
              {detail.recipients.length === 0
                ? <EmptyState title="No recipients yet">Add the people who should get this report. The schedule cannot be switched on without one.</EmptyState>
                : <div className="mg-tablewrap"><DataTable caption="Recipients of this schedule" columns={recipientColumns} rows={detail.recipients} rowKey={r => r.id} empty="None." /></div>}
            </div>
          </Panel>

          <Panel title="Preview" subtitle="Exactly what would be sent if you sent it now, built from live data with the owner's access. The unsubscribe link is a placeholder here; each recipient's own is in their copy."
            meta={isOwner ? <Button icon={Eye} disabled={busy} onClick={() => void refreshPreview(s.id)}>Refresh preview</Button> : null}>
            <div className="mg-stack">
              {!isOwner && <Notice tone="info" title="Only the owner previews">The report is the owner's view of the data. Take the schedule over to preview it as yourself.</Notice>}
              {previewProblem && <Problem message={previewProblem} />}
              {preview && isOwner && (
                <>
                  {preview.nothingToReport && <Notice tone="info" title="This report has no rows">On the schedule and with Send now nothing is mailed when there are no rows, and the log records it. A test to yourself is still sent so you can see it.</Notice>}
                  <PropertyList items={[
                    { label: 'Subject', value: preview.subject },
                    { label: 'Rows', value: String(preview.rowCount) },
                    ...(preview.attachmentName ? [{ label: 'Attachment', value: `${preview.attachmentName} (${bytesWords(preview.attachmentSize ?? 0)})` }, { label: 'Attachment SHA-256', value: <span className="sr-hash">{preview.attachmentSha256}</span> }] : []),
                    { label: 'Built', value: <Time at={preview.generatedAt} /> },
                    { label: 'SHA-256 of the mail', value: <span className="sr-hash">{preview.bodyHash}</span> },
                  ]} />
                  <iframe className="sr-frame" title="Report preview" sandbox="allow-same-origin" srcDoc={preview.html} />
                  <details><summary>Plain-text version</summary><pre className="mg-preview">{preview.text}</pre></details>
                </>
              )}
              <div className="sr-actions">
                {!isOwner ? <DisabledAction icon={Send} reason="Only the owner can send a test.">Send me a test</DisabledAction>
                  : status.canSend ? <Button icon={Send} disabled={busy} onClick={() => setConfirm({ kind: 'test' })}>Send me a test</Button> : <DisabledAction icon={Send} reason={disabledSend}>Send me a test</DisabledAction>}
                {!isOwner ? <DisabledAction icon={SendHorizontal} reason="Only the owner can send it.">Send now</DisabledAction>
                  : status.canSend && s.activeRecipientCount > 0 ? <Button variant="primary" icon={SendHorizontal} disabled={busy} onClick={() => setConfirm({ kind: 'now' })}>Send now</Button>
                  : <DisabledAction icon={SendHorizontal} reason={status.canSend ? 'Add a recipient first.' : disabledSend}>Send now</DisabledAction>}
              </div>
            </div>
          </Panel>

          <Panel title="Send log" subtitle="Every send of this schedule, with what happened to each copy. A copy of each is kept, with the SHA-256 of what was sent." meta={`${sends.length} ${sends.length === 1 ? 'send' : 'sends'}`}>
            <div className="mg-stack">
              {sends.length === 0
                ? <EmptyState title="Nothing sent yet">A send appears here when one is built: on the schedule, with Send now or as a test.</EmptyState>
                : <div className="mg-tablewrap"><DataTable caption="Sends of this schedule" columns={logColumns} rows={sends} rowKey={r => r.id} empty="None." /></div>}
              {copy?.html && (
                <>
                  <h3 className="mg-subhead">Copy of the send started {copy.send.createdAt.slice(0, 16).replace('T', ' ')} UTC</h3>
                  <PropertyList items={[
                    { label: 'Subject', value: copy.subject ?? '' }, { label: 'SHA-256', value: <span className="sr-hash">{copy.send.bodyHash}</span> }, { label: 'Period', value: copy.send.periodKey },
                    ...(copy.send.attachmentName ? [{ label: 'Attachment', value: <a href={attachmentUrl(copy.send.id)}>{`${copy.send.attachmentName} (${bytesWords(copy.send.attachmentSize ?? 0)})`}</a> }] : []),
                  ]} />
                  <iframe className="sr-frame" title="Stored copy of a sent report" sandbox="allow-same-origin" srcDoc={copy.html} />
                </>
              )}
            </div>
          </Panel>

          <ConfirmDialog open={confirm?.kind === 'on'} title={`Switch “${s.name}” on for ${whoGetsIt(s.activeRecipientCount, s.externalRecipientCount)}?`} confirmLabel="Switch on" pendingLabel="Switching on…" pending={busy}
            onConfirm={() => void act('Switching on…', () => activate(s.id, s.version), `“${s.name}” is on.`)} onCancel={() => setConfirm(null)}>{switchOnImpact(s, s.nextFireAt)}</ConfirmDialog>
          <ConfirmDialog open={confirm?.kind === 'pause'} title={`Pause “${s.name}”?`} confirmLabel="Pause" pendingLabel="Pausing…" pending={busy}
            onConfirm={() => void act('Pausing…', () => pause(s.id, 'Paused by a person.', s.version), `“${s.name}” is paused.`)} onCancel={() => setConfirm(null)}>{pauseImpact}</ConfirmDialog>
          <ConfirmDialog open={confirm?.kind === 'now'} title={`Send “${s.name}” now to ${whoGetsIt(s.activeRecipientCount, s.externalRecipientCount)}?`} confirmLabel={`Send to ${s.activeRecipientCount}`} pendingLabel="Sending…" pending={busy}
            onConfirm={() => void send('now')} onCancel={() => setConfirm(null)}>{sendNowImpact(s)}</ConfirmDialog>
          <ConfirmDialog open={confirm?.kind === 'test'} title="Send yourself a test?" confirmLabel="Send me a test" pendingLabel="Sending…" pending={busy} onConfirm={() => void send('test')} onCancel={() => setConfirm(null)}>{testImpact(mine?.email ?? me.email)}</ConfirmDialog>
          <ConfirmDialog open={confirm?.kind === 'takeover'} title={`Take over “${s.name}”?`} confirmLabel="Take over" pendingLabel="Taking over…" pending={busy}
            onConfirm={() => void act('Taking over…', () => takeOver(s.id, s.version), `You now own “${s.name}”.`)} onCancel={() => setConfirm(null)}>{takeOverImpact(s.ownerName)}</ConfirmDialog>
          <ConfirmDialog open={confirm?.kind === 'external'} title={`Add ${confirm?.kind === 'external' ? confirm.address : ''} as an outside recipient?`} confirmLabel="Add outside recipient" pendingLabel="Adding…" pending={busy}
            onConfirm={() => confirm?.kind === 'external' && void add({ address: confirm.address })} onCancel={() => setConfirm(null)}>{confirm?.kind === 'external' ? addExternalImpact(confirm.address) : ''}</ConfirmDialog>
          <ConfirmDialog open={confirm?.kind === 'remove'} title={`Remove ${confirm?.kind === 'remove' ? confirm.row.name : ''}?`} confirmLabel="Remove recipient" pendingLabel="Removing…" destructive pending={busy}
            onConfirm={() => confirm?.kind === 'remove' && void act('Removing…', () => removeRecipient(s.id, confirm.row.id, confirm.row.version), `${confirm.row.name} removed.`)} onCancel={() => setConfirm(null)}>{confirm?.kind === 'remove' ? removeImpact(confirm.row.name) : ''}</ConfirmDialog>
        </>
      )}
    </div>
  )
}
