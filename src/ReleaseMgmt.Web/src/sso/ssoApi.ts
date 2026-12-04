import { del, get, post, put } from '../api.ts'
import type { Cert, Idp, Mapping, SaveProvider, ScimToken, SsoState } from './ssoLogic.ts'

/** Single sign-on and SCIM settings of the signed-in person's tenant (REOS-200). Policies.Admin. No call returns a secret: the client secret is write-only and a SCIM token is returned once, at creation. */
export const getSso = () => get<SsoState>('/api/v1/sso')
export const saveProvider = (b: SaveProvider, version?: number) => put<Idp>('/api/v1/sso/provider', { ...b, defaultWorkspaceId: b.defaultWorkspaceId || null }, version)
export const importMetadata = (xml: string) => post<Idp>('/api/v1/sso/provider:import-metadata', { xml })
export const activate = (version: number) => post<Idp>('/api/v1/sso/provider:activate', undefined, version)
export const disable = (version: number) => post<Idp>('/api/v1/sso/provider:disable', undefined, version)
export const enforce = (version: number) => post<Idp>('/api/v1/sso/provider:enforce', undefined, version)
export const unenforce = (version: number) => post<Idp>('/api/v1/sso/provider:unenforce', undefined, version)
export const setSecret = (secret: string) => put<Idp>('/api/v1/sso/oidc-secret', { secret })
export const clearSecret = () => del<Idp>('/api/v1/sso/oidc-secret')
export const addCertificate = (pem: string) => post<Cert>('/api/v1/sso/certificates', { pem })
export const retireCertificate = (id: string, version: number) => post<Cert>(`/api/v1/sso/certificates/${id}:retire`, undefined, version)
export const setMapping = (group: string, role: string) => put<Mapping>('/api/v1/sso/mappings', { group, role })
export const deleteMapping = (id: string, version: number) => del<boolean>(`/api/v1/sso/mappings/${id}`, version)
export const createScimToken = (name: string, expiresAt: string | null) => post<{ token: ScimToken; secret: string }>('/api/v1/sso/scim-tokens', { name, expiresAt })
export const revokeScimToken = (id: string, version: number) => del<ScimToken>(`/api/v1/sso/scim-tokens/${id}`, version)
