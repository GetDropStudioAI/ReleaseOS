// Starts the app for the e2e run on a throwaway database, through the same start.py a person uses (so the run also exercises it).
import { spawn, spawnSync } from 'node:child_process'
import { rmSync, mkdirSync } from 'node:fs'
import { dirname, join, resolve } from 'node:path'
import { fileURLToPath } from 'node:url'

const root = resolve(dirname(fileURLToPath(import.meta.url)), '..', '..')
const data = join(root, 'data', 'e2e')
rmSync(data, { recursive: true, force: true })
mkdirSync(data, { recursive: true })

const env = { ...process.env, Db__Path: join(data, 'app.db'), Backup__Directory: join(data, 'backups'), Seed__Demo: 'true', Provisioning__Enabled: 'true' }

// REOS-227: E2E_DB=postgres runs the same suite against a host on Postgres (Db:Provider=Postgres). E2E_PG_DSN is an admin postgresql:// URL (default: the local
// postgres superuser); a fresh database, reos_e2e, is dropped and created on it every run, the way the SQLite file is deleted above. Needs the psql client on PATH.
// Anything else (including unset) is the SQLite default, unchanged.
if (process.env.E2E_DB === 'postgres') {
  const admin = new URL(process.env.E2E_PG_DSN ?? 'postgresql://postgres:postgres@localhost:5432/postgres')
  const dbName = 'reos_e2e'
  const psql = (sql) => spawnSync('psql', [admin.toString(), '-v', 'ON_ERROR_STOP=1', '-qAt', '-c', sql], { encoding: 'utf8' })
  for (const sql of [`DROP DATABASE IF EXISTS ${dbName} WITH (FORCE)`, `CREATE DATABASE ${dbName}`]) {
    const r = psql(sql)
    if (r.error || r.status !== 0) { console.error(`[e2e] E2E_DB=postgres: "${sql}" failed on ${admin.host}: ${r.error?.message ?? r.stderr}`); process.exit(1) }
  }
  const app = new URL(admin); app.pathname = `/${dbName}`
  env.Db__Provider = 'Postgres'
  env.Db__Postgres__ConnectionString = app.toString()
  console.log(`[e2e] database provider: Postgres (${app.host}/${dbName}); SQLite-only specs are skipped, each with its reason`)
}
const py = process.platform === 'win32' ? ['python'] : ['python3']
const child = spawn(py[0], [join(root, 'start.py'), '--no-browser'], { cwd: root, env, stdio: 'inherit' })
// Playwright sends SIGTERM when the run ends. Ask the supervisor to stop both processes and exit only when it has, so no port is left
// held (a run started straight afterwards would otherwise reuse a server that is still shutting down).
let stopping = false
const stop = () => {
  if (stopping) return
  stopping = true
  spawn(py[0], [join(root, 'start.py'), 'stop'], { cwd: root, env, stdio: 'ignore' })
  setTimeout(() => process.exit(1), 60_000).unref()   // safety net: never hang the test run
}
process.on('SIGTERM', stop); process.on('SIGINT', stop)
child.on('exit', code => process.exit(code ?? 0))
