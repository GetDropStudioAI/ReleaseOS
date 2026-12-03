import { useCallback, useEffect, useState } from 'react'
import { getStream, type Me, type StreamRow } from '../api'
import { getGrids, type GridInfo } from '../exchangeApi'
import { errMsg } from '../format'
import { download } from '../analyticsExport.ts'
import { ApiError } from '../api'
import { DataTable, ErrorState, ExportMenu, FilterSelect, LoadingState, Panel, TwoLine, type Column } from '../ui'

/** Fetches a grid file and saves it under the name the server gave it (the session cookie goes with the request). */
async function saveGrid(url: string, fallback: string): Promise<void> {
  const r = await fetch(url)
  if (!r.ok) throw new ApiError(r.status, await r.json().catch(() => null))
  const name = /filename\*?=(?:UTF-8'')?"?([^";]+)"?/i.exec(r.headers.get('Content-Disposition') ?? '')?.[1] ?? fallback
  download(decodeURIComponent(name), await r.blob())
}

/**
 * The grid catalogue (PROJECT_SCOPE 9, REOS-49, REOS-133): every grid as CSV and XLSX. Plain links, so the browser downloads them with the session cookie.
 * Grids of the ten import kinds say so: their files re-import unchanged. A train filter narrows the grids that have one.
 */
export function GridExports({ me }: { me: Me }) {
  const [grids, setGrids] = useState<GridInfo[] | null>(null)
  const [trains, setTrains] = useState<StreamRow[]>([])
  const [train, setTrain] = useState('')
  const [error, setError] = useState<string | null>(null)
  const canAudit = me.roles.some(r => r === 'RTE' || r === 'ReleaseManager' || r === 'GovernanceOfficer')

  const load = useCallback(() => { getGrids().then(g => { setGrids(g); setError(null) }).catch(e => setError(errMsg(e))) }, [])
  useEffect(() => {
    load()
    getStream().then(setTrains).catch(() => setTrains([]))   // the filter is optional: without trains the grids still download unfiltered
  }, [load])

  const visible = (grids ?? []).filter(g => g.policy !== 'AuditRead' || canAudit)
  const href = (g: GridInfo, ext: string) => `/api/v1/exports/${g.key}.${ext}${train && g.filters.includes('train') ? `?train=${encodeURIComponent(train)}` : ''}`

  const columns: Column<GridInfo>[] = [
    { key: 'grid', header: 'Grid', cell: g => <TwoLine primary={g.label} secondary={`${g.description}${g.importKind ? ' · re-imports unchanged' : ''}`} /> },
    { key: 'dl', header: <span className="sr-only">Download</span>, cell: g => (
      <span className="ex-dl">
        <ExportMenu name={g.label} extras={[
          { id: 'csv', label: 'CSV', run: () => saveGrid(href(g, 'csv'), `${g.key}.csv`) },
          { id: 'xlsx', label: 'XLSX', run: () => saveGrid(href(g, 'xlsx'), `${g.key}.xlsx`) },
        ]} />
      </span>) },
  ]

  return (
    <Panel label="Grid catalogue" title="Grid catalogue" subtitle="Every grid as a file. CSV and XLSX." meta={
      <FilterSelect label="Train" value={train} onChange={setTrain} options={[{ value: '', label: 'All trains' }, ...trains.map(t => ({ value: t.id, label: t.title }))]} />}
      footer="Columns starting with # are read-only (ids, versions, statuses): imports skip them. Cells starting with = + − @ are escaped with a leading apostrophe so spreadsheets cannot run them.">
      {error && <ErrorState what="The grid catalogue" message={error} onRetry={load} />}
      {grids === null ? (error ? null : <LoadingState what="the grid catalogue" />)
        : <DataTable caption="Grid catalogue" columns={columns} rows={visible} rowKey={g => g.key} empty="No grids are available to you." />}
    </Panel>
  )
}
