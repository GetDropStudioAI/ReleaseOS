import type { Reporter, TestCase, TestResult, FullResult } from '@playwright/test/reporter'

// REOS-227: lists every test skipped because it needs a SQLite-only feature, with the reason, so a Postgres run never hides them (the list reporter shows only "-").
export default class SkipReporter implements Reporter {
  private skipped = new Map<string, string[]>()
  onTestEnd(test: TestCase, result: TestResult) {
    if (result.status !== 'skipped') return
    const why = test.annotations.find(a => a.type === 'skip' && a.description?.startsWith('[sqlite-only]'))?.description
    if (!why) return
    const list = this.skipped.get(why) ?? []
    list.push(`${test.location.file.split(/[\\/]specs[\\/]/).pop()}: ${test.titlePath().slice(2).join(' › ')}`)
    this.skipped.set(why, list)
  }
  onEnd(_: FullResult) {
    if (this.skipped.size === 0) return
    let n = 0
    for (const v of this.skipped.values()) n += v.length
    console.log(`\n[skipped on Postgres: ${n} tests need a SQLite-only feature]`)
    for (const [why, tests] of this.skipped) {
      console.log(`  ${why}`)
      for (const t of tests) console.log(`    - ${t}`)
    }
  }
  printsToStdio() { return false }
}
