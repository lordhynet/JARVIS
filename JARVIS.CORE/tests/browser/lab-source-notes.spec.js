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

// E216-1: note A reaches Core but its answer is lost; an invalid note on another source is refused; retrying A unchanged reuses A's
// request id, so Core replays it and A is stored once. B's refusal ends only B's request.
test('a refused note on one source keeps the retry id of another source note', async ({ page }, testInfo) => {
  const headers = { 'X-Jarvis-Key': 'browser-test-only-key' };
  const mine = `Lost answer ${testInfo.project.name} ${Date.now()}`;
  const ids = []; let dropNext = true;
  await page.route(url => url.pathname === '/api/lab/v1/sources/google-sre-book/notes', async route => {
    if (route.request().method() !== 'POST') return route.continue();
    ids.push(route.request().postDataJSON().requestId);
    if (dropNext) { dropNext = false; await route.fetch(); return route.abort('connectionreset'); }   // committed, answer lost
    return route.continue();
  });

  await page.goto('/'); await page.getByLabel('API key', { exact: true }).fill(headers['X-Jarvis-Key']);
  await page.getByRole('button', { name: 'Connect', exact: true }).click();
  await page.getByRole('button', { name: 'Lab sources', exact: true }).click();
  const panel = page.locator('[data-panel=sources]');
  const book = panel.locator('[data-source="google-sre-book"]'), workbook = panel.locator('[data-source="google-sre-workbook"]');
  await book.getByRole('button', { name: 'Notes', exact: true }).click();
  await workbook.getByRole('button', { name: 'Notes', exact: true }).click();
  const a = book.locator('[data-notes="google-sre-book"]'), b = workbook.locator('[data-notes="google-sre-workbook"]');
  await expect(a.getByRole('heading', { name: 'Notes' })).toBeVisible();
  await expect(b.getByRole('heading', { name: 'Notes' })).toBeVisible();

  await a.getByLabel('Note', { exact: true }).fill(mine);
  await a.getByLabel('Video address', { exact: true }).fill('https://sre.google/sre-book/talks/lost');
  await a.getByLabel('Time in seconds', { exact: true }).fill('60');
  const refused = page.waitForResponse(r => new URL(r.url()).pathname === '/api/lab/v1/sources/google-sre-workbook/notes' && r.request().method() === 'POST');
  await a.getByRole('button', { name: 'Add note', exact: true }).click();
  await expect.poll(() => ids.length).toBe(1);

  await b.getByLabel('Note', { exact: true }).fill('Out of range');
  await b.getByLabel('Video address', { exact: true }).fill('https://sre.google/workbook/talks/x');
  await b.getByLabel('Time in seconds', { exact: true }).fill('-1');
  await b.getByRole('button', { name: 'Add note', exact: true }).click();
  expect((await refused).status()).toBe(400);

  await a.getByRole('button', { name: 'Add note', exact: true }).click();   // the unchanged retry
  await expect(a.locator('[data-note]').filter({ hasText: mine })).toHaveCount(1);
  expect(ids.length).toBe(2);
  expect(ids[1]).toBe(ids[0]);
  const stored = (await (await page.request.get('/api/lab/v1/sources/google-sre-book/notes', { headers })).json()).notes.filter(n => n.text === mine);
  expect(stored.length).toBe(1);
  await a.locator('[data-note]').filter({ hasText: mine }).getByRole('button', { name: 'Delete', exact: true }).click();
  await expect(a.locator('[data-note]').filter({ hasText: mine })).toHaveCount(0);
});
