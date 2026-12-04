import { useCallback, useEffect, useState } from 'react'
import { KeyRound, RefreshCw, ShieldAlert, ShieldCheck } from 'lucide-react'
import { ApiError, type Me } from '../api.ts'
import { announce } from '../announce.tsx'
import { errMsg } from '../format.ts'
import { isConflict } from '../Conflict.tsx'
import { useAction } from '../useAction.ts'
import { Button, ConfirmDialog, DataTable, DisabledAction, ErrorState, LoadingState, NoPermissionState, Notice, PageHeading, Panel, PropertyList, StatusChip, Time, type Column } from '../ui'
import { Problem } from '../mgmt/forms.tsx'
import '../mgmt/mgmt.css'
import './tenantSecrets.css'
import { getAccessLog, getKeys, rewrapKeys, rotateKey, shredKeys, sweepSecrets } from './tenantSecretsApi.ts'
import {
  KEEP_COPIES, REASON_MAX, ROTATE_CONSEQUENCES, SHRED_CONSEQUENCES, WHO, activeKey, canShred, isAdminRole, isShredded, keyTone, liveKeys, operationWord, outcomeTone, outcomeWord, overallState, providerName,
  rewrapSentence, shredHint, sweepSentence, whyNot, type AccessEntry, type KeyRow, type KeyStatus,
} from './tenantSecretsLogic.ts'

/**
 * Tenant secrets (REOS-202, docs/TENANT_SECRETS_DESIGN.md "API and UI"), under Management. RTE and Release Manager only (the API's Admin policy; everyone else gets 403 and the sidebar has no entry).
 * The tenant is the signed-in person's own. Two panels: the encryption keys (status table, rotate, re-wrap, re-encrypt, shred) and the recent access log (names only). The page never shows a key or a secret:
 * the API has no field for either. Rotate and shred ask first in a dialog; shred states what it destroys, wants the tenant's slug typed back and a reason, and uses the destructive style. Status is a dot
 * and words. No checkbox, no switch. Times are UTC with the person's own time beside them.
 */
const TRAIL = ['Management', 'Tenant secrets']

type Done = { title: string; text: string } | null

