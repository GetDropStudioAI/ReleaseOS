import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { Link2, Trash2 } from 'lucide-react'
import { getOwners, getStream, type Me, type Owner, type StreamRow } from '../api.ts'
import { announce } from '../announce.tsx'
import { errMsg } from '../format.ts'
import { useAction } from '../useAction.ts'
import { Button, ConfirmDialog, DataTable, DisabledAction, EmptyState, ErrorState, ExportMenu, FilterSelect, LoadingState, MetricCard, PageHeading, Panel, PropertyList, SidePanel, StatusChip, TabPanel, Tabs, Time, TwoLine, type Column } from '../ui'
import { Field, Problem, SelectInput } from '../mgmt/forms.tsx'
import '../mgmt/mgmt.css'
import './milestones.css'
import { addDependency, getSlipDetail, getSlipList, getSlipPath, removeDependency } from './slipApi.ts'
import {
  RULE_WORDS, STATUSES, STATUS_SHAPE, STATUS_TONE, canPlanDependencies, countByStatus, dependencyChoices, isStatus, lateWords, moveWords, pathSummary, plural, slipWords, slippedCount,
  type SlipDetail, type SlipLink, type SlipPath, type SlipRow, type Status,
} from './milestonesLogic.ts'

/**
 * Milestones (REOS-216): every milestone of every release in the workspace, with the status word and shape, the slip in days against the original date in the audit trail, what it depends on,
 * and the longest chain of dependencies (the critical path) of a release. Filters (release, owner, team) and tabs with count badges (status) narrow the list; "Most slipped first" sorts it by slip.
 * Opening a row shows its slip history (every move of the date with who, when and why) and its dependencies, which planners add and remove (removal asks first). Dependencies can cross releases,
 * never workspaces, and never loop; a refusal is shown in words. The Export menu carries the same filters, so the file is the rows shown. Status is a word and a shape, never colour alone; no checkbox or switch.
 */
const ALL = ''
const STATUS_WORD = (s: string) => (isStatus(s) ? s : 'On track')

/** The status as a shape and a word (a chip: dot and word, with a distinct shape beside it so the five differ without colour). */
export function MilestoneStatus({ status }: { status: string }) {
  const s = STATUS_WORD(status) as Status
  return <span className="ms-status"><span className="ms-shape" aria-hidden="true">{STATUS_SHAPE[s]}</span><StatusChip tone={STATUS_TONE[s]}>{s}</StatusChip></span>
}

