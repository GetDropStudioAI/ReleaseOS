import { useCallback, useEffect, useId, useMemo, useState } from 'react'
import { ApiError, type Me, type UserRow } from '../api.ts'
import { announce } from '../announce.tsx'
import { errMsg } from '../format.ts'
import { useAction } from '../useAction.ts'
import { utcToZonedInput, zonedInputToUtc } from '../time.ts'
import { Button, DisabledAction, ErrorState, InputZoneNote, LoadingState, NoPermissionState, PageHeading, Panel, StatusChip, Time, useZoneNoteId } from '../ui'
import { Field, Problem, SelectInput, TextInput } from '../mgmt/forms.tsx'
import { getUsers } from './cabApi.ts'
import { canPlan } from './cabLogic.ts'
import {
  DURATIONS, OCCURRENCES, REPEATS, createBody, emptyMeetingForm, instantsOf, localStart, meetingProblem, movedSentence, proposalQuery, singleMoveOffer, withAttendee, withChair, withoutAttendee,
  type MeetingForm,
} from './schedulingLogic.ts'
import { createMeeting, getProposals, type Proposal, type Repeat } from './workbenchApi.ts'
import './cab.css'

const DEBOUNCE_MS = 400

/**
 * Schedule a CAB meeting (REOS-178): when, where, who chairs, who is invited, and whether it repeats. The date and time are typed in the person's display zone and the UTC instant is
 * written beside them (D44). The Proposed dates panel is a dry run of the schedule creation uses: a holiday or weekend moves a meeting to the next business day and says so in words.
 * Attendees are an add-person select and a list with a Remove button each (no checkboxes); the repeat choice is a select from the fixed set.
 */
