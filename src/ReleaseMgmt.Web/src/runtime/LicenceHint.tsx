import type { MouseEvent } from 'react'
import { LICENCE_PATH, isAdminRole, isLicenceProblem } from './runtimeLogic.ts'

/** Opens a page of the single-page app from anywhere: pushes the address and tells the router (it listens for popstate). Falls back to a normal link when modified (new tab). */
function open(e: MouseEvent<HTMLAnchorElement>) {
  if (e.metaKey || e.ctrlKey || e.shiftKey || e.button !== 0) return
  e.preventDefault()
  window.history.pushState(null, '', LICENCE_PATH)
  window.dispatchEvent(new PopStateEvent('popstate'))
}

/**
 * REOS-212: what to do about a PDF export refused for its licence. An administrator gets a link to Runtime settings; anyone else is told to ask one (they cannot open the screen, so no link).
 * Renders nothing for any other message.
 */
export function LicenceHint({ message, roles }: { message: string | null | undefined; roles: string[] }) {
  if (!isLicenceProblem(message)) return null
  return isAdminRole(roles)
    ? <> <a className="os-link" href={LICENCE_PATH} onClick={open}>Open Runtime settings</a></>
    : <> Ask an administrator to set the PDF licence.</>
}
