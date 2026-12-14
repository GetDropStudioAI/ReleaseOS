import { useCallback, useEffect, useState } from 'react'
import { ApiError, type Me } from '../api.ts'
import { announce } from '../announce.tsx'
import { errMsg } from '../format.ts'
import { isConflict } from '../Conflict.tsx'
import { useAction } from '../useAction.ts'
import { canAdmin } from '../shell/nav.ts'
import { Field, SelectInput, TextInput } from '../mgmt/forms.tsx'
import { Button, ConfirmDialog, ConflictNotice, DataTable, DisabledAction, EmptyState, ErrorState, LoadingState, NoPermissionState, Notice, PageHeading, Panel, PropertyList, ScrollRegion, StatusChip, Time, TwoLine, type Column } from '../ui'
import '../mgmt/mgmt.css'
import './offboarding.css'
import { cancelOffboarding, completeStep, exportFileUrl, getOffboarding, listHolds, openOffboarding, placeHold, releaseHold, requestDeletion, requestExport } from './offboardingApi.ts'
import {
  DEFAULT_TENANT_NOTE, OFF_OFF_BODY, OFF_OFF_TITLE, cancelImpact, certificateFile, deletionImpact, exportState, formatBytes, holdState, isBusy, offboardingState, refusalOf, shortHash, stepState, typedMatches, validTenantId,
  type ChecklistItemView, type ExportView, type HoldView, type OffboardingSummary,
} from './offboardingLogic.ts'

/**
 * Tenant offboarding (REOS-205), Management group, RTE and Release Manager only (the API's Admin policy; anyone else sees no menu entry and, by address, a no-permission page). Take a full export (a checked archive of the
 * organisation's data and evidence), work the checklist, and RECORD a deletion request. There is no delete button: a request is carried out by the server only after the retention period and never under a legal hold; the
 * dialog says so and asks for the organisation's name to be typed. Every state is a word beside a dot (never colour alone); no checkbox and no switch; times are UTC with your own time beside them.
 */
const WHO = 'Release Train Engineers and Release Managers'
const TRAIL = ['Management', 'Offboarding']

type Confirm = { kind: 'open' } | { kind: 'export' } | { kind: 'step'; item: ChecklistItemView } | { kind: 'delete' } | { kind: 'cancel' } | null

export function Offboarding({ me }: { me: Me }) {
  if (!canAdmin(me.roles)) return <div className="os-page"><PageHeading trail={TRAIL} title="Offboarding" /><NoPermissionState what="offboard the organisation" who={WHO} /></div>
  return <OffboardingAdmin />
}

