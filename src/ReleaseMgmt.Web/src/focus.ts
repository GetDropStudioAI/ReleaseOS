import { useEffect, useRef } from 'react'

// REOS-152: Safari (macOS WebKit, and Firefox on macOS) does not focus a button when it is clicked. Focus stays where it was, or goes to the nearest focusable
// ancestor (the page's scroll container, a panel with tabindex="-1"), or falls to <body>. Three things then go wrong for a person who clicks and goes on by keyboard:
// a dialog or drawer cannot give focus back to the button that opened it, Escape and the arrow keys are pressed with focus outside the panel the button sits in,
// and "the clicked button" is not the active element. So a button (or link, summary, role=button) that was pressed with the pointer is focused on mouseup, before
// its click handler runs, as Chromium does on its own. Nothing changes where the engine already focused it.
const CONTROL = 'button, a[href], summary, [role="button"], [tabindex]'
let pressed: Element | null = null
if (typeof document !== 'undefined') {
  document.addEventListener('pointerdown', e => { pressed = e.target instanceof Element ? e.target.closest(CONTROL) : null }, true)
  document.addEventListener('keydown', () => { pressed = null }, true)
  document.addEventListener('mouseup', e => {
    const el = e.target instanceof Element ? e.target.closest<HTMLElement>('button, a[href], summary, [role="button"]') : null
    if (!el || el !== pressed || el.matches(':disabled') || el.getAttribute('aria-disabled') === 'true' || document.activeElement === el) return
    el.focus({ preventScroll: true })
  }, true)
}

/** What to give focus back to when a dialog or drawer closes: the control just pressed with a pointer, else the focused element. */
export function focusOpener(): HTMLElement | null {
  const a = document.activeElement as HTMLElement | null
  const p = pressed instanceof HTMLElement && pressed.isConnected ? pressed : null
  // Focus is nowhere (body) or on an ancestor of the pressed control (the engine focused its container): the pressed control is the opener.
  if (p && (!a || a === document.body || a.contains(p))) return p
  if (a && a !== document.body && a.isConnected) return a
  return p ?? a
}

/** Focus the element when `when` becomes true: an inline form's first field, a confirm button, a drawer heading (WCAG 2.4.3). */
export function useFocusWhen<T extends HTMLElement>(when: boolean) {
  const ref = useRef<T>(null)
  useEffect(() => { if (when) ref.current?.focus() }, [when])
  return ref
}

/**
 * For a drawer or inline panel: on mount remember what had focus, on unmount give it back if focus fell to <body>.
 * The opener may have been re-rendered while the panel was open (its screen reloaded), so `fallback` names the trigger by selector:
 * when the remembered element is gone, focus goes to whatever matches it now.
 */
export function useRestoreFocus(fallback?: string) {
  useEffect(() => {
    const opener = focusOpener()
    return () => {
      // Decide on the next frame: at unmount time the browser may still report the removed heading as the active element.
      requestAnimationFrame(() => {
        const a = document.activeElement
        const lost = !a || a === document.body || !a.isConnected
        if (!lost) return
        const target = opener && opener !== document.body && opener.isConnected ? opener : fallback ? document.querySelector<HTMLElement>(fallback) : null
        target?.focus()
      })
    }
  }, [fallback])
}

/** Move focus without scrolling the page twice (the caller has already scrolled) and without animating when reduced motion is asked for. */
export function scrollAndFocus(el: HTMLElement | null) {
  if (!el) return
  const reduce = window.matchMedia?.('(prefers-reduced-motion: reduce)').matches
  el.scrollIntoView({ behavior: reduce ? 'auto' : 'smooth', block: 'start' })
  if (!el.hasAttribute('tabindex')) el.setAttribute('tabindex', '-1')
  el.focus({ preventScroll: true })
}
