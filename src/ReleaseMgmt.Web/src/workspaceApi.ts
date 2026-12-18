import { del, get, patch, post } from './api'
import type { WorkspaceChoice } from './workspace'

/** The people of the current workspace with the role held here (not the account's sign-in role) and the membership's Version for If-Match (REOS-106). */
export interface MemberRow { userId: string; email: string; displayName: string; handle: string | null; isActive: boolean; role: string; addedAt: string; version: number }

export const ROLE_OPTIONS = [
  { value: 'Viewer', label: 'Viewer' }, { value: 'RTE', label: 'RTE' }, { value: 'ReleaseManager', label: 'Release Manager' }, { value: 'GovernanceOfficer', label: 'Governance Officer' },
]
export const roleLabel = (role: string) => ROLE_OPTIONS.find(r => r.value === role)?.label ?? role

export const getWorkspaces = () => get<WorkspaceChoice[]>('/api/v1/workspaces')
export const createWorkspace = (body: { name: string; slug: string; region: string }) => post<WorkspaceChoice>('/api/v1/workspaces', body)
export const getMembers = () => get<MemberRow[]>('/api/v1/workspace/members')
export const addMember = (body: { email: string; displayName: string; role: string }) => post<MemberRow>('/api/v1/workspace/members', body)
export const setMemberRole = (m: MemberRow, role: string) => patch<MemberRow>(`/api/v1/workspace/members/${encodeURIComponent(m.userId)}`, { role }, m.version)
export const removeMember = (m: MemberRow) => del<MemberRow>(`/api/v1/workspace/members/${encodeURIComponent(m.userId)}`, m.version)

// REOS-221: provisioning a tenant with a region (the operator only; the panel is shown only when the host has Provisioning:Enabled and the caller is the operator).
export type TenantRegionForm = { enabled: boolean; regions: { id: string; label: string }[]; stackRegion: string | null }
export type ProvisionedTenant = { id: string; name: string; slug: string; region: string; workspaceId: string; adminEmail: string; residencyEnforced: boolean }
export const getTenantRegions = () => get<TenantRegionForm>('/api/v1/tenants/regions')
export const provisionTenant = (body: { name: string; slug: string; region: string; adminEmail: string; adminName: string }) => post<ProvisionedTenant>('/api/v1/tenants', body)