export function TenantSecrets({ me }: { me: Me }) {
  const admin = isAdminRole(me.roles)
  const [status, setStatus] = useState<KeyStatus | null>(null)
  const [log, setLog] = useState<AccessEntry[]>([])
  const [error, setError] = useState<string | null>(null)
  const [denied, setDenied] = useState(!admin)
  const [problem, setProblem] = useState<string | null>(null)
  const [done, setDone] = useState<Done>(null)
  const [confirm, setConfirm] = useState<'rotate' | 'shred' | null>(null)
  const [typed, setTyped] = useState('')
  const [reason, setReason] = useState('')
  const { run, pending } = useAction()

  const load = useCallback(() => Promise.all([getKeys(), getAccessLog()])
    .then(([s, l]) => { setStatus(s); setLog(l); setError(null) })
    .catch(e => { if (e instanceof ApiError && e.status === 403) setDenied(true); else setError(errMsg(e, 'Could not load the tenant keys.')) }), [])
  useEffect(() => { if (admin) void load() }, [admin, load])

  if (denied) return <div className="os-page"><PageHeading trail={TRAIL} title="Tenant secrets" /><NoPermissionState what="manage tenant keys" who={WHO} /></div>
  if (error) return <div className="os-page"><PageHeading trail={TRAIL} title="Tenant secrets" /><ErrorState what="The tenant keys" message={error} onRetry={() => void load()} /></div>
  if (!status) return <div className="os-page"><PageHeading trail={TRAIL} title="Tenant secrets" /><LoadingState what="the tenant keys" /></div>

  const { tenant, keys } = status
  const busy = pending !== null
  const state = overallState(keys)
  const active = activeKey(keys)
  const closeDialog = () => { setConfirm(null); setTyped(''); setReason('') }
  const report = (title: string, text: string) => { setDone({ title, text }); announce(`${title}. ${text}`) }
  const fail = (e: unknown) => setProblem(isConflict(e) ? 'Someone else changed the keys. The table has been reloaded; check it and try again.' : errMsg(e))

  const rotate = () => run('Rotating…', async () => {
    setProblem(null); setDone(null)
    try {
      const k = await rotateKey(active!.version)
      closeDialog(); await load()
      report('Data key rotated', `Version ${k.keyVersion} is now the active key. Version ${k.keyVersion - 1} is retired and still decrypts what it protects.`)
    } catch (e) { closeDialog(); fail(e); if (isConflict(e)) await load() }
  })
  const rewrap = () => run('Re-wrapping…', async () => {
    setProblem(null); setDone(null)
    try { const r = await rewrapKeys(); await load(); report('Keys re-wrapped', rewrapSentence(r)) } catch (e) { fail(e); if (isConflict(e)) await load() }
  })
  const sweep = () => run('Re-encrypting…', async () => {
    setProblem(null); setDone(null)
    try { const r = await sweepSecrets(); await load(); report('Secrets re-encrypted', sweepSentence(r)) } catch (e) { fail(e) }
  })
  const shred = () => run('Shredding…', async () => {
    setProblem(null); setDone(null)
    try {
      const r = await shredKeys(typed, reason)
      closeDialog(); await load()
      report('Keys destroyed', `${r.keysDestroyed} ${r.keysDestroyed === 1 ? 'key' : 'keys'} of ${tenant.name} destroyed. Its stored secrets can no longer be read.`)
    } catch (e) { fail(e); if (isConflict(e)) { closeDialog(); await load() } }
  })

  const columns: Column<KeyRow>[] = [
    { key: 'v', header: 'Version', cell: k => `Version ${k.keyVersion}`, mono: true },
    { key: 's', header: 'Status', cell: k => <StatusChip tone={keyTone(k.status)}>{k.status}</StatusChip> },
    { key: 'p', header: 'Provider', cell: k => k.providerKind },
    { key: 'kek', header: 'Key-encryption key', cell: k => `Version ${k.kekVersion}`, mono: true },
    { key: 'c', header: 'Created (UTC)', cell: k => <Time at={k.createdAt} date /> },
    { key: 'r', header: 'Re-wrapped (UTC)', cell: k => k.rewrappedAt ? <Time at={k.rewrappedAt} date /> : <span className="os-muted">Never</span> },
    { key: 'e', header: 'Ended (UTC)', cell: k => k.destroyedAt ? <span>Destroyed <Time at={k.destroyedAt} date /></span> : k.retiredAt ? <span>Retired <Time at={k.retiredAt} date /></span> : <span className="os-muted">In use</span> },
  ]
  const logColumns: Column<AccessEntry>[] = [
    { key: 't', header: 'When (UTC)', cell: e => <Time at={e.occurredAt} date /> },
    { key: 'n', header: 'Secret', cell: e => <span className="ts-name">{e.secretName}</span> },
    { key: 'o', header: 'Operation', cell: e => operationWord(e.operation) },
    { key: 'r', header: 'Result', cell: e => <StatusChip tone={outcomeTone(e.outcome)}>{outcomeWord(e.outcome)}</StatusChip> },
    { key: 'a', header: 'Person', cell: e => e.actorName ?? <span className="os-muted">The system</span> },
  ]

  const action = (which: 'rotate' | 'rewrap' | 'sweep' | 'shred', label: string, variant: 'primary' | 'secondary' | 'destructive', onClick: () => void, icon?: typeof KeyRound) => {
    const why = whyNot(which, keys)
    return why
      ? <DisabledAction key={which} variant={variant} icon={icon} reason={why}>{label}</DisabledAction>
      : <Button key={which} variant={variant} icon={icon} disabled={busy} onClick={onClick}>{label}</Button>
  }

  return (
    <div className="os-page">
      <PageHeading trail={TRAIL} title="Tenant secrets"
        description="Every connector credential, AI key and GitHub App key of this organisation is encrypted under its own key. Rotate it, re-wrap it, or destroy it. The page never shows a key or a secret." />
      <div className="ts-page">
        <Panel title="Encryption keys" subtitle="One active data key protects this tenant's secrets. A key-encryption key at the provider protects the data keys." meta={<StatusChip tone={state.tone}>{state.word}</StatusChip>}>
          <div className="mg-stack">
            <PropertyList items={[
              { label: 'Tenant', value: `${tenant.name} (${tenant.slug})` },
              { label: 'Key provider', value: providerName(status.provider) },
              { label: 'Keys', value: `${keys.length} (${liveKeys(keys)} not destroyed)` },
            ]} />
            {isShredded(keys) && <Notice tone="danger" title="This tenant's keys were destroyed">Its stored secrets are unrecoverable and must be entered again. {KEEP_COPIES}</Notice>}
            {done && <Notice tone="success" title={done.title} live>{done.text}</Notice>}
            <DataTable columns={columns} rows={keys} rowKey={k => k.id} caption="Tenant encryption keys" empty="This tenant has no key yet. The first one is created when its first secret is saved."
              footer={<span>{keys.length} {keys.length === 1 ? 'key' : 'keys'} · as of <Time at={status.asOf} date /></span>} />
            <div className="ts-actions">
              {action('rotate', 'Rotate data key…', 'primary', () => setConfirm('rotate'), KeyRound)}
              {action('rewrap', 'Re-wrap with a new key-encryption key', 'secondary', () => void rewrap(), RefreshCw)}
              {action('sweep', 'Re-encrypt secrets', 'secondary', () => void sweep(), ShieldCheck)}
              {action('shred', 'Shred tenant keys…', 'destructive', () => { setProblem(null); setConfirm('shred') }, ShieldAlert)}
            </div>
            {confirm === null && <Problem message={problem} />}
          </div>
        </Panel>

        <Panel title="Recent access" subtitle="The last operations on this tenant's secrets: names and results only, never a value." meta={<Button disabled={busy} onClick={() => void load()}>Refresh</Button>}>
          <DataTable columns={logColumns} rows={log} rowKey={e => e.id} caption="Recent secret access" empty="Nothing has touched this tenant's secrets yet." footer={<span>{log.length} most recent {log.length === 1 ? 'entry' : 'entries'}</span>} />
        </Panel>
      </div>

      <ConfirmDialog open={confirm === 'rotate'} title="Rotate the data key?" confirmLabel="Rotate data key" pendingLabel="Rotating…" pending={busy} onConfirm={() => void rotate()} onCancel={closeDialog}>
        <ul className="ts-list">{ROTATE_CONSEQUENCES.map(c => <li key={c}>{c}</li>)}</ul>
      </ConfirmDialog>

      <ConfirmDialog open={confirm === 'shred'} destructive title={`Shred the keys of ${tenant.name}?`} confirmLabel="Destroy keys for good" pendingLabel="Destroying…" pending={busy}
        confirmDisabled={!canShred(typed, tenant.slug, reason)} onConfirm={() => void shred()} onCancel={closeDialog}>
        <div className="ts-confirm">
          <p><strong>This cannot be undone.</strong></p>
          <ul className="ts-list">{SHRED_CONSEQUENCES.map(c => <li key={c}>{c}</li>)}</ul>
          <p className="ts-hint">{KEEP_COPIES}</p>
          <label className="mg-field"><span>Type the tenant's slug, {tenant.slug}, to confirm</span>
            <input className="mg-input" value={typed} onChange={e => setTyped(e.target.value)} autoComplete="off" spellCheck={false} disabled={busy} /></label>
          <label className="mg-field"><span>Reason (required, recorded in the audit history)</span>
            <textarea className="mg-input" rows={3} maxLength={REASON_MAX} value={reason} onChange={e => setReason(e.target.value)} disabled={busy} /></label>
          <p className="ts-hint" role="status">{shredHint(typed, tenant.slug, reason)}</p>
          <Problem message={problem} />
        </div>
      </ConfirmDialog>
    </div>
  )
}