function OffboardingAdmin() {
  const [s, setS] = useState<OffboardingSummary | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [denied, setDenied] = useState(false)
  const [refusal, setRefusal] = useState<ReturnType<typeof refusalOf> | null>(null)
  const [problem, setProblem] = useState<string | null>(null)
  const [stale, setStale] = useState(false)
  const [confirm, setConfirm] = useState<Confirm>(null)
  const [reason, setReason] = useState('')
  const [note, setNote] = useState('')
  const [typed, setTyped] = useState('')
  const [withoutExport, setWithoutExport] = useState('with')
  const { run, pending } = useAction()
  const busy = pending !== null

  const load = useCallback(() => getOffboarding().then(x => { setS(x); setError(null) }).catch(e => { if (e instanceof ApiError && e.status === 403) setDenied(true); else setError(errMsg(e, 'Could not load the offboarding.')) }), [])
  useEffect(() => { void load() }, [load])
  // an export that is waiting or running refreshes the screen until it ends
  useEffect(() => {
    if (!isBusy(s)) return
    const t = window.setTimeout(() => void load(), 3000)
    return () => window.clearTimeout(t)
  }, [s, load])

  const fail = (e: unknown) => {
    if (isConflict(e)) { setStale(true); return }
    if (e instanceof ApiError && e.status === 422) { setRefusal(refusalOf(e.body as { guard?: string; message?: string; items?: unknown } | null)); return }
    setProblem(errMsg(e))
  }
  const act = (label: string, fn: () => Promise<unknown>, done: string) => run(label, async () => {
    setRefusal(null); setProblem(null); setStale(false)
    try { await fn(); await load(); announce(done) } catch (e) { fail(e) }
    setConfirm(null); setTyped(''); setNote('')
  })
  const reload = () => { setStale(false); setRefusal(null); setProblem(null); void load() }

  if (denied) return <div className="os-page"><PageHeading trail={TRAIL} title="Offboarding" /><NoPermissionState what="offboard the organisation" who={WHO} /></div>
  if (error) return <div className="os-page"><PageHeading trail={TRAIL} title="Offboarding" /><ErrorState what="Offboarding" message={error} onRetry={() => void load()} /></div>
  if (!s) return <div className="os-page"><PageHeading trail={TRAIL} title="Offboarding" /><LoadingState what="offboarding" /></div>

  const o = s.current, live = o !== null && (o.status === 'Open' || o.status === 'DeletionRequested')
  const holdAll = s.holds.some(h => h.status === 'Active' && h.scope === 'All')
  const exportsBusy = isBusy(s)

  const exportColumns: Column<ExportView>[] = [
    { key: 'at', header: 'Requested', cell: e => <Time at={e.requestedAt} /> },
    { key: 'state', header: 'Status', cell: e => { const w = exportState(e); return <StatusChip tone={w.tone}>{w.word}</StatusChip> } },
    { key: 'check', header: 'Check', cell: e => e.verifiedAt ? <TwoLine primary="Reproduced in a clean instance" secondary={e.verifyOutcome ?? undefined} /> : e.status === 'Failed' ? <TwoLine primary="Not available" secondary={e.error ?? undefined} /> : 'Not checked yet' },
    { key: 'size', header: 'Size', align: 'end', cell: e => e.status === 'Done' || e.status === 'Expired' ? <TwoLine primary={formatBytes(e.archiveBytes)} secondary={`${e.rows ?? 0} rows, ${e.files ?? 0} files`} /> : '—' },
    { key: 'sum', header: 'Checksum (SHA-256)', cell: e => e.archiveSha256 ? <span className="mg-mono" title={e.archiveSha256}>{shortHash(e.archiveSha256)}</span> : '—' },
    { key: 'until', header: 'Available until', cell: e => e.expiresAt && e.status === 'Done' ? <Time at={e.expiresAt} /> : e.status === 'Expired' ? 'Expired: request another' : '—' },
    { key: 'act', header: 'Download', cell: e => e.downloadable ? <a className="os-link" href={exportFileUrl(e.id)} download aria-label={`Download the export of ${new Date(e.requestedAt).toISOString().slice(0, 10)}`}>Download</a> : '—' },
  ]
  const stepColumns: Column<ChecklistItemView>[] = [
    { key: 'title', header: 'Step', cell: i => <TwoLine primary={i.title} secondary={i.detail ?? undefined} /> },
    { key: 'state', header: 'Status', cell: i => { const w = stepState(i.status); return <StatusChip tone={w.tone}>{w.word}</StatusChip> } },
    { key: 'by', header: 'Done', cell: i => i.completedAt ? <Time at={i.completedAt} /> : '—' },
    { key: 'act', header: 'Actions', cell: i => i.mode === 'Manual' && i.status !== 'Done' && live
      ? <Button disabled={busy} aria-label={`Confirm: ${i.title}`} onClick={() => setConfirm({ kind: 'step', item: i })}>Confirm</Button> : <span className="os-muted">{i.mode === 'Manual' ? '—' : 'Recorded by the system'}</span> },
  ]
  const downloadCertificate = () => {
    if (!s.certificate) return
    const f = certificateFile(s.certificate)
    const url = URL.createObjectURL(new Blob([f.text], { type: 'application/json' }))
    const a = document.createElement('a'); a.href = url; a.download = f.name; document.body.append(a); a.click(); a.remove(); URL.revokeObjectURL(url)
  }
  const slug = s.tenantSlug
  const noExport = !(o?.checklist.find(c => c.key === 'export-verified')?.status === 'Done')

  return (
    <div className="os-page">
      <PageHeading trail={TRAIL} title="Offboarding" description={`Take your data, or leave and have it deleted, with proof. ${s.tenantName}, region ${s.region}.`} />
      <div className="mg-stack">
        {!s.enabled && <Notice tone="info" title={OFF_OFF_TITLE}>{OFF_OFF_BODY}</Notice>}
        {s.isDefaultTenant && <Notice tone="info" title="The installation’s own organisation">{DEFAULT_TENANT_NOTE}</Notice>}
        {stale && <ConflictNotice onUseTheirs={reload} />}
        {refusal && <Notice tone="warning" title={refusal.title} live>{refusal.message}{refusal.items.length > 0 && <ul className="of-blockers">{refusal.items.map(i => <li key={i}>{i}</li>)}</ul>}</Notice>}
        {problem && <Notice tone="danger" title="That did not work" live>{problem}</Notice>}
        {holdAll && <Notice tone="danger" title="A legal hold applies" live>A deletion cannot run while it stands. The operator of this installation releases it. Your export and checklist are unaffected.</Notice>}
        {!holdAll && s.holds.some(h => h.status === 'Active') && <Notice tone="warning" title="A hold applies to your audit records">They are kept past their usual retention until the operator releases it. Deletion of your other data is not affected.</Notice>}
      </div>

      {s.enabled && (
        <Panel title="Your data" subtitle={`A full export: one file per table, your evidence files and evidence packs, and a manifest with a checksum for every file. It is checked by importing it into a clean instance. Kept ${s.settings.exportDownloadDays} days.`}>
          <div className="mg-stack">
            <div className="of-actions">
              {exportsBusy ? <DisabledAction variant="primary" reason="An export is already waiting or running. This page refreshes when it ends.">Request a full export</DisabledAction>
                : <Button variant="primary" disabled={busy} onClick={() => setConfirm({ kind: 'export' })}>Request a full export</Button>}
            </div>
            {s.exports.length === 0 ? <EmptyState title="No exports yet">Request one to take your data with you.</EmptyState>
              : <ScrollRegion label="Exports"><DataTable<ExportView> caption="Exports" columns={exportColumns} rows={s.exports} rowKey={e => e.id} empty="None." /></ScrollRegion>}
          </div>
        </Panel>
      )}

      {s.enabled && !s.isDefaultTenant && (
        <Panel title="Offboarding" subtitle="Leaving the service: the steps, the waiting period, and the proof of deletion">
          <div className="mg-stack">
            {!o && <EmptyState title="No offboarding in progress" action={<Button variant="primary" disabled={busy} onClick={() => setConfirm({ kind: 'open' })}>Start offboarding</Button>}>Starting it deletes nothing. It opens the checklist; deleting is a separate, recorded request you can cancel during the waiting period.</EmptyState>}
            {o && (() => { const w = offboardingState(o.status); return (
              <PropertyList items={[
                { label: 'Status', value: <StatusChip tone={w.tone}>{w.word}</StatusChip> },
                { label: 'Started', value: <Time at={o.requestedAt} /> },
                ...(o.reason ? [{ label: 'Reason', value: o.reason }] : []),
                { label: 'Waiting period', value: `${o.retentionDays} day${o.retentionDays === 1 ? '' : 's'} between the deletion request and the earliest deletion` },
                ...(o.deleteNotBefore ? [{ label: 'Earliest deletion', value: <Time at={o.deleteNotBefore} /> }] : []),
                ...(o.deletedAt ? [{ label: 'Deleted', value: <Time at={o.deletedAt} /> }] : []),
                ...(o.backupsExpireAt ? [{ label: 'Backups age out by', value: <Time at={o.backupsExpireAt} /> }] : [{ label: 'Backups', value: `Age out within ${o.backupWindowDays} days of the deletion` }]),
                { label: 'Audit records', value: o.auditRetainUntil ? <>Kept until <Time at={o.auditRetainUntil} date /></> : `Kept ${o.auditRetentionYears} years after the deletion, for compliance` },
              ]} />
            ) })()}
            {o?.status === 'DeletionRequested' && <Notice tone="warning" title="Deletion is requested and waiting" live>Your data will be deleted on or after the date above, and only if no legal hold applies. Until then you can cancel the offboarding and nothing is lost.</Notice>}
            {o?.status === 'Deleted' && <Notice tone="success" title="Your data has been deleted">The live data is gone and the deletion certificate is below. Backups made before the deletion age out by the date above.</Notice>}
          </div>
        </Panel>
      )}

      {s.enabled && o && !s.isDefaultTenant && (
        <Panel title="Checklist" subtitle="What must be true before, and is recorded after, a deletion">
          <ScrollRegion label="Offboarding checklist"><DataTable<ChecklistItemView> caption="Offboarding checklist" columns={stepColumns} rows={o.checklist} rowKey={i => i.key} empty="None." /></ScrollRegion>
        </Panel>
      )}

      {s.enabled && o?.status === 'Open' && !s.isDefaultTenant && (
        <Panel title="Delete all data" subtitle="A recorded request, not an immediate deletion">
          <div className="mg-stack">
            {o.blockers.length > 0 && <div><p className="mg-note">Before you can request deletion:</p><ul className="of-blockers">{o.blockers.map(b => <li key={b}>{b}</li>)}</ul></div>}
            <div className="of-actions">
              {o.blockers.length === 0 ? <Button variant="destructive" disabled={busy} onClick={() => { setWithoutExport('with'); setConfirm({ kind: 'delete' }) }}>Request deletion…</Button>
                : <>
                  <DisabledAction variant="destructive" reason="Finish the checklist and take a checked export first.">Request deletion…</DisabledAction>
                  {o.blockers.every(b => b.startsWith('Take a full export')) && <Button disabled={busy} onClick={() => { setWithoutExport('without'); setConfirm({ kind: 'delete' }) }}>Continue without an export…</Button>}
                </>}
              <Button disabled={busy} onClick={() => setConfirm({ kind: 'cancel' })}>Cancel offboarding</Button>
            </div>
          </div>
        </Panel>
      )}
      {s.enabled && o?.status === 'DeletionRequested' && (
        <Panel title="Cancel the deletion" subtitle="Possible until the data is deleted"><div className="of-actions"><Button disabled={busy} onClick={() => setConfirm({ kind: 'cancel' })}>Cancel offboarding</Button></div></Panel>
      )}

      {s.certificate && (
        <Panel title="Deletion certificate" subtitle="Issued when the live data was deleted. It never changes">
          <div className="mg-stack">
            <PropertyList items={[
              { label: 'Organisation', value: `${s.certificate.tenantName} (${s.certificate.tenantSlug})` },
              { label: 'Region', value: s.certificate.region },
              { label: 'Deletion requested', value: <Time at={s.certificate.deletionRequestedAt} /> },
              { label: 'Deleted', value: <Time at={s.certificate.deletedAt} /> },
              { label: 'Removed', value: `${s.certificate.rowsPurged} records in ${s.certificate.tablesPurged} tables, and ${s.certificate.filesPurged} files` },
              { label: 'Kept for compliance', value: `${s.certificate.rowsRetained} audit records, until ${s.certificate.auditRetainUntil.slice(0, 10)}` },
              { label: 'Backups age out by', value: <Time at={s.certificate.backupsExpireAt} /> },
              { label: 'Export it followed', value: s.certificate.exportManifestSha256 ? <span className="mg-mono" title={s.certificate.exportManifestSha256}>{shortHash(s.certificate.exportManifestSha256)}</span> : 'None (you continued without one)' },
              { label: 'Certificate checksum', value: <span className="mg-mono" title={s.certificate.contentSha256}>{shortHash(s.certificate.contentSha256)}</span> },
            ]} />
            <div className="of-actions"><Button onClick={downloadCertificate}>Download the certificate</Button></div>
          </div>
        </Panel>
      )}

      {s.isDefaultTenant && <OperatorHolds />}

      <ConfirmDialog open={confirm?.kind === 'export'} title="Request a full export?" confirmLabel="Request export" pendingLabel="Requesting…" pending={busy}
        onConfirm={() => void act('Requesting the export', () => requestExport(), 'The export was requested.')} onCancel={() => setConfirm(null)}>
        <p>This collects all of {s.tenantName}’s data and evidence files into one archive and checks it by importing it into a clean instance. It can take a few minutes; this page refreshes when it is ready. It is kept {s.settings.exportDownloadDays} days.</p>
      </ConfirmDialog>
      <ConfirmDialog open={confirm?.kind === 'open'} title="Start offboarding?" confirmLabel="Start offboarding" pendingLabel="Starting…" pending={busy}
        onConfirm={() => void act('Starting the offboarding', () => openOffboarding(reason), 'The offboarding was started.')} onCancel={() => setConfirm(null)}>
        <div className="mg-stack"><p>This deletes nothing. It opens the checklist. Deleting is a separate request that you confirm by typing the organisation’s name, and that waits {s.settings.retentionDays} days.</p>
          <Field label="Reason (optional)"><TextInput value={reason} maxLength={500} onChange={e => setReason(e.target.value)} /></Field></div>
      </ConfirmDialog>
      <ConfirmDialog open={confirm?.kind === 'step'} title={confirm?.kind === 'step' ? `Confirm: ${confirm.item.title}?` : ''} confirmLabel="Confirm" pendingLabel="Saving…" pending={busy}
        onConfirm={() => confirm?.kind === 'step' && void act('Confirming the step', () => completeStep(confirm.item.key, note, confirm.item.version ?? 0), 'The step was confirmed.')} onCancel={() => setConfirm(null)}>
        <div className="mg-stack"><p>You are recording that this is true. It is part of the audit trail and cannot be taken back.</p><Field label="Note (optional)"><TextInput value={note} maxLength={500} onChange={e => setNote(e.target.value)} /></Field></div>
      </ConfirmDialog>
      <ConfirmDialog open={confirm?.kind === 'delete'} title="Request deletion of all data?" confirmLabel="Record the deletion request" pendingLabel="Recording…" destructive pending={busy} confirmDisabled={!typedMatches(typed, slug)}
        onConfirm={() => o && void act('Recording the deletion request', () => requestDeletion(typed, withoutExport === 'without', o.version), 'The deletion request was recorded.')} onCancel={() => { setConfirm(null); setTyped('') }}>
        <div className="mg-stack">
          <p>{deletionImpact(s, withoutExport === 'without')}</p>
          {noExport && <Field label="Export"><SelectInput value={withoutExport} onChange={e => setWithoutExport(e.target.value)} options={[{ value: 'with', label: 'I have a checked export' }, { value: 'without', label: 'Continue without an export' }]} /></Field>}
          <Field label={`Type ${slug} to confirm`} hint="The organisation’s short name, as shown here."><TextInput value={typed} autoComplete="off" spellCheck={false} onChange={e => setTyped(e.target.value)} aria-label={`Type ${slug} to confirm`} /></Field>
        </div>
      </ConfirmDialog>
      <ConfirmDialog open={confirm?.kind === 'cancel'} title="Cancel the offboarding?" confirmLabel="Cancel offboarding" pendingLabel="Cancelling…" pending={busy}
        onConfirm={() => o && void act('Cancelling', () => cancelOffboarding(o.version), 'The offboarding was canceled.')} onCancel={() => setConfirm(null)}>
        {o && <p>{cancelImpact(o)}</p>}
      </ConfirmDialog>
    </div>
  )
}

