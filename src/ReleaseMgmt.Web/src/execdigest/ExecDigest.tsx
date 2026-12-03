import { useCallback, useEffect, useState } from 'react'
import { Eye, Send, SendHorizontal } from 'lucide-react'
import { ApiError, get, type Me, type UserRow } from '../api.ts'
import { announce } from '../announce.tsx'
import { errMsg } from '../format.ts'
import { isConflict } from '../Conflict.tsx'
import { useAction } from '../useAction.ts'
import { Button, ConfirmDialog, DataTable, DisabledAction, EmptyState, ErrorState, LoadingState, MetricCard, NoPermissionState, Notice, Panel, PropertyList, StatusChip, Time, TwoLine, type Column } from '../ui'
import { Field, Problem, SelectInput, TextInput, When } from '../mgmt/forms.tsx'
import '../mgmt/mgmt.css'
import '../tokens/tokens.css'
import './execdigest.css'
import { addRecipient, getDigest, getPreview, getSend, listSends, removeRecipient, saveSettings, sendNow, sendTest, setEnabled } from './digestApi.ts'
import {
  DAYS, KIND_WORDS, NOTHING_WORDS, NO_URL, OFF_EMAIL, SCOPES, SCOPE_NOTE, draftOf, isDirty, knownZones, recipientState, removeImpact, scheduleWords, sendNowImpact, sendState, settingsBody, switchOffImpact, switchOnImpact, testImpact,
  type Draft, type DigestOverview, type DigestPreview, type DigestRecipient, type DigestSend, type DigestSendCopy,
} from './digestLogic.ts'

/**
 * Executive digest (REOS-214, D61), a tab of Integrations. RTE and Release Manager only (the API's Admin policy). Settings (the schedule, the scope, the subject), the opt-in (a button that asks first, never a switch), the recipients
 * (people of the workspace and outside addresses), a preview that renders exactly what is sent, "Send me a test" and "Send now" (each asks first; Send now says how many people get it), and the log of sends with the stored copy.
 * If email delivery is off or the public address is not set the screen says so in words and offers no send. Every state is words beside the dot; no checkbox or switch.
 */
const WHO = 'Release Train Engineers and Release Managers'
type Confirm = { kind: 'on' } | { kind: 'off' } | { kind: 'now' } | { kind: 'test' } | { kind: 'remove'; row: DigestRecipient } | null

