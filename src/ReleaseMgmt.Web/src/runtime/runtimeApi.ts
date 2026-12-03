import { del, get, post, put } from '../api.ts'
import type { ConnectionResult, RuntimeView } from './runtimeLogic.ts'

/** Everything under /runtime-settings is the Admin policy (RTE and Release Manager); the key is write-only: no call returns it. */
export const getRuntime = () => get<RuntimeView>('/api/v1/runtime-settings')
export const setPdfLicence = (tier: string) => put<RuntimeView>('/api/v1/runtime-settings/pdf-licence', { tier, confirmedEligibility: true })
export const setAiProvider = (provider: string) => put<RuntimeView>('/api/v1/runtime-settings/ai-provider', { provider })
export const saveAiKey = (key: string) => put<RuntimeView>('/api/v1/runtime-settings/ai-key', { key })
export const clearAiKey = () => del<RuntimeView>('/api/v1/runtime-settings/ai-key')
export const testAiKey = () => post<ConnectionResult>('/api/v1/runtime-settings/ai-key:test', {})