export function MilestonesScreen({ me, refreshKey, onOpenTrain }: { me: Me; refreshKey: number; onOpenTrain: (trainId: string) => void }) {
  const [all, setAll] = useState<SlipRow[] | null>(null)
  const [rule, setRule] = useState<string | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [trainId, setTrainId] = useState(ALL)
  const [ownerKey, setOwnerKey] = useState(ALL)   // '' | user:<id> | team:<id>
  const [sort, setSort] = useState('due')
  const [tab, setTab] = useState('all')
  const [selected, setSelected] = useState<string | null>(null)
  const [trains, setTrains] = useState<StreamRow[]>([])
  const [owners, setOwners] = useState<Owner[]>([])
  const canPlan = canPlanDependencies(me.roles)

  const owner = ownerKey.startsWith('user:') ? ownerKey.slice(5) : undefined
  const team = ownerKey.startsWith('team:') ? ownerKey.slice(5) : undefined
  const status = tab === 'all' ? undefined : tab
  const filters = useMemo(() => ({ trainId: trainId || undefined, owner, team, status, sort: sort === 'slip' ? 'slip' : undefined }), [trainId, owner, team, status, sort])
  const load = useCallback(() => {
    getSlipList({ trainId: filters.trainId, owner: filters.owner, team: filters.team, sort: filters.sort })
      .then(r => { setAll(r.rows); setRule(r.rule); setError(null) }).catch(e => setError(errMsg(e, 'Could not load the milestones.')))
  }, [filters.trainId, filters.owner, filters.team, filters.sort])
  useEffect(load, [load, refreshKey])
  useEffect(() => { getStream().then(setTrains).catch(() => setTrains([])); getOwners().then(setOwners).catch(() => setOwners([])) }, [])

  const rows = useMemo(() => (all ?? []).filter(r => !status || r.status === status), [all, status])
  const counts = useMemo(() => countByStatus(all ?? []), [all])
  const slipped = slippedCount(all ?? [])
  const lateDeps = (all ?? []).filter(r => r.late.length > 0).length
  const narrowed = trainId !== ALL || ownerKey !== ALL

  const columns: Column<SlipRow>[] = [
    { key: 'name', header: 'Milestone', cell: r => <TwoLine primary={r.name} secondary={<>{r.trainTitle}{r.releaseKey ? ` · ${r.releaseKey}` : ''}</>} /> },
    { key: 'status', header: 'Status', cell: r => <MilestoneStatus status={r.status} /> },
    { key: 'due', header: 'Due (UTC day)', cell: r => r.dueOn, mono: true },
    { key: 'was', header: 'First planned', cell: r => r.originalDueOn, mono: true },
    { key: 'slip', header: 'Slip', cell: r => <span className={r.slipDays > 0 ? 'ms-slip' : 'os-muted'}>{r.slipDays > 0 ? '▲ ' : ''}{slipWords(r.slipDays)}</span> },
    { key: 'owner', header: 'Owner', cell: r => r.owner ?? <span className="os-muted">None</span> },
    { key: 'deps', header: 'Dependencies', cell: r => <DepsCell r={r} /> },
  ]

  const tabs = [{ id: 'all', label: 'All', count: all?.length ?? 0 }, ...STATUSES.map(s => ({ id: s, label: s, count: counts[s] }))]
  return (
    <div className="os-page ms-page">
      <PageHeading trail={['Workspace', 'Milestones']} title="Milestones"
        description="Every milestone of every release: when it was first planned, how far it has slipped, and what it depends on."
        actions={<ExportMenu report="milestones" name="the milestones" query={{ trainId: filters.trainId, owner, team, status, sort: filters.sort }} />} />
      {error && <ErrorState what="The milestones" message={error} onRetry={load} />}
      {!all && !error && <LoadingState what="the milestones" />}
      {all && <>
        <div className="ms-metrics">
          <MetricCard label="Milestones" value={all.length} detail={narrowed ? 'With the filters below' : 'Across all releases'} tone="neutral" />
          <MetricCard label="Slipped" value={slipped} detail={slipped > 0 ? 'Moved later than first planned' : 'None moved later'} tone={slipped > 0 ? 'warning' : 'success'} />
          <MetricCard label="Late" value={counts.Late} detail={counts.Late > 0 ? 'Past their date and not done' : 'None late'} tone={counts.Late > 0 ? 'danger' : 'success'} />
          <MetricCard label="Late dependencies" value={lateDeps} detail={lateDeps > 0 ? 'Something they need finishes after they are due' : 'None'} tone={lateDeps > 0 ? 'warning' : 'success'} />
        </div>
        <div className="ms-rule" role="note" aria-label="How status is worked out">
          <p className="ms-rule-title">How status is worked out</p>
          <ul className="ms-rule-list">{STATUSES.map(s => <li key={s}><MilestoneStatus status={s} /> <span>{RULE_WORDS[s]}</span></li>)}</ul>
          <p className="mg-note">{rule ?? ''}</p>
        </div>
        <div className="dp-filters" role="group" aria-label="Filter milestones">
          <FilterSelect label="Release" value={trainId} onChange={setTrainId} options={[{ value: ALL, label: 'All releases' }, ...trains.map(t => ({ value: t.id, label: t.key ? `${t.title} · ${t.key}` : t.title }))]} />
          <FilterSelect label="Owner or team" value={ownerKey} onChange={setOwnerKey} options={[{ value: ALL, label: 'Any owner or team' }, ...owners.map(o => ({ value: `${o.kind}:${o.id}`, label: o.kind === 'team' ? `${o.name} (team)` : o.name }))]} />
          <FilterSelect label="Order" value={sort} onChange={setSort} options={[{ value: 'due', label: 'By due date' }, { value: 'slip', label: 'Most slipped first' }]} />
        </div>
        <Tabs tabs={tabs} value={tab} onChange={t => { setTab(t); setSelected(null) }} label="Milestone status" group="ms" />
        <TabPanel id={tab} group="ms">
          <div className={selected ? 'mg-split' : undefined}>
            <div className="mg-tablewrap">
              {all.length === 0 && !narrowed
                ? <EmptyState title="No milestones yet">A milestone is a named key date on a release, such as code complete or UAT sign-off. Add them on a release, or from its template.</EmptyState>
                : <DataTable columns={columns} rows={rows} rowKey={r => r.id} caption="Milestones across releases" selectedKey={selected} onSelect={r => setSelected(r.id)}
                    empty="No milestone matches these filters." footer={plural(rows.length, 'milestone')} />}
            </div>
            {selected && <div className="mg-side"><Detail id={selected} all={all} canPlan={canPlan} onClose={() => setSelected(null)} onChanged={load} onOpenTrain={onOpenTrain} onPick={setSelected} /></div>}
          </div>
        </TabPanel>
        <Path trainId={trainId || all.find(r => r.id === selected)?.trainId || null} refreshKey={refreshKey} all={all} onPick={setSelected} />
      </>}
    </div>
  )
}

