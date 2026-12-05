const { test, expect } = require('@playwright/test');

// ADR 0054 browser slice: the owner adds a video note to a source, sees the transcript-unavailable line and the timed link, edits it in
// place and deletes it. Every write reaches Core with the current data epoch. The desktop and mobile projects share one Core, so each
// run uses its own note text.
test('the owner adds, edits and deletes a video note on a source', async ({ page }, testInfo) => {
  const headers = { 'X-Jarvis-Key': 'browser-test-only-key' };
  const mine = `Retries at this point ${testInfo.project.name} ${Date.now()}`;
  const writes = [];
  page.on('request', request => {
    if (request.method() !== 'GET' && /\/api\/lab\/v1\/(sources\/[^/]+\/notes|notes\/)/.test(request.url())) writes.push(request.headers()['x-jarvis-data-epoch']);
  });

  // Start from a known state: the book proposed (link-only), so its link is permitted whatever another spec left it as.
  const actions = '/api/lab/v1/sources/google-sre-book/actions';
  const readBook = async () => (await (await page.request.get('/api/lab/v1/sources', { headers })).json()).find(s => s.key === 'google-sre-book');
  const current = String((await (await page.request.get('/api/privacy/status', { headers })).json()).epoch);
  const start = await readBook();
  if (start.state !== 'Proposed')
    expect((await page.request.post(actions, { headers: { ...headers, 'X-Jarvis-Data-Epoch': current }, data: { action: 'RestoreToProposed', baseRevision: start.revision } })).ok()).toBe(true);

  await page.goto('/'); await page.getByLabel('API key', { exact: true }).fill(headers['X-Jarvis-Key']);
  await page.getByRole('button', { name: 'Connect', exact: true }).click();
  await page.getByRole('button', { name: 'Lab sources', exact: true }).click();
  const book = page.locator('[data-panel=sources] [data-source="google-sre-book"]');
  await book.getByRole('button', { name: 'Notes', exact: true }).click();
  const notes = book.locator('[data-notes="google-sre-book"]');
  await expect(notes.getByRole('heading', { name: 'Notes' })).toBeVisible();

  await notes.getByLabel('Note', { exact: true }).fill(mine);
  await notes.getByLabel('Video address', { exact: true }).fill('https://sre.google/sre-book/talks/retries');
  await notes.getByLabel('Time in seconds', { exact: true }).fill('754');
  await notes.getByRole('button', { name: 'Add note', exact: true }).click();
  const card = notes.locator('[data-note]').filter({ hasText: mine });
  await expect(card).toBeVisible();
  await expect(card.getByText('Transcript unavailable: JARVIS hasn\'t seen this video. At 754 s.')).toBeVisible();
  // The book is never excluded here, so its link is permitted: the timed link is shown (never a quote in the address).
  await expect(card.getByRole('link', { name: 'Open the source' })).toHaveAttribute('href', 'https://sre.google/sre-book/talks/retries?t=754');

  await card.getByRole('button', { name: 'Edit', exact: true }).click();
  await card.getByLabel('Edit note', { exact: true }).fill(`${mine} (edited)`);
  await card.getByRole('button', { name: 'Save note', exact: true }).click();
  const edited = notes.locator('[data-note]').filter({ hasText: `${mine} (edited)` });
  await expect(edited).toBeVisible();

  await edited.getByRole('button', { name: 'Delete', exact: true }).click();
  await expect(notes.locator('[data-note]').filter({ hasText: mine })).toHaveCount(0);

  const epoch = String((await (await page.request.get('/api/privacy/status', { headers })).json()).epoch);
  expect(writes.length).toBe(3);
  expect(writes.every(value => value === epoch)).toBe(true);
});
