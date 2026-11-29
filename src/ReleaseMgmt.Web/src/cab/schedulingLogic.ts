import type { Tone } from '../ui/tone.ts'
import type { Attendee, Meeting, NewMeetingBody, ProposalSlot, Repeat, Rsvp } from './workbenchApi.ts'

/**
 * The pure parts of CAB meeting scheduling (REOS-178): the schedule form and its checks, the request bodies, the words for a person's answer, the tally of the roll and the
 * sentences about a meeting that was moved off a holiday or weekend. Tested without a browser. Status is always a word; tone only repeats it.
 */
export const REPEATS: { value: Repeat | 'None'; label: string }[] = [
  { value: 'None', label: 'Does not repeat' }, { value: 'Weekly', label: 'Every week' }, { value: 'Every2Weeks', label: 'Every 2 weeks' }, { value: 'Every4Weeks', label: 'Every 4 weeks' },
]
export const OCCURRENCES = [4, 8, 12, 26] as const
export const DURATIONS: { minutes: number; label: string }[] = [
  { minutes: 15, label: '15 minutes' }, { minutes: 30, label: '30 minutes' }, { minutes: 45, label: '45 minutes' }, { minutes: 60, label: '1 hour' },
  { minutes: 90, label: '1 hour 30 minutes' }, { minutes: 120, label: '2 hours' }, { minutes: 180, label: '3 hours' },
]
export const DEFAULT_OCCURRENCES = 12

export const PATTERN_WORD: Record<string, string> = { Weekly: 'Every week', Every2Weeks: 'Every 2 weeks', Every4Weeks: 'Every 4 weeks' }
export const patternWord = (p: string | null | undefined) => (p ? (PATTERN_WORD[p] ?? p) : '')

/** "Every week · 2 of 12" for a meeting in a series; the empty string for a single meeting. */
export function seriesHint(m: Pick<Meeting, 'seriesId' | 'seriesIndex' | 'seriesPattern' | 'seriesCount'>): string {
  if (!m.seriesId) return ''
  const of = m.seriesIndex != null && m.seriesCount != null ? `${m.seriesIndex} of ${m.seriesCount}` : ''
  return [patternWord(m.seriesPattern), of].filter(Boolean).join(' · ')
}
/** "Meeting 2 of 12 · Every week" for the header of a meeting in a series. */
export function seriesHeader(m: Pick<Meeting, 'seriesId' | 'seriesIndex' | 'seriesPattern' | 'seriesCount'>): string {
  if (!m.seriesId) return ''
  const n = m.seriesIndex != null && m.seriesCount != null ? `Meeting ${m.seriesIndex} of ${m.seriesCount}` : 'Part of a series'
  return [n, patternWord(m.seriesPattern)].filter(Boolean).join(' · ')
}

// ---- a person's answer ----
export const RESPONSE_WORD: Record<Rsvp, string> = { NoResponse: 'No response', Accepted: 'Accepted', Declined: 'Declined', Tentative: 'Tentative' }
export const responseWord = (r: string) => RESPONSE_WORD[r as Rsvp] ?? r
export function responseTone(r: string): Tone { return r === 'Accepted' ? 'success' : r === 'Declined' ? 'danger' : r === 'Tentative' ? 'warning' : 'neutral' }
/** The verb on each answer button: the button says what the person does, the chip says what they said. */
export const ANSWERS: { response: Exclude<Rsvp, 'NoResponse'>; label: string; said: string }[] = [
  { response: 'Accepted', label: 'Accept', said: 'accepted' }, { response: 'Declined', label: 'Decline', said: 'declined' }, { response: 'Tentative', label: 'Tentative', said: 'marked yourself tentative for' },
]
export const SCOPES = [{ value: 'this', label: 'This meeting' }, { value: 'series', label: 'This and later meetings in the series' }] as const

/** The roll entry of one person, if they are on it. */
export const mineOf = (m: Pick<Meeting, 'attendees'>, userId: string): Attendee | undefined => m.attendees.find(a => a.person.id === userId)

/** "3 accepted, 1 declined, 1 tentative, 2 no response": the answers that were given, in a fixed order; an empty roll says so. */
export function tally(people: Pick<Attendee, 'response'>[]): string {
  if (people.length === 0) return 'No one is invited yet.'
  const n = (r: Rsvp) => people.filter(a => a.response === r).length
  const parts: [number, string][] = [[n('Accepted'), 'accepted'], [n('Declined'), 'declined'], [n('Tentative'), 'tentative'], [n('NoResponse'), 'no response']]
  return parts.filter(([c]) => c > 0).map(([c, w]) => `${c} ${w}`).join(', ')
}

// ---- the form ----
export interface MeetingForm {
  title: string; date: string; time: string; durationMinutes: number; location: string; chairId: string
  attendeeIds: string[]; repeat: Repeat | 'None'; occurrences: number
}
export const emptyMeetingForm = (meId: string): MeetingForm => ({ title: '', date: '', time: '', durationMinutes: 60, location: '', chairId: meId, attendeeIds: [], repeat: 'None', occurrences: DEFAULT_OCCURRENCES })

/** The chair is on the roll already: making someone the chair takes them off the invited list. */
export const withChair = (f: MeetingForm, chairId: string): MeetingForm => ({ ...f, chairId, attendeeIds: f.attendeeIds.filter(id => id !== chairId) })
export const withAttendee = (f: MeetingForm, id: string): MeetingForm => (id === f.chairId || f.attendeeIds.includes(id) ? f : { ...f, attendeeIds: [...f.attendeeIds, id] })
export const withoutAttendee = (f: MeetingForm, id: string): MeetingForm => ({ ...f, attendeeIds: f.attendeeIds.filter(x => x !== id) })