export function ExecDigest({ me }: { me: Me }) {
  const [data, setData] = useState<DigestOverview | null>(null)
  const [sends, setSends] = useState<DigestSend[] | null>(null)
  const [users, setUsers] = useState<UserRow[]>([])
  const [error, setError] = useState<string | null>(null)
  const [denied, setDenied] = useState(false)
  const [problem, setProblem] = useState<string | null>(null)
  const [draft, setDraft] = useState<Draft | null>(null)
  const [preview, setPreview] = useState<DigestPreview | null>(null)
  const [previewProblem, setPreviewProblem] = useState<string | null>(null)
  const [copy, setCopy] = useState<DigestSendCopy | null>(null)
  const [person, setPerson] = useState('')
  const [address, setAddress] = useState('')
  const [confirm, setConfirm] = useState<Confirm>(null)
  const { run, pending } = useAction()
  const busy = pending !== null

  const load = useCallback(() => Promise.all([getDigest(), listSends()]).then(([d, s]) => {
    setData(d); setSends(s.sends); setError(null)
    setDraft(cur => (cur && isDirty(d.settings, cur) ? cur : draftOf(d.settings)))
  }).catch(e => { if (e instanceof ApiError && e.status === 403) setDenied(true); else setError(errMsg(e, 'Could not load the executive digest.')) }), [])
  useEffect(() => { void load() }, [load])
  useEffect(() => { get<UserRow[]>('/api/v1/users').then(u => setUsers(u.filter(x => x.isActive))).catch(() => setUsers([])) }, [])

  const refreshPreview = useCallback(() => getPreview().then(p => { setPreview(p); setPreviewProblem(null) }).catch(e => { setPreview(null); setPreviewProblem(errMsg(e, 'The preview could not be built.')) }), [])
  useEffect(() => { if (data) void refreshPreview() }, [data?.settings.version, data?.recipients.length, refreshPreview])   // eslint-disable-line react-hooks/exhaustive-deps

  const fail = (e: unknown) => { setProblem(isConflict(e) ? 'Someone else changed this. It has been reloaded; try again.' : errMsg(e)); if (isConflict(e)) void load() }

  if (denied) return <NoPermissionState what="manage the executive digest" who={WHO} />
  if (error) return <ErrorState what="The executive digest" message={error} onRetry={() => void load()} />
  if (!data || !sends || !draft) return <LoadingState what="the executive digest" />

  const { settings, recipients, status } = data
  const dirty = isDirty(settings, draft)
  const zones = knownZones()
  const mine = users.find(u => u.id === me.id)
  const existing = new Set(recipients.map(r => r.userId))
  const pickable = users.filter(u => !existing.has(u.id))
  const nextUtc = settings.nextFireAt

  const save = () => run('Saving…', async () => {
    setProblem(null)
    try { await saveSettings(settingsBody(draft), settings.version); announce('Digest settings saved.'); await load() } catch (e) { fail(e) }
  })
  const toggle = (on: boolean) => run(on ? 'Switching on…' : 'Switching off…', async () => {
    setProblem(null)
    try { await setEnabled(on, settings.version ?? 0); setConfirm(null); announce(on ? 'The weekly digest is on.' : 'The weekly digest is off.'); await load() } catch (e) { setConfirm(null); fail(e) }
  })
  const add = (body: { userId?: string; address?: string }) => run('Adding…', async () => {
    setProblem(null)
    try { await addRecipient(body); setPerson(''); setAddress(''); announce('Recipient added.'); await load() } catch (e) { fail(e) }
  })
  const remove = (r: DigestRecipient) => run('Removing…', async () => {
    setProblem(null)
    try { await removeRecipient(r.id, r.version); setConfirm(null); announce(`${r.name} removed.`); await load() } catch (e) { setConfirm(null); fail(e) }
  })
  const send = (kind: 'now' | 'test') => run('Sending…', async () => {
    setProblem(null)
    try {
      const s = await (kind === 'now' ? sendNow() : sendTest())
      setConfirm(null)
      const st = sendState(s)
      announce(kind === 'now' ? `Digest: ${st.word.toLowerCase()}. ${st.detail}.` : 'A test digest was queued to you.')
      await load()
    } catch (e) { setConfirm(null); fail(e) }
  })
  const showCopy = (s: DigestSend) => run('Loading…', async () => {
    try { setCopy(await getSend(s.id)) } catch (e) { fail(e) }
  })

  const disabledSend = status.cannotSendBecause ?? 'The digest cannot be sent right now.'
  const state = settings.enabled ? { word: 'On', tone: 'success' as const } : { word: 'Off', tone: 'neutral' as const }
  const last = sends[0]
  const lastState = last ? sendState(last) : null
  const logColumns: Column<DigestSend>[] = [
    { key: 'time', header: 'Started', cell: s => <When iso={s.createdAt} /> },
    { key: 'kind', header: 'How', cell: s => KIND_WORDS[s.kind] ?? s.kind },
    { key: 'status', header: 'Result', cell: s => { const st = sendState(s); return <TwoLine primary={<StatusChip tone={st.tone}>{st.word}</StatusChip>} secondary={st.detail} /> } },
    { key: 'to', header: 'To', cell: s => (s.recipientCount === null ? 'Not built yet' : `${s.recipientCount} ${s.recipientCount === 1 ? 'recipient' : 'recipients'}`) },
    { key: 'why', header: 'Note', cell: s => <TwoLine primary={s.lastError ?? 'None'} secondary={s.workspaces.length > 0 ? s.workspaces.join(', ') : undefined} /> },
    { key: 'copy', header: '', cell: s => (s.bodyHash ? <Button disabled={busy} onClick={() => void showCopy(s)}>{`Show copy of ${s.createdAt.slice(0, 16).replace('T', ' ')}`}</Button> : null) },
  ]
  const recipientColumns: Column<DigestRecipient>[] = [
    { key: 'name', header: 'Recipient', cell: r => <TwoLine primary={r.name} secondary={r.kind === 'Internal' ? r.address : 'Outside address'} /> },
    { key: 'kind', header: 'Kind', cell: r => (r.kind === 'Internal' ? 'Person in this workspace' : 'Outside address') },
    { key: 'state', header: 'State', cell: r => { const st = recipientState(r); return <TwoLine primary={<StatusChip tone={st.tone}>{st.word}</StatusChip>} secondary={r.unsubscribedAt ? <>Since <When iso={r.unsubscribedAt} /></> : undefined} /> } },
    { key: 'act', header: '', cell: r => <Button disabled={busy} onClick={() => setConfirm({ kind: 'remove', row: r })}>{`Remove ${r.name}`}</Button> },
  ]

  return (
    <div className="xd-page">
      {!status.emailEnabled && <Notice tone="warning" title="Email delivery is off">{OFF_EMAIL}</Notice>}
      {status.emailEnabled && !status.publicUrlSet && <Notice tone="warning" title="The public address is not set">{NO_URL}</Notice>}
      {last?.status === 'Failed' && <Notice tone="danger" title="The last digest was not sent">{last.lastError ?? 'It failed.'} The failure is also raised on Sync health.</Notice>}
      {problem && <Problem message={problem} />}
      <div className="xd-metrics">
        <MetricCard label="Weekly digest" value={state.word} detail={settings.configured ? scheduleWords(settings) : 'Not set up yet'} tone={settings.enabled ? 'success' : 'neutral'} />
        <MetricCard label="Next send" value={nextUtc ? <Time at={nextUtc} /> : 'None'} detail={settings.enabled ? 'On the schedule' : 'The digest is off, so none is planned'} tone="neutral" />
        <MetricCard label="Recipients" value={status.activeRecipientCount} detail={status.recipientCount > status.activeRecipientCount ? `${status.recipientCount - status.activeRecipientCount} unsubscribed` : 'None unsubscribed'} tone="neutral" />
        <MetricCard label="Last send" value={lastState ? lastState.word : 'None yet'} detail={lastState ? lastState.detail : 'Nothing has been sent'} tone={lastState?.tone ?? 'neutral'} />
      </div>

      <Panel title="Schedule and scope" subtitle="When the digest goes out and what it reads. It is off until you switch it on."
        meta={<StatusChip tone={state.tone}>{state.word}</StatusChip>}>
        <div className="mg-stack">
          <div className="xd-form">
            <Field label="Scope" hint={SCOPE_NOTE}><SelectInput options={SCOPES} value={draft.scope} onChange={e => setDraft({ ...draft, scope: e.target.value })} /></Field>
            <Field label="Day of the week"><SelectInput options={DAYS} value={draft.weekDay} onChange={e => setDraft({ ...draft, weekDay: e.target.value })} /></Field>
            <Field label="Time" hint="Hours and minutes, 24-hour clock, in the time zone below"><TextInput type="time" value={draft.sendTime} onChange={e => setDraft({ ...draft, sendTime: e.target.value })} /></Field>
            <Field label="Time zone" hint="A zone name such as America/Chicago or Europe/London. Times in the mail are UTC.">
              <TextInput list="xd-zones" value={draft.zoneId} autoComplete="off" onChange={e => setDraft({ ...draft, zoneId: e.target.value })} />
              <datalist id="xd-zones">{zones.map(z => <option key={z} value={z} />)}</datalist>
            </Field>
            <div className="wide"><Field label="Subject" hint="The date is added: “Weekly status (2026-12-07)”."><TextInput maxLength={150} value={draft.subject} onChange={e => setDraft({ ...draft, subject: e.target.value })} /></Field></div>
          </div>
          <PropertyList items={[
            { label: 'Sender', value: settings.senderName ? `${settings.senderName}: the digest reads what they can read` : 'You, when you save' },
            { label: 'Stays within', value: draft.scope === 'AllReadable' ? 'Every workspace the sender belongs to' : 'This workspace' },
          ]} />
          <div className="xd-actions">
            <Button variant="primary" disabled={busy || !dirty && settings.configured} onClick={() => void save()}>{settings.configured ? 'Save settings' : 'Save schedule'}</Button>
            {settings.enabled
              ? <Button disabled={busy || dirty} onClick={() => setConfirm({ kind: 'off' })}>Switch the digest off</Button>
              : !settings.configured || dirty ? <DisabledAction reason="Save the schedule first.">Switch the digest on</DisabledAction>
              : !status.emailEnabled ? <DisabledAction reason="Email delivery is off on this host.">Switch the digest on</DisabledAction>
              : !status.publicUrlSet ? <DisabledAction reason="App:PublicBaseUrl is not set.">Switch the digest on</DisabledAction>
              : status.activeRecipientCount === 0 ? <DisabledAction reason="Add a recipient first.">Switch the digest on</DisabledAction>
              : <Button disabled={busy} onClick={() => setConfirm({ kind: 'on' })}>Switch the digest on</Button>}
          </div>
        </div>
      </Panel>

      <Panel title="Recipients" subtitle="People in this workspace and outside addresses. Every copy has its own unsubscribe link.">
        <div className="mg-stack">
          <div className="xd-inline">
            <Field label="Add a person of this workspace"><SelectInput value={person} onChange={e => setPerson(e.target.value)} options={[{ value: '', label: 'Choose a person' }, ...pickable.map(u => ({ value: u.id, label: `${u.displayName} (${u.email})` }))]} /></Field>
            <Button disabled={busy || person === ''} onClick={() => void add({ userId: person })}>Add person</Button>
          </div>
          <div className="xd-inline">
            <Field label="Add an outside address" hint="For someone who is not a user, such as a board member"><TextInput type="email" autoComplete="off" value={address} onChange={e => setAddress(e.target.value)} /></Field>
            <Button disabled={busy || address.trim() === ''} onClick={() => void add({ address: address.trim() })}>Add address</Button>
          </div>
          {recipients.length === 0
            ? <EmptyState title="No recipients yet">Add the people who should get the weekly status. The digest cannot be switched on without one.</EmptyState>
            : <div className="mg-tablewrap"><DataTable caption="Digest recipients" columns={recipientColumns} rows={recipients} rowKey={r => r.id} empty="None." /></div>}
        </div>
      </Panel>

      <Panel title="Preview" subtitle="Exactly what would be sent if you sent it now, built from live data. The unsubscribe link is a placeholder here; each recipient's own is in their copy."
        meta={<Button icon={Eye} disabled={busy} onClick={() => void refreshPreview()}>Refresh preview</Button>}>
        <div className="mg-stack">
          {previewProblem && <Problem message={previewProblem} />}
          {preview && (
            <>
              {preview.nothingToReport && <Notice tone="info" title="Nothing to report this week">{NOTHING_WORDS}</Notice>}
              <PropertyList items={[
                { label: 'Subject', value: preview.subject },
                { label: 'Reads', value: preview.workspaces.join(', ') },
                { label: 'Built', value: <Time at={preview.generatedAt} /> },
                { label: 'SHA-256', value: <span className="xd-hash">{preview.bodyHash}</span> },
              ]} />
              <iframe className="xd-frame" title="Digest preview" sandbox="allow-same-origin" srcDoc={preview.html} />
              <details>
                <summary>Plain-text version</summary>
                <pre className="mg-preview">{preview.text}</pre>
              </details>
            </>
          )}
          <div className="xd-actions">
            {status.canSend
              ? <Button icon={Send} disabled={busy} onClick={() => setConfirm({ kind: 'test' })}>Send me a test</Button>
              : <DisabledAction icon={Send} reason={disabledSend}>Send me a test</DisabledAction>}
            {status.canSend && settings.configured
              ? <Button variant="primary" icon={SendHorizontal} disabled={busy} onClick={() => setConfirm({ kind: 'now' })}>Send now</Button>
              : <DisabledAction icon={SendHorizontal} reason={settings.configured ? disabledSend : 'Save the schedule first.'}>Send now</DisabledAction>}
          </div>
        </div>
      </Panel>

      <Panel title="Send log" subtitle="Every digest built, with what happened to each copy. A copy of each is kept." meta={`${sends.length} ${sends.length === 1 ? 'send' : 'sends'}`}>
        <div className="mg-stack">
          {sends.length === 0
            ? <EmptyState title="Nothing sent yet">A digest appears here when one is built: on the schedule, with Send now or as a test.</EmptyState>
            : <div className="mg-tablewrap"><DataTable caption="Digest sends" columns={logColumns} rows={sends} rowKey={s => s.id} empty="None." /></div>}
          {copy?.html && (
            <>
              <h3 className="mg-subhead">Copy of the digest started {copy.send.createdAt.slice(0, 16).replace('T', ' ')} UTC</h3>
              <PropertyList items={[{ label: 'Subject', value: copy.subject ?? '' }, { label: 'SHA-256', value: <span className="xd-hash">{copy.send.bodyHash}</span> }, { label: 'Period', value: copy.send.periodKey }]} />
              <iframe className="xd-frame" title="Stored copy of a sent digest" sandbox="allow-same-origin" srcDoc={copy.html} />
            </>
          )}
        </div>
      </Panel>

      <ConfirmDialog open={confirm?.kind === 'on'} title="Switch the weekly digest on?" confirmLabel="Switch on" pendingLabel="Switching on…" pending={busy} onConfirm={() => void toggle(true)} onCancel={() => setConfirm(null)}>
        {switchOnImpact(settings, status.activeRecipientCount, nextUtc)}
      </ConfirmDialog>
      <ConfirmDialog open={confirm?.kind === 'off'} title="Switch the weekly digest off?" confirmLabel="Switch off" pendingLabel="Switching off…" pending={busy} onConfirm={() => void toggle(false)} onCancel={() => setConfirm(null)}>
        {switchOffImpact}
      </ConfirmDialog>
      <ConfirmDialog open={confirm?.kind === 'now'} title={`Send the digest now to ${status.activeRecipientCount} ${status.activeRecipientCount === 1 ? 'recipient' : 'recipients'}?`} confirmLabel={`Send to ${status.activeRecipientCount}`} pendingLabel="Sending…" pending={busy}
        onConfirm={() => void send('now')} onCancel={() => setConfirm(null)}>{sendNowImpact(status.activeRecipientCount)}</ConfirmDialog>
      <ConfirmDialog open={confirm?.kind === 'test'} title="Send yourself a test?" confirmLabel="Send me a test" pendingLabel="Sending…" pending={busy} onConfirm={() => void send('test')} onCancel={() => setConfirm(null)}>
        {testImpact(mine?.email ?? me.email)}
      </ConfirmDialog>
      <ConfirmDialog open={confirm?.kind === 'remove'} title={`Remove ${confirm?.kind === 'remove' ? confirm.row.name : ''}?`} confirmLabel="Remove recipient" pendingLabel="Removing…" destructive pending={busy}
        onConfirm={() => confirm?.kind === 'remove' && void remove(confirm.row)} onCancel={() => setConfirm(null)}>{confirm?.kind === 'remove' ? removeImpact(confirm.row.name) : ''}</ConfirmDialog>
    </div>
  )
}
