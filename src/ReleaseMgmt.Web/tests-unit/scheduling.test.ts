// REOS-178: CAB meeting scheduling: the form and its checks, the request bodies, the words and tones of an answer, the tally of the roll, moved meetings and the notification links.
import assert from 'node:assert/strict'
import { test } from 'node:test'
import type { Attendee } from '../src/cab/workbenchApi.ts'
import {
  DEFAULT_OCCURRENCES, ANSWERS, cabLinkOf, createBody, emptyMeetingForm, instantsOf, inviteesOf, meetingProblem, mineOf, movedSentence, patternWord, proposalQuery, responseTone, responseWord,
  seriesHeader, seriesHint, singleMoveOffer, tally, utcStamp, withAttendee, withChair, withoutAttendee, type MeetingForm,
} from '../src/cab/schedulingLogic.ts'

const toUtc = (l: string) => l + ':00Z'   // a stand-in for the display zone: the wall clock is the UTC clock
const form = (over: Partial<MeetingForm> = {}): MeetingForm => ({ ...emptyMeetingForm('chair'), title: ' Weekly CAB ', date: '2026-12-08', time: '15:00', ...over })
const att = (response: Attendee['response'], id: string = response): Attendee => ({ person: { id, name: id }, attendeeRole: 'Member', attendance: 'Invited', isChair: false, version: 1, response, respondedAt: null, invitedAt: null })

test('a single meeting body has no repeat and no count, and trims the text', () => {
  const b = createBody(form({ location: '  Room 4 ' }), toUtc)!
  assert.deepEqual(b, { title: 'Weekly CAB', startsAt: '2026-12-08T15:00:00Z', endsAt: '2026-12-08T16:00:00Z', chairUserId: 'chair', location: 'Room 4' })
  assert.ok(!('repeat' in b) && !('occurrences' in b) && !('attendeeUserIds' in b))
})

test('a repeating meeting sends the pattern and the count; the count is never sent for a single meeting', () => {
  const b = createBody(form({ repeat: 'Weekly', occurrences: 8, durationMinutes: 90 }), toUtc)!
  assert.equal(b.repeat, 'Weekly'); assert.equal(b.occurrences, 8); assert.equal(b.endsAt, '2026-12-08T16:30:00Z')
  const single = createBody(form({ repeat: 'None', occurrences: 26 }), toUtc)!
  assert.equal(single.occurrences, undefined); assert.equal(single.repeat, undefined)
  assert.equal(emptyMeetingForm('x').occurrences, DEFAULT_OCCURRENCES)
})

test('attendees are sent once each and never the chair', () => {
  const b = createBody(form({ chairId: 'c', attendeeIds: ['a', 'b', 'a', 'c'] }), toUtc)!
  assert.deepEqual(b.attendeeUserIds, ['a', 'b']); assert.equal(b.chairUserId, 'c')
  assert.deepEqual(inviteesOf({ chairId: 'c', attendeeIds: ['c'] }), [])
  assert.equal(createBody(form({ chairId: 'c', attendeeIds: ['c'] }), toUtc)!.attendeeUserIds, undefined)
})

test('adding, removing and changing the chair keep the list free of duplicates and of the chair', () => {
  let f = form({ chairId: 'c' })
  f = withAttendee(withAttendee(f, 'a'), 'a'); assert.deepEqual(f.attendeeIds, ['a'])
  assert.deepEqual(withAttendee(f, 'c').attendeeIds, ['a'])
  assert.deepEqual(withChair(f, 'a').attendeeIds, []); assert.equal(withChair(f, 'a').chairId, 'a')
  assert.deepEqual(withoutAttendee(f, 'a').attendeeIds, [])
})

test('the body and the proposal query need a date and a time; the query carries the count only when repeating', () => {
  assert.equal(createBody(form({ date: '' }), toUtc), null)
  assert.equal(proposalQuery(form({ time: '' }), toUtc), null)
  assert.equal(instantsOf(form({ durationMinutes: 0 }), toUtc), null)
  assert.equal(proposalQuery(form(), toUtc), 'startsAt=2026-12-08T15%3A00%3A00Z&endsAt=2026-12-08T16%3A00%3A00Z')
  const q = new URLSearchParams(proposalQuery(form({ repeat: 'Every2Weeks', occurrences: 4 }), toUtc)!)
  assert.equal(q.get('repeat'), 'Every2Weeks'); assert.equal(q.get('occurrences'), '4')
})