/** The operator's legal holds (only an administrator of the default tenant sees this; the server answers 403 to anyone else). Placed and released with a reason, behind a confirmation, never deleted. */
function OperatorHolds() {
  const [tenantId, setTenantId] = useState('')
  const [holds, setHolds] = useState<HoldView[] | null>(null)
  const [scope, setScope] = useState('All')
  const [reference, setReference] = useState('')
  const [why, setWhy] = useState('')
  const [relNote, setRelNote] = useState('')
  const [dialog, setDialog] = useState<{ kind: 'place' } | { kind: 'release'; hold: HoldView } | null>(null)
  const [problem, setProblem] = useState<string | null>(null)
  const { run, pending } = useAction()
  const ok = validTenantId(tenantId)
  const show = () => run('Loading holds', async () => { try { setProblem(null); setHolds(await listHolds(tenantId.trim())) } catch (e) { setProblem(errMsg(e)) } })
  const columns: Column<HoldView>[] = [
    { key: 'state', header: 'Status', cell: h => { const w = holdState(h); return <StatusChip tone={w.tone}>{w.word}</StatusChip> } },
    { key: 'ref', header: 'Case', cell: h => <TwoLine primary={h.reference ?? '—'} secondary={h.reason ?? undefined} /> },
    { key: 'at', header: 'Placed', cell: h => <Time at={h.placedAt} /> },
    { key: 'act', header: 'Actions', cell: h => h.status === 'Active' ? <Button disabled={!!pending} aria-label={`Release the hold ${h.reference ?? ''}`} onClick={() => { setRelNote(''); setDialog({ kind: 'release', hold: h }) }}>Release…</Button> : <Time at={h.releasedAt ?? h.placedAt} /> },
  ]
  const finish = async (fn: () => Promise<unknown>) => { try { setProblem(null); await fn(); setHolds(await listHolds(tenantId.trim())) } catch (e) { setProblem(errMsg(e)) } setDialog(null) }
  return (
    <Panel title="Legal holds (operator)" subtitle="A hold stops a tenant’s deletion, or keeps its audit records past their retention. Only the operator places and releases one; the tenant sees that one applies, not why">
      <div className="mg-stack">
        {problem && <Notice tone="danger" title="That did not work" live>{problem}</Notice>}
        <div className="of-form">
          <Field label="Tenant id" hint="Lower-case letters, digits and hyphens."><TextInput value={tenantId} onChange={e => setTenantId(e.target.value)} autoComplete="off" /></Field>
          <Button disabled={!ok || !!pending} onClick={() => void show()}>Show holds</Button>
          <Button variant="primary" disabled={!ok || !!pending} onClick={() => { setReference(''); setWhy(''); setDialog({ kind: 'place' }) }}>Place a hold…</Button>
        </div>
        {holds && (holds.length === 0 ? <EmptyState title="No holds for this tenant">None has been placed.</EmptyState>
          : <ScrollRegion label="Legal holds"><DataTable<HoldView> caption="Legal holds" columns={columns} rows={holds} rowKey={h => h.id} empty="None." /></ScrollRegion>)}
      </div>
      <ConfirmDialog open={dialog?.kind === 'place'} title="Place a legal hold?" confirmLabel="Place hold" pendingLabel="Placing…" destructive pending={!!pending} confirmDisabled={!reference.trim() || !why.trim()}
        onConfirm={() => void finish(() => placeHold(tenantId.trim(), scope, reference.trim(), why.trim()))} onCancel={() => setDialog(null)}>
        <div className="mg-stack"><p>A hold on everything stops this tenant’s deletion until it is released. A hold on audit data keeps its audit records past their retention. It is recorded with your name and cannot be deleted.</p>
          <Field label="Scope"><SelectInput value={scope} onChange={e => setScope(e.target.value)} options={[{ value: 'All', label: 'Everything: stop the deletion' }, { value: 'Audit', label: 'Audit data only: keep the audit records' }]} /></Field>
          <Field label="Case or matter"><TextInput value={reference} maxLength={200} onChange={e => setReference(e.target.value)} /></Field>
          <Field label="Reason"><TextInput value={why} maxLength={500} onChange={e => setWhy(e.target.value)} /></Field></div>
      </ConfirmDialog>
      <ConfirmDialog open={dialog?.kind === 'release'} title="Release the legal hold?" confirmLabel="Release hold" pendingLabel="Releasing…" pending={!!pending}
        onConfirm={() => dialog?.kind === 'release' && void finish(() => releaseHold(tenantId.trim(), dialog.hold.id, relNote, dialog.hold.version))} onCancel={() => setDialog(null)}>
        <div className="mg-stack"><p>A released hold cannot be brought back; place a new one if needed. A deletion that was waiting for it can then run.</p><Field label="Note (optional)"><TextInput value={relNote} maxLength={500} onChange={e => setRelNote(e.target.value)} /></Field></div>
      </ConfirmDialog>
    </Panel>
  )
}
