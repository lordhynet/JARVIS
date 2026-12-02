const { test, expect } = require('@playwright/test');

// ADR 0045 browser controls: the owner sees the registry, approves only a source with a recorded terms check, and every change
// reaches Core with the current data epoch and the revision the panel showed.
test('the owner approves a checked source and the unchecked workbook offers no approval', async ({ page }) => {
  const headers = { 'X-Jarvis-Key': 'browser-test-only-key' };
  await page.goto('/'); await page.getByLabel('API key', { exact: true }).fill(headers['X-Jarvis-Key']);
  await page.getByRole('button', { name: 'Connect', exact: true }).click();
  await page.getByRole('button', { name: 'Lab sources', exact: true }).click();
  const panel = page.locator('[data-panel=sources]');
  const book = panel.locator('[data-source="google-sre-book"]');
  const workbook = panel.locator('[data-source="google-sre-workbook"]');
  await expect(book.getByText('Site Reliability Engineering (2017) · Proposed')).toBeVisible();
  await expect(book.getByText(/Terms: CC BY-NC-ND 4.0/)).toBeVisible();
  await expect(workbook.getByText('No terms check recorded: link only.')).toBeVisible();
  await expect(workbook.getByRole('button', { name: 'Approve', exact: true })).toHaveCount(0);

  await book.getByRole('button', { name: 'Approve', exact: true }).click();
  await expect(book.getByText('Site Reliability Engineering (2017) · Approved')).toBeVisible();
  await expect(book.getByText(/may be fetched/)).toBeVisible();
  const sources = await (await page.request.get('/api/lab/v1/sources', { headers })).json();
  const approved = sources.find(s => s.key === 'google-sre-book');
  expect(approved.state).toBe('Approved'); expect(approved.revision).toBe(2);

  // A change without the data epoch is refused by Core, so the panel's epoch header is what made the approval possible.
  const bare = await page.request.post('/api/lab/v1/sources/google-sre-book/actions', { headers, data: { action: 'Pause', baseRevision: 2 } });
  expect(bare.status()).toBe(428);

  await book.getByRole('button', { name: 'Pause', exact: true }).click();
  await expect(book.getByText('Site Reliability Engineering (2017) · Paused')).toBeVisible();
});