test('the form says in words what is missing, in order', () => {
  assert.equal(meetingProblem(form({ title: '  ' })), 'Give the meeting a title.')
  assert.equal(meetingProblem(form({ date: '' })), 'Choose the date of the meeting.')
  assert.equal(meetingProblem(form({ time: '' })), 'Choose the start time.')
  assert.equal(meetingProblem(form({ durationMinutes: 2 })), 'The meeting must last between 5 minutes and 8 hours.')
  assert.equal(meetingProblem(form({ durationMinutes: 600 })), 'The meeting must last between 5 minutes and 8 hours.')
  assert.equal(meetingProblem(form({ chairId: '' })), 'Choose who chairs the meeting.')
  assert.equal(meetingProblem(form({ repeat: 'Weekly', occurrences: 5 })), 'Choose how many meetings: 4, 8, 12 or 26.')
  assert.equal(meetingProblem(form({ occurrences: 5 })), null)   // the count only matters when repeating
  assert.equal(meetingProblem(form()), null)
})

test('the tally lists the answers given, in a fixed order, and says so for an empty roll', () => {
  const people = [att('Accepted', 'a1'), att('Accepted', 'a2'), att('Accepted', 'a3'), att('Declined'), att('Tentative'), att('NoResponse', 'n1'), att('NoResponse', 'n2')]
  assert.equal(tally(people), '3 accepted, 1 declined, 1 tentative, 2 no response')
  assert.equal(tally([att('Accepted')]), '1 accepted')
  assert.equal(tally([]), 'No one is invited yet.')
})

test('every answer has a word and a tone; the button and the chip never rely on colour', () => {
  assert.equal(responseWord('NoResponse'), 'No response'); assert.equal(responseWord('Tentative'), 'Tentative'); assert.equal(responseWord('Other'), 'Other')
  assert.equal(responseTone('Accepted'), 'success'); assert.equal(responseTone('Declined'), 'danger'); assert.equal(responseTone('Tentative'), 'warning'); assert.equal(responseTone('NoResponse'), 'neutral')
  assert.deepEqual(ANSWERS.map(a => a.label), ['Accept', 'Decline', 'Tentative'])
  assert.equal(mineOf({ attendees: [att('Accepted', 'me')] }, 'me')?.response, 'Accepted'); assert.equal(mineOf({ attendees: [] }, 'me'), undefined)
})

test('a moved meeting says from when and why; a single meeting on a holiday offers the next business day', () => {
  assert.equal(movedSentence({ movedFrom: '2026-12-25', movedBecause: 'Christmas Day' }), 'Moved from 2026-12-25: Christmas Day')
  assert.equal(movedSentence({ movedFrom: '2026-12-05', movedBecause: 'Saturday' }), 'Moved from 2026-12-05: Saturday')
  assert.equal(movedSentence({ movedFrom: '2026-12-05', movedBecause: null }), 'Moved from 2026-12-05')
  assert.equal(movedSentence({ movedFrom: null, movedBecause: null }), null)
  assert.equal(utcStamp('2026-12-08T15:00:00Z'), '2026-12-08 15:00 UTC')
  const slot = { meetingId: '', index: 1, startsAt: '2026-12-08T15:00:00Z', endsAt: '2026-12-08T16:00:00Z', movedFrom: '2026-12-07', movedBecause: 'A day off' }
  assert.equal(singleMoveOffer(slot)?.button, 'Use 2026-12-08 15:00 UTC instead')
  assert.match(singleMoveOffer(slot)!.sentence, /2026-12-07 \(A day off\) is not a business day/)
  assert.equal(singleMoveOffer({ ...slot, movedFrom: null }), null); assert.equal(singleMoveOffer(undefined), null)
})

test('a meeting in a series says which one it is and how it repeats', () => {
  const m = { seriesId: 's', seriesIndex: 2, seriesPattern: 'Weekly' as const, seriesCount: 12 as const }
  const single = { seriesId: null, seriesIndex: null, seriesPattern: null, seriesCount: null }
  assert.equal(seriesHint(m), 'Every week · 2 of 12'); assert.equal(seriesHeader(m), 'Meeting 2 of 12 · Every week')
  assert.equal(seriesHeader({ ...m, seriesPattern: 'Every4Weeks' }), 'Meeting 2 of 12 · Every 4 weeks')
  assert.equal(seriesHint(single), ''); assert.equal(seriesHeader(single), '')
  assert.equal(patternWord('Every2Weeks'), 'Every 2 weeks'); assert.equal(patternWord(null), '')
})

test('a notification about a meeting opens it, one about a series opens the list, anything else has no CAB page', () => {
  assert.equal(cabLinkOf('CabMeeting', 'm 1'), '/cab/meetings/m%201')
  assert.equal(cabLinkOf('CabMeetingSeries', 's1'), '/cab/meetings')
  assert.equal(cabLinkOf('StageGate', 'g1'), null)
})