function DepsCell({ r }: { r: SlipRow }) {
  if (r.needsCount === 0 && r.neededByCount === 0) return <span className="os-muted">None</span>
  return (
    <TwoLine primary={<>{r.needsCount > 0 ? `Needs ${r.needsCount}` : 'Needs none'}{r.neededByCount > 0 ? ` · needed by ${r.neededByCount}` : ''}{r.onCriticalPath ? ' · on the critical path' : ''}</>}
      secondary={r.late.length > 0 ? <span className="ms-late">▲ Late dependency: {lateWords(r.late[0])}{r.late.length > 1 ? ` (and ${r.late.length - 1} more)` : ''}</span> : undefined} />
  )
}

/** The critical path of the release in the filter, or of the release of the open row. */
function Path({ trainId, refreshKey, all, onPick }: { trainId: string | null; refreshKey: number; all: SlipRow[]; onPick: (id: string) => void }) {
  const [path, setPath] = useState<SlipPath | null>(null)
  const [problem, setProblem] = useState<string | null>(null)
  useEffect(() => {
    if (!trainId) { setPath(null); return }
    let live = true
    getSlipPath(trainId).then(p => { if (live) { setPath(p); setProblem(null) } }).catch(e => { if (live) setProblem(errMsg(e, 'Could not load the critical path.')) })
    return () => { live = false }
  }, [trainId, refreshKey, all])
  return (
    <Panel title="Critical path" subtitle="The longest chain of dependencies that ends at a milestone of the release. Choose a release, or open one of its milestones, to see it."
      meta={path ? <span>{path.trainTitle}</span> : undefined}>
      {problem && <Problem message={problem} />}
      {!trainId && <p className="mg-note">No release is chosen.</p>}
      {trainId && path && <>
        <p className="mg-note" role="status">{pathSummary(path)}</p>
        {path.chain.length > 0 && (
          <ol className="ms-chain" aria-label={`Critical path of ${path.trainTitle}`}>
            {path.chain.map((m, i) => (
              <li key={m.id}>
                <span className="ms-chain-step">{i + 1}</span>
                <button type="button" className="ms-link" onClick={() => onPick(m.id)}>{m.name}</button>
                <span className="os-muted"> · {m.trainTitle} · due <span className="mono">{m.dueOn}</span> · </span><MilestoneStatus status={m.status} />
                {m.late.length > 0 && <span className="ms-late"> · ▲ a dependency finishes after it is due</span>}
              </li>))}
          </ol>)}
      </>}
    </Panel>
  )
}

