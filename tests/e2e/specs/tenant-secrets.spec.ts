import AxeBuilder from '@axe-core/playwright'
import { expect, test, type Page } from '@playwright/test'
import { openPage, primaryNav, signIn } from './support'

// REOS-202 step 3: Tenant secrets. An administrator (RTE or Release Manager) sees the tenant's encryption keys, rotates the data key after a confirmation, and can start a shred, which wants the tenant's slug typed
// back and a reason before its button turns on. Admin only: everyone else gets 403 and no screen. The page never shows a key or a secret.
// The e2e database is shared with the other specs and its default tenant holds the connector credentials they use, so the shred itself is NOT confirmed here (it would destroy them for the rest of the run): the dialog's
// guard is asserted and the dialog is cancelled. Completing a shred (state, audit rows, final) is proved against another tenant in TenantSecretsApiTests.

const TAGS = ['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'best-practice']
const stamp = Date.now() % 1_000_000
const CANARY = `e2e-tenant-secret-${stamp}`

async function scan(page: Page, where: string) {
  const r = await new AxeBuilder({ page }).withTags(TAGS).analyze()
  const bad = r.violations.filter(v => v.impact === 'serious' || v.impact === 'critical')
  expect(bad, `axe on ${where}: ${bad.map(v => `${v.id}: ${v.nodes.slice(0, 3).map(n => n.target.join(' ')).join(', ')}`).join('; ')}`).toEqual([])
}

const heading = (page: Page) => page.getByRole('heading', { level: 1, name: 'Tenant secrets' })
const keysPanel = (page: Page) => page.getByRole('region', { name: 'Encryption keys' })
const accessPanel = (page: Page) => page.getByRole('region', { name: 'Recent access' })

for (const scheme of ['light', 'dark'] as const) {
  test.describe(`${scheme} theme`, () => {
    test.use({ colorScheme: scheme })

    test('an administrator sees the keys, rotates after a confirmation, and a shred needs the slug and a reason', async ({ page }) => {
      await signIn(page, `ts-rte-${scheme}-${stamp}@example.com`, 'RTE')
      // A credential gives the default tenant its first key (it is created when the first secret is saved); the value must never reach the page.
      await page.request.put('/api/v1/connectors/Jira', { data: { baseUrl: 'https://acme.atlassian.net' } })   // refused as stale on the second theme's run: the connector is already configured
      expect((await page.request.put('/api/v1/connectors/Jira/credentials', { data: { kind: 'ApiToken', username: 'u@example.com', secret: CANARY } })).ok()).toBeTruthy()

      await primaryNav(page).getByRole('link', { name: 'Tenant secrets' }).click()
      await expect(heading(page)).toBeVisible()
      await expect(page).toHaveTitle('Tenant secrets · ReleaseOS')
      await expect(page).toHaveURL(/\/tenant-secrets$/)
      await expect(page.getByRole('navigation', { name: 'Breadcrumb' })).toContainText('Tenant secrets')

      // The key table: status is a dot and words; versions and times in UTC with the local time beside.
      const keys = keysPanel(page)
      const table = keys.getByRole('table', { name: 'Tenant encryption keys' })
      await expect(table.locator('tbody tr').first()).toBeVisible()
      await expect(keys.locator('.os-panel-meta .os-chip')).toContainText('Active: version')
      await expect(table.locator('tbody .os-chip', { hasText: 'Active' })).toHaveCount(1)
      await expect(table.locator('tbody tr').filter({ hasText: 'Active' }).locator('td').nth(4)).toContainText('UTC')
      await expect(keys.getByText('Local (this host')).toBeVisible()
      await expect(page.locator('input[type=checkbox], [role=switch]')).toHaveCount(0)
      const before = await table.locator('tbody tr').count()
      const activeText = (await keys.locator('.os-panel-meta .os-chip').textContent()) ?? ''
      const version = Number(/version (\d+)/.exec(activeText)![1])
      await scan(page, `tenant secrets (${scheme})`)

      // Access log: names only.
      const log = accessPanel(page).getByRole('table', { name: 'Recent secret access' })
      await expect(log.locator('tbody tr').first()).toBeVisible()
      await expect(log).toContainText('connector:Jira')
      await expect(log.locator('tbody td').nth(0)).toContainText('UTC')

      // Rotate asks first. Cancel changes nothing.
      const rotate = keys.getByRole('button', { name: 'Rotate data key…' })
      await rotate.click()
      const dialog = page.getByRole('dialog', { name: 'Rotate the data key?' })
      await expect(dialog).toContainText('the retired key still decrypts them')
      await expect(dialog).toContainText('Nothing stops')
      await scan(page, `rotate confirmation dialog (${scheme})`)
      await dialog.getByRole('button', { name: 'Cancel' }).click()
      await expect(dialog).toBeHidden()
      await expect(table.locator('tbody tr')).toHaveCount(before)
      await expect(rotate).toBeFocused()

      // Confirm: a new active version, the old one retired, announced in words.
      await rotate.click()
      await dialog.getByRole('button', { name: 'Rotate data key' }).click()
      await expect(dialog).toBeHidden()
      await expect(keys.getByRole('status').filter({ hasText: 'Data key rotated' })).toContainText(`Version ${version + 1} is now the active key`)
      await expect(keys.locator('.os-panel-meta .os-chip')).toHaveText(`Active: version ${version + 1}`)
      await expect(table.locator('tbody tr')).toHaveCount(before + 1)
      await expect(table.locator('tbody tr').nth(before - 1)).toContainText('Retired')   // oldest first: the key that was active is the last of the old rows
      await expect(log).toContainText('Rotated')
      await scan(page, `tenant secrets after a rotation (${scheme})`)

      // Re-encrypt: the credential saved under the old key moves to the new one, and the page says how many.
      await keys.getByRole('button', { name: 'Re-encrypt secrets' }).click()
      await expect(keys.getByRole('status').filter({ hasText: 'Secrets re-encrypted' })).toBeVisible()
      await keys.getByRole('button', { name: 'Re-wrap with a new key-encryption key' }).click()
      await expect(keys.getByRole('status').filter({ hasText: 'Keys re-wrapped' })).toBeVisible()

      // Shred: the dialog says what it destroys, the button is off until the slug is typed back AND a reason is given, and Cancel destroys nothing.
      await keys.getByRole('button', { name: 'Shred tenant keys…' }).click()
      const shred = page.getByRole('dialog', { name: /^Shred the keys of / })
      await expect(shred).toBeVisible()
      await expect(shred).toContainText('This cannot be undone')
      await expect(shred).toContainText('unreadable, for good')
      await expect(shred.locator('input[type=checkbox], [role=switch]')).toHaveCount(0)
      const go = shred.getByRole('button', { name: 'Destroy keys for good' })
      await expect(go).toBeDisabled()
      await expect(go).toHaveAttribute('aria-describedby', /.+/)
      await expect(shred.getByRole('status')).toContainText('Type default to enable the button')
      await scan(page, `shred confirmation dialog (${scheme})`)
      const slug = shred.getByLabel(/Type the tenant's slug/)
      const reason = shred.getByLabel(/^Reason/)
      await slug.fill('defaul')
      await reason.fill('Test only; this dialog is cancelled')
      await expect(go).toBeDisabled()   // a wrong slug is not enough, a reason alone is not enough
      await slug.fill('default')
      await expect(go).toBeEnabled()
      await expect(shred.getByRole('status')).toContainText('button is on')
      await reason.fill('')
      await expect(go).toBeDisabled()
      await expect(shred.getByRole('status')).toContainText('Give a reason')
      await shred.getByRole('button', { name: 'Cancel' }).click()
      await expect(shred).toBeHidden()
      await expect(keys.locator('.os-panel-meta .os-chip')).toContainText('Active: version')   // nothing was destroyed

      // No key, no secret and no wrapped key on the page.
      const html = await page.content()
      expect(html).not.toContain(CANARY)
      expect(html).not.toContain('REOSENV1')
      expect(html).not.toMatch(/wrappedDataKey/i)
    })
  })
}

test('anyone but an administrator gets 403 from the API and no Tenant secrets screen', async ({ page }) => {
  const calls: string[] = []
  page.on('request', r => { const p = new URL(r.url()).pathname; if (p.startsWith('/api/v1/tenant-secrets')) calls.push(`${r.method()} ${p}`) })
  await signIn(page, `ts-gov-${stamp}@example.com`, 'GovernanceOfficer')
  await expect(primaryNav(page).getByRole('link', { name: 'Tenant secrets' })).toHaveCount(0)
  await openPage(page, '/tenant-secrets')
  await expect(heading(page)).toBeVisible()
  await expect(page.getByText(/Release Train Engineers and Release Managers/).first()).toBeVisible()
  await expect(keysPanel(page)).toHaveCount(0)
  expect(calls).toEqual([])   // the screen asked for nothing
  for (const [method, url] of [['get', '/keys'], ['get', '/access-log'], ['post', '/keys:rotate'], ['post', '/keys:rewrap'], ['post', '/keys:sweep'], ['post', '/keys:shred']] as const) {
    const r = await page.request.fetch(`/api/v1/tenant-secrets${url}`, { method, data: method === 'post' ? { confirmSlug: 'default', reason: 'x' } : undefined })
    expect(r.status(), `${method} ${url}`).toBe(403)
  }
})
