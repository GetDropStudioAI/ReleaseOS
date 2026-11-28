import assert from 'node:assert/strict'
import { test } from 'node:test'

// REOS-152: Safari does not focus a button on click. focus.ts focuses the pressed control on mouseup and gives focusOpener() that control, also when the engine
// focused the control's container instead. A fake document stands in for the browser: it records the listeners focus.ts adds and holds activeElement.
type L = (e: unknown) => void
class El {
  focused = 0; connected = true; disabled = false; aria: string | null = null
  tag: string; parent: El | null
  constructor(tag: string, parent: El | null = null) { this.tag = tag; this.parent = parent }
  closest(_sel: string) { return this.tag === 'button' || this.tag === 'a' ? this : (this.parent?.closest(_sel) ?? null) }
  matches(sel: string) { return sel === ':disabled' && this.disabled }
  getAttribute(n: string) { return n === 'aria-disabled' ? this.aria : null }
  contains(o: El): boolean { return o === this || (o.parent ? this.contains(o.parent) : false) }
  get isConnected() { return this.connected }
  focus() { this.focused++; doc.activeElement = this }
}
const listeners: Record<string, L> = {}
const body = new El('body')
const doc: { activeElement: El; body: El; addEventListener: (t: string, l: L) => void } = { activeElement: body, body, addEventListener: (t, l) => { listeners[t] = l } }
Object.assign(globalThis, { document: doc, Element: El, HTMLElement: El })
const { focusOpener } = await import('../src/focus.ts')

const press = (el: El) => { listeners.pointerdown({ target: el }); listeners.mouseup({ target: el }) }

test('a button pressed with the pointer is focused on mouseup when the engine left focus on <body>', () => {
  doc.activeElement = body
  const b = new El('button'); press(b)
  assert.equal(doc.activeElement, b)
  assert.equal(focusOpener(), b)
})

test('a button pressed while the engine focused its container becomes the focused element and the opener', () => {
  const main = new El('main'), b = new El('button', main)
  doc.activeElement = main
  listeners.pointerdown({ target: b })
  assert.equal(focusOpener(), b)      // before mouseup: the container is active but the pressed control is what to return to
  listeners.mouseup({ target: b })
  assert.equal(doc.activeElement, b)
})

test('nothing changes when the button already has focus, and a disabled button is not focused', () => {
  const b = new El('button'); doc.activeElement = b
  press(b); assert.equal(b.focused, 0)
  const d = new El('button'); d.disabled = true; doc.activeElement = body
  press(d); assert.equal(d.focused, 0)
  const aria = new El('button'); aria.aria = 'true'; press(aria); assert.equal(aria.focused, 0)
})

test('after a key press the focused element is the opener, not the last pointer target', () => {
  const clicked = new El('button'), other = new El('button')
  press(clicked)
  listeners.keydown({})
  doc.activeElement = other
  assert.equal(focusOpener(), other)
})

test('a mouseup on a different control than the one pressed focuses nothing (a drag)', () => {
  const a = new El('button'), b = new El('button'); doc.activeElement = body
  listeners.pointerdown({ target: a }); listeners.mouseup({ target: b })
  assert.equal(b.focused, 0); assert.equal(doc.activeElement, body)
})