function Detail({ id, all, canPlan, onClose, onChanged, onOpenTrain, onPick }: {
  id: string; all: SlipRow[]; canPlan: boolean; onClose: () => void; onChanged: () => void; onOpenTrain: (trainId: string) => void; onPick: (id: string) => void
}) {
  const [d, setD] = useState<SlipDetail | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [problem, setProblem] = useState<string | null>(null)
  const [choice, setChoice] = useState('')
  const [removing, setRemoving] = useState<SlipLink | null>(null)
  const title = useRef<HTMLHeadingElement>(null)
  const { run, pending } = useAction()
  const load = useCallback(() => getSlipDetail(id).then(x => { setD(x); setError(null) }).catch(e => setError(errMsg(e, 'Could not load the milestone.'))), [id])
  useEffect(() => { setD(null); setProblem(null); setChoice(''); void load() }, [load])
  useEffect(() => { if (d && d.milestone.id === id) title.current?.focus() }, [d?.milestone.id, id])   // eslint-disable-line react-hooks/exhaustive-deps
  const choices = useMemo(() => (d ? dependencyChoices(all, d) : []), [all, d])

  const add = () => run('add', async () => {
    setProblem(null)
    try { await addDependency(id, choice); announce('Dependency added'); setChoice(''); await load(); onChanged() }
    catch (e) { setProblem(errMsg(e, 'Could not add the dependency.')) }
  })
  const remove = (l: SlipLink) => run('remove', async () => {
    setProblem(null)
    try { await removeDependency(l.dependencyId); announce('Dependency removed'); setRemoving(null); await load(); onChanged() }
    catch (e) { setProblem(errMsg(e, 'Could not remove the dependency.')); setRemoving(null) }
  })

  const m = d?.milestone
  return (
    <SidePanel title={m?.name ?? 'Milestone'} subtitle={m ? `${m.trainTitle}${m.releaseKey ? ` · ${m.releaseKey}` : ''}` : undefined} titleRef={title} closeLabel="Close milestone details" onClose={onClose}>
      {error && <ErrorState what="The milestone" message={error} onRetry={() => void load()} />}
      {!d && !error && <LoadingState what="the milestone" />}
      {d && m && <div className="mg-stack">
        <PropertyList items={[
          { label: 'Status', value: <MilestoneStatus status={m.status} /> },
          { label: 'Due (UTC day)', value: m.dueOn, mono: true },
          { label: 'First planned', value: m.originalDueOn, mono: true },
          { label: 'Slip', value: slipWords(m.slipDays) },
          { label: 'Owner', value: m.owner ?? 'None' },
          { label: 'Release target (UTC day)', value: d.targetDate, mono: true },
          { label: 'Done', value: m.doneAt ? <Time at={m.doneAt} /> : 'Not yet' },
        ]} />
        <p><Button onClick={() => onOpenTrain(m.trainId)}>Open the release</Button></p>
        {!d.originalRecorded && d.moves.length > 0 && <p className="mg-note">The audit trail has no record of when this milestone was added, so “first planned” is the date before its first recorded move.</p>}

        <h3 className="mg-subhead">Slip history</h3>
        {d.moves.length === 0
          ? <p className="mg-note">The date has not moved: it is still the date first planned ({m.originalDueOn}).</p>
          : <ol className="ms-moves" aria-label="Every move of the due date">
              <li><span className="mono">{m.originalDueOn}</span> <span className="os-muted">First planned</span></li>
              {d.moves.map((mv, i) => (
                <li key={i}>
                  <span>{moveWords(mv)}</span>
                  <span className="os-muted"> · {mv.kind}{mv.by ? ` by ${mv.by}` : ''} · </span><Time at={mv.at} />
                  <span className="ms-reason">{mv.reason ? <>Reason: {mv.reason}</> : <span className="os-muted">No reason recorded</span>}</span>
                </li>))}
              <li><span className="mono">{m.dueOn}</span> <span className="os-muted">Now due ({slipWords(m.slipDays)})</span></li>
            </ol>}

        <h3 className="mg-subhead">Depends on</h3>
        <Links links={d.needs} empty="It does not depend on another milestone." onPick={onPick} onRemove={canPlan ? setRemoving : undefined} />
        <h3 className="mg-subhead">Needed by</h3>
        <Links links={d.neededBy} empty="No milestone depends on it." onPick={onPick} />

        {canPlan
          ? <div className="mg-stack" role="group" aria-label="Add a dependency">
              <Field label="Depends on" hint="A milestone of this release or another one in this workspace. A milestone cannot depend on itself, directly or through others.">
                <SelectInput value={choice} onChange={e => setChoice(e.target.value)} options={[{ value: '', label: 'Choose a milestone' }, ...choices]} />
              </Field>
              {choice === '' ? <DisabledAction icon={Link2} reason="Choose the milestone it depends on.">Add dependency</DisabledAction>
                : <Button variant="primary" icon={Link2} disabled={pending !== null} onClick={() => void add()}>Add dependency</Button>}
            </div>
          : <p className="mg-note">Only an RTE or Release Manager can change dependencies.</p>}
        <Problem message={problem} />
      </div>}
      <ConfirmDialog open={removing !== null} title="Remove this dependency?" confirmLabel="Remove dependency" pendingLabel="Removing…" destructive pending={pending === 'remove'}
        onConfirm={() => removing && void remove(removing)} onCancel={() => setRemoving(null)}>
        {removing && m && <p>“{m.name}” will no longer wait for “{removing.name}”. The milestones themselves are not changed, and the removal is recorded in the audit history.</p>}
      </ConfirmDialog>
    </SidePanel>
  )
}

function Links({ links, empty, onPick, onRemove }: { links: SlipLink[]; empty: string; onPick: (id: string) => void; onRemove?: (l: SlipLink) => void }) {
  if (links.length === 0) return <p className="mg-note">{empty}</p>
  return (
    <ul className="ms-links">
      {links.map(l => (
        <li key={l.dependencyId}>
          <button type="button" className="ms-link" onClick={() => onPick(l.milestoneId)}>{l.name}</button>
          <span className="os-muted"> · {l.trainTitle} · due <span className="mono">{l.dueOn}</span> · </span><MilestoneStatus status={l.status} />
          {l.late && <span className="ms-late"> · ▲ Late: finishes {l.finishesOn}, {plural(l.lateDays, 'day')} after it is due</span>}
          {onRemove && <Button variant="destructive" icon={Trash2} aria-label={`Remove the dependency on ${l.name}`} onClick={() => onRemove(l)}>Remove</Button>}
        </li>))}
    </ul>
  )
}