/** "YYYY-MM-DDTHH:mm" for the display-zone converter, or null while the date or time is missing or malformed. */
export function localStart(f: Pick<MeetingForm, 'date' | 'time'>): string | null {
  return /^\d{4}-\d{2}-\d{2}$/.test(f.date) && /^\d{2}:\d{2}$/.test(f.time) ? `${f.date}T${f.time}` : null
}

/** The start and end as UTC instants (whole seconds), the start read in the person's display zone by `toUtc`. Null while the form cannot say. */
export function instantsOf(f: MeetingForm, toUtc: (local: string) => string): { startsAt: string; endsAt: string } | null {
  const local = localStart(f)
  if (!local || !Number.isInteger(f.durationMinutes) || f.durationMinutes <= 0) return null
  const startsAt = toUtc(local)
  if (Number.isNaN(Date.parse(startsAt))) return null
  return { startsAt, endsAt: new Date(Date.parse(startsAt) + f.durationMinutes * 60_000).toISOString().replace(/\.\d{3}Z$/, 'Z') }
}

/** Why the form cannot be saved yet, in words; null when it can. The server checks again and says its own reason. */
export function meetingProblem(f: MeetingForm): string | null {
  if (!f.title.trim()) return 'Give the meeting a title.'
  if (!/^\d{4}-\d{2}-\d{2}$/.test(f.date)) return 'Choose the date of the meeting.'
  if (!/^\d{2}:\d{2}$/.test(f.time)) return 'Choose the start time.'
  if (!Number.isInteger(f.durationMinutes) || f.durationMinutes < 5 || f.durationMinutes > 480) return 'The meeting must last between 5 minutes and 8 hours.'
  if (!f.chairId) return 'Choose who chairs the meeting.'
  if (f.repeat !== 'None' && !OCCURRENCES.includes(f.occurrences as (typeof OCCURRENCES)[number])) return 'Choose how many meetings: 4, 8, 12 or 26.'
  return null
}

/** The attendees to send: no duplicates, never the chair (who is on the roll already). */
export const inviteesOf = (f: Pick<MeetingForm, 'attendeeIds' | 'chairId'>): string[] => [...new Set(f.attendeeIds)].filter(id => id !== f.chairId)

/** The POST /cab/meetings body. `repeat` and `occurrences` are sent only for a repeating meeting; empty optional text is left out. Null while the form cannot say when. */
export function createBody(f: MeetingForm, toUtc: (local: string) => string): NewMeetingBody | null {
  const t = instantsOf(f, toUtc)
  if (!t) return null
  const body: NewMeetingBody = { title: f.title.trim(), startsAt: t.startsAt, endsAt: t.endsAt, chairUserId: f.chairId }
  if (f.location.trim()) body.location = f.location.trim()
  const invitees = inviteesOf(f)
  if (invitees.length > 0) body.attendeeUserIds = invitees
  if (f.repeat !== 'None') { body.repeat = f.repeat; body.occurrences = f.occurrences }
  return body
}

/** The query of GET /cab/meetings/proposals for the form as it is now (the same schedule creation would use). */
export function proposalQuery(f: MeetingForm, toUtc: (local: string) => string): string | null {
  const t = instantsOf(f, toUtc)
  if (!t) return null
  const q = new URLSearchParams({ startsAt: t.startsAt, endsAt: t.endsAt })
  if (f.repeat !== 'None') { q.set('repeat', f.repeat); q.set('occurrences', String(f.occurrences)) }
  return q.toString()
}

// ---- moved meetings ----
/** "Moved from 2026-12-25: Christmas Day". `movedBecause` is a holiday's name or a weekday ("Saturday"). Null when the slot was not moved. */
export function movedSentence(s: Pick<ProposalSlot, 'movedFrom' | 'movedBecause'>): string | null {
  if (!s.movedFrom) return null
  return s.movedBecause ? `Moved from ${s.movedFrom}: ${s.movedBecause}` : `Moved from ${s.movedFrom}`
}
/** "2026-12-08 15:00 UTC", the instant as the offer to use another time writes it. */
export const utcStamp = (iso: string) => `${iso.slice(0, 10)} ${iso.slice(11, 16)} UTC`
/** The sentence above the offer when a single meeting falls on a holiday or weekend, and the button that takes the proposed time. Null when the chosen time is fine. */
export function singleMoveOffer(slot: ProposalSlot | undefined): { sentence: string; button: string } | null {
  if (!slot?.movedFrom) return null
  const why = slot.movedBecause ? ` (${slot.movedBecause})` : ''
  return { sentence: `${slot.movedFrom}${why} is not a business day. The next one is ${utcStamp(slot.startsAt).slice(0, 10)}.`, button: `Use ${utcStamp(slot.startsAt)} instead` }
}

// ---- links from a notification ----
/** Where an inbox notification about a CAB meeting points: a meeting opens in the workbench, a series opens the meetings list. Null for anything else. */
export function cabLinkOf(entityType: string, entityId: string): string | null {
  if (entityType === 'CabMeeting') return `/cab/meetings/${encodeURIComponent(entityId)}`
  if (entityType === 'CabMeetingSeries') return '/cab/meetings'
  return null
}
