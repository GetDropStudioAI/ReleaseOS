import AxeBuilder from '@axe-core/playwright'
import { expect, test } from '@playwright/test'
import { signIn } from './support'

// A release with no runbook steps cannot start a run. That guard is right, but the screen used to say only "The runbook has no steps to run": a dead end.
// Now the message says where steps are added and the notice has a button that opens the release.
test('starting a run on a release with no runbook steps says how to fix it, and the button opens the release', async ({ page }) => {
  await signIn(page, 'run-no-steps@example.com', 'RTE')
  const train = await page.evaluate(async () => {
    const send = async (url: string, body: unknown) => {
      const r = await fetch(url, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) })
      if (!r.ok) throw new Error(`${url}: ${r.status} ${await r.text()}`)
      return r.json() as Promise<{ id: string }>
    }
    const types = await (await fetch('/api/v1/release-types')).json() as { id: string; name: string }[]
    const prod = types.find(t => t.name === 'Production')!
    const title = `No steps ${Date.now().toString(36)}`
    const t = await send('/api/v1/trains', { title, targetReleaseDate: '2031-04-04', riskTier: 'Low', releaseTypeId: prod.id })
    const steps = await (await fetch(`/api/v1/trains/${t.id}/steps`)).json() as unknown[]
    return { id: t.id, title, steps: steps.length }
  })
  expect(train.steps, 'the new release has no steps (the test needs that)').toBe(0)

  await page.goto(`/orchestration/${train.id}/rehearsal`)
  await page.getByRole('button', { name: 'Start rehearsal run' }).click()
  const notice = page.getByRole('status').filter({ hasText: 'no steps to run' })   // the notice is a polite live region
  await expect(notice).toBeVisible()
  await expect(notice).toContainText('Runbook panel')                         // the way out is in the words
  expect((await new AxeBuilder({ page }).analyze()).violations.map(v => v.id)).toEqual([])
  await notice.getByRole('button', { name: 'Open the release to add steps' }).click()
  await expect(page).toHaveURL(new RegExp(`/trains/${train.id}`))
  await expect(page.getByRole('heading', { level: 1 })).toContainText(train.title)
})
