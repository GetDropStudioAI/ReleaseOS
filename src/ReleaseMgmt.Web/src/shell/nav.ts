import type { Route } from '../route'

/**
 * The sidebar's destinations (REOS-94, Figma node 6:4719), in the design's order. A destination with no screen yet opens a placeholder (`placeholder`),
 * never a 404. Screens that exist but that the design does not place (My work, Analytics, Templates, ...) are kept reachable in two extra places
 * (QUESTIONS Q-094a): after the design's Management items, and in a "More" group. Sync health is the control-plane card in the sidebar footer; the
 * Inbox is the bell in the utility bar.
 */
export type View = Route['view']
export type IconName = 'layout-dashboard' | 'calendar-days' | 'layers' | 'workflow' | 'shield-check' | 'activity' | 'history' | 'credit-card'
/** `module`: an add-on module's entry (REOS-174, D56): present only while that module is enabled in the workspace. */
export interface NavItem { view: View; label: string; icon?: IconName; placeholder?: string; need?: 'admin' | 'audit'; module?: string }
export interface NavGroup { id: 'workspace' | 'management' | 'more'; label?: string; items: NavItem[] }

export const NAV: NavGroup[] = [
  {
    id: 'workspace', label: 'Workspace', items: [
      { view: 'overview', label: 'Overview', icon: 'layout-dashboard' },
      { view: 'calendar', label: 'Portfolio & calendar', icon: 'calendar-days' },
      { view: 'trains', label: 'Releases', icon: 'layers' },
      { view: 'orchestration', label: 'Orchestration', icon: 'workflow' },
      { view: 'approvals', label: 'Approvals', icon: 'shield-check' },
      { view: 'deployments', label: 'Deployments', icon: 'activity' },
      { view: 'audit', label: 'Audit history', icon: 'history', need: 'audit' },
    ],
  },
  {
    id: 'management', items: [
      { view: 'services', label: 'Service catalog' },
      { view: 'environments', label: 'Environments' },
      { view: 'admin', label: 'Teams & settings', need: 'admin' },
      { view: 'runtime-settings', label: 'Runtime settings', need: 'admin' },   // REOS-212: the PDF licence and the AI credential, Admin only
      { view: 'tenant-secrets', label: 'Tenant secrets', need: 'admin' },   // REOS-202: the tenant's encryption keys (rotate, re-wrap, re-encrypt, shred) and who touched a secret; Admin only
      { view: 'observability', label: 'Observability', need: 'admin', module: 'observability' },   // REOS-206: the tenant's SLOs, error budget, quota and alerts; behind the Observability module
      { view: 'data-quality', label: 'Data quality' },   // REOS-218: findings about missing or stale data; every role reads, the badge is for people who may act
      { view: 'templates', label: 'Templates' },
      { view: 'library', label: 'Comm library' },
      { view: 'connectors', label: 'Connectors', need: 'admin' },
      { view: 'cab', label: 'Change advisory board', module: 'cab' },   // REOS-174 gates it, REOS-176 builds the change request screens (src/cab)
      { view: 'ai', label: 'AI assistant', placeholder: 'ai', module: 'ai' },
      { view: 'drafts', label: 'Drafted notes and messages', module: 'ai' },   // REOS-188: release notes and stakeholder messages drafted by AI for a person to review; behind the AI module
      { view: 'billing', label: 'Billing', icon: 'credit-card', need: 'admin' },   // REOS-203 (D57): plans, usage against the limits, seats, add-ons, credit packs, invoices; Admin only. /pricing is the public price list
      { view: 'offboarding', label: 'Offboarding', need: 'admin' },   // REOS-205: export the organisation's data, work the checklist, record a deletion request, read the deletion certificate; Admin only, and the page says so when the host has it off
      { view: 'integrations', label: 'Integrations', need: 'admin' },   // REOS-165: API tokens (REOS-162) and webhooks (REOS-164) in one page; /api-tokens and /webhooks still open on their own
      { view: 'ai-inventory', label: 'AI inventory', need: 'audit' },   // REOS-184 (D58): core, not behind the AI module: a reviewer reads what AI did even after it is switched off
    ],
  },
  { id: 'more', label: 'More', items: [{ view: 'work', label: 'My work' }, { view: 'leadership', label: 'Leadership' }, { view: 'gates', label: 'Gate board' }, { view: 'milestones', label: 'Milestones' }, { view: 'analytics', label: 'Analytics' }, { view: 'importexport', label: 'Imports & exports' }] },
]

/** Pages reached outside the sidebar lists, with the names the breadcrumb, the document title and Jump to use. */
const OTHER: Partial<Record<View, string>> = { 'api-tokens': 'API tokens', webhooks: 'Webhooks', sync: 'Sync health', inbox: 'Inbox', 'notification-settings': 'Notification settings', gallery: 'Component gallery' }

export const canAdmin = (roles: string[]) => roles.includes('RTE') || roles.includes('ReleaseManager')
export const canAudit = (roles: string[]) => roles.some(r => r === 'RTE' || r === 'ReleaseManager' || r === 'GovernanceOfficer')

/**
 * The groups as this person sees them: items needing a role they do not hold are left out (the pages refuse them anyway), and so are an add-on module's items unless the module is
 * enabled (REOS-174). `modules` is the set of enabled module keys; null while it is not known yet, when no module's entry is shown (the core never waits for it).
 */
export function navFor(roles: string[], modules: ReadonlySet<string> | null = null): NavGroup[] {
  const allowed = (i: NavItem) => (i.need === undefined || (i.need === 'admin' ? canAdmin(roles) : canAudit(roles))) && (i.module === undefined || (modules?.has(i.module) ?? false))
  return NAV.map(g => ({ ...g, items: g.items.filter(allowed) }))
}

/** The module a page belongs to, if it belongs to one: its page is Page not found while the module is off. */
export function moduleOfView(view: View): string | undefined {
  for (const g of NAV) for (const i of g.items) if (i.view === view) return i.module
  return undefined
}

export const pathOf = (view: View) => (view === 'trains' ? '/' : `/${view}`)

/** The page's name: sidebar label, or the name of a page reached another way. */
export function pageName(view: View): string {
  for (const g of NAV) for (const i of g.items) if (i.view === view) return i.label
  return OTHER[view] ?? view
}

/** Destinations Jump to offers by name (every page this person can open). */
export function jumpTargets(roles: string[], modules: ReadonlySet<string> | null = null): { name: string; view: View }[] {
  const fromNav = navFor(roles, modules).flatMap(g => g.items.filter(i => i.view !== 'trains').map(i => ({ name: i.label, view: i.view })))
  return [...fromNav, { name: 'Sync health', view: 'sync' }, { name: 'Inbox', view: 'inbox' }, { name: 'Notification settings', view: 'notification-settings' }]
}

export function placeholderOf(view: View): string | undefined {
  for (const g of NAV) for (const i of g.items) if (i.view === view) return i.placeholder
  return undefined
}