export function ScheduleMeeting({ me, onDone, onCancel }: { me: Me; onDone: (meetingId: string) => void; onCancel: () => void }) {
  const [form, setForm] = useState<MeetingForm>(() => emptyMeetingForm(me.id))
  const [people, setPeople] = useState<UserRow[] | null>(null)
  const [peopleError, setPeopleError] = useState<string | null>(null)
  const [problem, setProblem] = useState<string | null>(null)
  const [pick, setPick] = useState('')
  const { run, pending } = useAction()
  const dateNote = useZoneNoteId(), titleId = useId()

  const loadPeople = useCallback(() => { setPeopleError(null); getUsers().then(setPeople).catch(e => setPeopleError(errMsg(e))) }, [])
  useEffect(() => { loadPeople() }, [loadPeople])
  const set = (patch: Partial<MeetingForm>) => setForm(f => ({ ...f, ...patch }))

  const active = useMemo(() => (people ?? []).filter(p => p.isActive), [people])
  const nameOf = (id: string) => active.find(p => p.id === id)?.displayName ?? people?.find(p => p.id === id)?.displayName ?? id
  const instants = useMemo(() => instantsOf(form, zonedInputToUtc), [form])
  const why = meetingProblem(form)
  const query = useMemo(() => proposalQuery(form, zonedInputToUtc), [form])

  // The proposed dates: asked of the server a moment after the form stops changing; the answer shown is always for the form as it is.
  const [proposal, setProposal] = useState<{ query: string; data: Proposal } | null>(null)
  const [proposalError, setProposalError] = useState<{ query: string; message: string } | null>(null)
  const [retry, setRetry] = useState(0)
  useEffect(() => {
    if (!query) return
    let live = true
    const t = window.setTimeout(() => {
      getProposals(query).then(data => { if (live) { setProposal({ query, data }); setProposalError(null) } })
        .catch(e => { if (live) setProposalError({ query, message: e instanceof ApiError && e.status === 422 ? (e.body?.message ?? errMsg(e)) : errMsg(e) }) })
    }, DEBOUNCE_MS)
    return () => { live = false; window.clearTimeout(t) }
  }, [query, retry])
  const current = query && proposal?.query === query ? proposal.data : null
  const failed = query && proposalError?.query === query ? proposalError.message : null
  const repeating = form.repeat !== 'None'
  const offer = !repeating ? singleMoveOffer(current?.slots[0]) : null

  const takeProposed = (iso: string) => { const local = utcToZonedInput(iso); set({ date: local.slice(0, 10), time: local.slice(11, 16) }) }

  const save = useCallback(() => run('Scheduling…', async () => {
    setProblem(null)
    const body = createBody(form, zonedInputToUtc)
    if (!body) { setProblem('Choose the date and time of the meeting.'); return }
    try {
      const m = await createMeeting(body)
      announce(m.series ? `${body.title} scheduled: ${m.series.count} meetings` : `${body.title} scheduled`)
      onDone(m.id)
    } catch (e) { setProblem(e instanceof ApiError && e.status === 422 ? (e.body?.message ?? 'The meeting was refused.') : errMsg(e)) }
  }), [form, onDone, run])

  if (!canPlan(me)) return <div className="os-page"><PageHeading trail={['Workspace', 'Change advisory board', 'Meetings', 'Schedule']} title="Schedule a meeting" /><NoPermissionState what="schedule a CAB meeting" who="an RTE or Release Manager" /></div>

  const addable = active.filter(p => p.id !== form.chairId && !form.attendeeIds.includes(p.id))
  return (
    <div className="os-page">
      <PageHeading trail={['Workspace', 'Change advisory board', 'Meetings', 'Schedule']} title="Schedule a meeting"
        description="Pick the time, who chairs and who is invited. Invitations go out when you save, and the meeting appears in the calendar and its feeds." />
      <div className="mg-split">
        <Panel title="Meeting details">
          <form className="mg-form" aria-label="Meeting details" onSubmit={e => { e.preventDefault(); if (!why && !pending) void save() }}>
            <Problem message={problem} />
            <Field label="Title"><TextInput id={titleId} value={form.title} maxLength={200} autoComplete="off" onChange={e => set({ title: e.target.value })} aria-invalid={form.title.length > 0 && !form.title.trim()} /></Field>
            <Field label="Date"><TextInput type="date" value={form.date} onChange={e => set({ date: e.target.value })} aria-describedby={dateNote} /></Field>
            <Field label="Start time"><TextInput type="time" value={form.time} onChange={e => set({ time: e.target.value })} aria-describedby={dateNote} /></Field>
            <InputZoneNote id={dateNote} value={localStart(form) ?? undefined}>{instants && <> Ends <Time at={instants.endsAt} date />.</>}</InputZoneNote>
            <Field label="Duration"><SelectInput value={String(form.durationMinutes)} onChange={e => set({ durationMinutes: Number(e.target.value) })} options={DURATIONS.map(d => ({ value: String(d.minutes), label: d.label }))} /></Field>
            <Field label="Location" hint="Optional. A room or a link."><TextInput value={form.location} maxLength={200} autoComplete="off" onChange={e => set({ location: e.target.value })} /></Field>
            <Field label="Chair" hint="Chairs the meeting and is on the roll already.">
              <SelectInput value={form.chairId} onChange={e => setForm(f => withChair(f, e.target.value))} options={active.length ? active.map(p => ({ value: p.id, label: p.displayName })) : [{ value: me.id, label: me.name }]} />
            </Field>
            <fieldset className="mg-fieldset sched-attendees">
              <legend>Attendees</legend>
              {peopleError ? <ErrorState what="The list of people" message={peopleError} onRetry={loadPeople} />
                : people === null ? <LoadingState what="the people" />
                : (
                  <>
                    <div className="sched-add">
                      <Field label="Add a person"><SelectInput value={pick} onChange={e => setPick(e.target.value)} options={[{ value: '', label: addable.length ? 'Choose a person' : 'Everyone is on the list' }, ...addable.map(p => ({ value: p.id, label: p.displayName }))]} /></Field>
                      <Button disabled={!pick} onClick={() => { setForm(f => withAttendee(f, pick)); setPick('') }}>Add attendee</Button>
                    </div>
                    {form.attendeeIds.length === 0 ? <p className="mg-note">No one else is invited. You can add people to the roll later.</p> : (
                      <ul className="sched-list" aria-label="Invited people">
                        {form.attendeeIds.map(id => (
                          <li key={id} className="sched-person" data-testid={`invitee-${nameOf(id)}`}>
                            <span>{nameOf(id)}</span>
                            <Button aria-label={`Remove ${nameOf(id)}`} onClick={() => setForm(f => withoutAttendee(f, id))}>Remove</Button>
                          </li>
                        ))}
                      </ul>
                    )}
                  </>
                )}
            </fieldset>
            <Field label="Repeat"><SelectInput value={form.repeat} onChange={e => set({ repeat: e.target.value as Repeat | 'None' })} options={REPEATS.map(r => ({ value: r.value, label: r.label }))} /></Field>
            {repeating && <Field label="Number of meetings" hint="Counted from the first one."><SelectInput value={String(form.occurrences)} onChange={e => set({ occurrences: Number(e.target.value) })} options={OCCURRENCES.map(n => ({ value: String(n), label: String(n) }))} /></Field>}
            <div className="mg-actions">
              {why ? <DisabledAction variant="primary" reason={why} type="submit">Schedule meeting</DisabledAction>
                : <Button variant="primary" type="submit" disabled={!!pending}>{pending ? 'Scheduling…' : 'Schedule meeting'}</Button>}
              <Button onClick={onCancel} disabled={!!pending}>Cancel</Button>
            </div>
          </form>
        </Panel>
        <div className="mg-side">
          <Panel title="Proposed dates" subtitle={repeating ? 'Where each meeting would land, holidays and weekends respected' : 'Where the meeting would land'}>
            <div className="mg-stack" aria-live="polite" data-testid="proposed-dates">
              {!query ? <p className="mg-note">Choose a date and a start time to see the proposed dates.</p>
                : failed ? <ErrorState what="The proposed dates" message={failed} onRetry={() => { setProposalError(null); setRetry(n => n + 1) }} />
                : !current ? <LoadingState what="the proposed dates" />
                : (
                  <>
                    {offer && (
                      <div className="sched-offer" role="status">
                        <StatusChip tone="warning">Not a business day</StatusChip>
                        <span>{offer.sentence}</span>
                        <Button onClick={() => takeProposed(current.slots[0].startsAt)}>{offer.button}</Button>
                      </div>
                    )}
                    <ol className="sched-slots" aria-label="Proposed meetings">
                      {current.slots.map(s => {
                        const moved = movedSentence(s)
                        return (
                          <li key={s.index} className="sched-slot" data-testid="proposed-slot">
                            <span className="sched-slot-line"><span className="wb-pos">{s.index}.</span><Time at={s.startsAt} date /></span>
                            {moved && !offer && <StatusChip tone="warning">{moved}</StatusChip>}
                          </li>
                        )
                      })}
                    </ol>
                    {current.holidays.length > 0 && (
                      <div>
                        <h3 className="wb-sub">Holidays in this range</h3>
                        <ul className="sched-holidays" aria-label="Holidays in this range">{current.holidays.map(h => <li key={h.day}>{h.day} · {h.name}</li>)}</ul>
                      </div>
                    )}
                  </>
                )}
            </div>
          </Panel>
        </div>
      </div>
    </div>
  )
}
