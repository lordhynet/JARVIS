const { test, expect } = require('@playwright/test');

// ADR 0045 browser controls: the owner sees the registry, approves only a source with a recorded terms check, and every change
// reaches Core with the current data epoch and the revision the panel showed.
test('the owner approves a checked source and the unchecked workbook offers no approval', async ({ page }) => {
  const headers = { 'X-Jarvis-Key': 'browser-test-only-key' };
  const actions = '/api/lab/v1/sources/google-sre-book/actions';
  const readBook = async () => (await (await page.request.get('/api/lab/v1/sources', { headers })).json()).find(s => s.key === 'google-sre-book');
  // The desktop and mobile projects share one Core, so start from a known state: the book proposed.
  const epoch = String((await (await page.request.get('/api/privacy/status', { headers })).json()).epoch);
  let start = await readBook();
  if (start.state !== 'Proposed') {
    const reset = await page.request.post(actions, { headers: { ...headers, 'X-Jarvis-Data-Epoch': epoch }, data: { action: 'RestoreToProposed', baseRevision: start.revision } });
    expect(reset.ok()).toBe(true); start = await readBook();
  }
  expect(start.state).toBe('Proposed');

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
  const approved = await readBook();
  expect(approved.state).toBe('Approved'); expect(approved.revision).toBe(start.revision + 1);

  // A change without the data epoch is refused by Core, so the panel's epoch header is what made the approval possible.
  const bare = await page.request.post(actions, { headers, data: { action: 'Pause', baseRevision: approved.revision } });
  expect(bare.status()).toBe(428);

  await book.getByRole('button', { name: 'Pause', exact: true }).click();
  await expect(book.getByText('Site Reliability Engineering (2017) · Paused')).toBeVisible();
});

// SRC1: a change carries the data epoch the panel loaded with, never a fresh one, so a view from before an erasure is refused.
test('a source change carries the epoch the panel loaded and a stale view is refused', async ({ page }) => {
  const headers = { 'X-Jarvis-Key': 'browser-test-only-key' };
  const actions = '/api/lab/v1/sources/google-sre-book/actions';
  const readBook = async () => (await (await page.request.get('/api/lab/v1/sources', { headers })).json()).find(s => s.key === 'google-sre-book');
  const epoch = (await (await page.request.get('/api/privacy/status', { headers })).json()).epoch;
  let start = await readBook();
  if (start.state !== 'Proposed') {
    await page.request.post(actions, { headers: { ...headers, 'X-Jarvis-Data-Epoch': String(epoch) }, data: { action: 'RestoreToProposed', baseRevision: start.revision } });
    start = await readBook();
  }
  // While "stale" is on, the page is told a data epoch that isn't Core's current one, as a tab from before an erasure would hold.
  let stale = true;
  await page.route('**/api/privacy/status', async route => {
    const response = await route.fetch(); const body = await response.json();
    await route.fulfill({ response, json: stale ? { ...body, epoch: body.epoch + 7 } : body });
  });
  await page.goto('/'); await page.getByLabel('API key', { exact: true }).fill(headers['X-Jarvis-Key']);
  await page.getByRole('button', { name: 'Connect', exact: true }).click();
  await page.getByRole('button', { name: 'Lab sources', exact: true }).click();
  const book = page.locator('[data-panel=sources] [data-source="google-sre-book"]');
  await expect(book.getByText('Site Reliability Engineering (2017) · Proposed')).toBeVisible();

  const sent = [];
  page.on('request', request => { if (request.url().includes('/api/')) sent.push({ url: new URL(request.url()).pathname, epoch: request.headers()['x-jarvis-data-epoch'] }); });
  await book.getByRole('button', { name: 'Approve', exact: true }).click();
  await expect.poll(() => sent.some(r => r.url === actions)).toBe(true);
  const action = sent.find(r => r.url === actions);
  expect(action.epoch).toBe(String(epoch + 7));                                   // the loaded epoch, not a fresh one
  expect(sent.slice(0, sent.indexOf(action)).some(r => r.url === '/api/privacy/status')).toBe(false);   // not re-read on the click
  await expect(book.getByText('Site Reliability Engineering (2017) · Proposed')).toBeVisible();          // Core refused it
  expect((await readBook()).revision).toBe(start.revision);

  // After a refresh with the real epoch, the same click works.
  stale = false;
  await page.locator('[data-panel=sources]').getByRole('button', { name: 'Refresh sources', exact: true }).click();
  await book.getByRole('button', { name: 'Approve', exact: true }).click();
  await expect(book.getByText('Site Reliability Engineering (2017) · Approved')).toBeVisible();
});

// ADR 0047: the fetch form appears only for an approved, fetchable source; the request carries owner step-up, the loaded data
// epoch and a request id that is reused on retry; Core refuses while fetching is switched off (the test server's default).
test('the fetch form sends an owner step-up request and shows the refusal while fetching is off', async ({ page }) => {
  const headers = { 'X-Jarvis-Key': 'browser-test-only-key' };
  const actions = '/api/lab/v1/sources/google-sre-book/actions';
  const fetchPath = '/api/lab/v1/sources/google-sre-book/fetch';
  const readBook = async () => (await (await page.request.get('/api/lab/v1/sources', { headers })).json()).find(s => s.key === 'google-sre-book');
  const epoch = String((await (await page.request.get('/api/privacy/status', { headers })).json()).epoch);
  let book = await readBook();
  if (book.state !== 'Proposed') {
    await page.request.post(actions, { headers: { ...headers, 'X-Jarvis-Data-Epoch': epoch }, data: { action: 'RestoreToProposed', baseRevision: book.revision } });
    book = await readBook();
  }
  await page.goto('/'); await page.getByLabel('API key', { exact: true }).fill(headers['X-Jarvis-Key']);
  await page.getByLabel('Owner key (optional)', { exact: true }).fill('browser-test-only-owner-management-123456789');
  await page.getByRole('button', { name: 'Connect', exact: true }).click();
  await page.getByRole('button', { name: 'Lab sources', exact: true }).click();
  const row = page.locator('[data-panel=sources] [data-source="google-sre-book"]');
  await expect(row.getByText('Site Reliability Engineering (2017) · Proposed')).toBeVisible();
  await expect(row.getByRole('button', { name: 'Fetch this page', exact: true })).toHaveCount(0);       // not approved: no fetch form
  await row.getByRole('button', { name: 'Approve', exact: true }).click();
  await expect(row.getByText('Site Reliability Engineering (2017) · Approved')).toBeVisible();

  const sent = [];
  page.on('request', request => { if (new URL(request.url()).pathname === fetchPath) sent.push({ headers: request.headers(), body: request.postDataJSON() }); });
  await row.getByLabel('Page address for google-sre-book').fill('https://sre.google/sre-book/postmortem-culture/');
  await row.getByRole('button', { name: 'Fetch this page', exact: true }).click();
  await expect(row.getByText('Fetching Lab sources is switched off on this Core.')).toBeVisible();
  await row.getByRole('button', { name: 'Fetch this page', exact: true }).click();
  await expect.poll(() => sent.length).toBe(2);
  expect(sent[0].headers['x-jarvis-owner-key']).toBeTruthy();
  expect(sent[0].headers['x-jarvis-data-epoch']).toBe(epoch);
  expect(sent[0].body.url).toBe('https://sre.google/sre-book/postmortem-culture/');
  expect(sent[0].body.requestId).toMatch(/^[0-9a-f-]{36}$/);
  expect(sent[1].body.requestId).toBe(sent[0].body.requestId);                                        // an unanswered request keeps its id
  expect((await (await page.request.get('/api/privacy/export', { headers: { ...headers, 'X-Jarvis-Owner-Key': 'browser-test-only-owner-management-123456789' } })).json()).labIngestionRequests).toBeUndefined();
});

// FORM1: after a conflict (409) Core will never answer that request id, so the next click takes a new one; a 503 keeps it.
test('a conflict makes the fetch form take a new request id', async ({ page }) => {
  const headers = { 'X-Jarvis-Key': 'browser-test-only-key' };
  const actions = '/api/lab/v1/sources/google-sre-book/actions';
  const readBook = async () => (await (await page.request.get('/api/lab/v1/sources', { headers })).json()).find(s => s.key === 'google-sre-book');
  const epoch = String((await (await page.request.get('/api/privacy/status', { headers })).json()).epoch);
  let book = await readBook();
  if (book.state !== 'Approved') {
    if (book.state !== 'Proposed') { await page.request.post(actions, { headers: { ...headers, 'X-Jarvis-Data-Epoch': epoch }, data: { action: 'RestoreToProposed', baseRevision: book.revision } }); book = await readBook(); }
    await page.request.post(actions, { headers: { ...headers, 'X-Jarvis-Data-Epoch': epoch }, data: { action: 'Approve', baseRevision: book.revision } });
  }
  const ids = []; let answer = 409;
  await page.route('**/api/lab/v1/sources/google-sre-book/fetch', async route => {
    ids.push(route.request().postDataJSON().requestId);
    await route.fulfill({ status: answer, contentType: 'application/json', body: JSON.stringify({ error: answer === 409 ? 'That request is still in progress or was interrupted.' : 'Fetching Lab sources is switched off on this Core.' }) });
  });
  await page.goto('/'); await page.getByLabel('API key', { exact: true }).fill(headers['X-Jarvis-Key']);
  await page.getByLabel('Owner key (optional)', { exact: true }).fill('browser-test-only-owner-management-123456789');
  await page.getByRole('button', { name: 'Connect', exact: true }).click();
  await page.getByRole('button', { name: 'Lab sources', exact: true }).click();
  const row = page.locator('[data-panel=sources] [data-source="google-sre-book"]');
  const fetchButton = row.getByRole('button', { name: 'Fetch this page', exact: true });
  await fetchButton.click(); await expect(row.getByText('That request is still in progress or was interrupted.')).toBeVisible();
  answer = 503;
  await fetchButton.click(); await expect(row.getByText('Fetching Lab sources is switched off on this Core.')).toBeVisible();
  await fetchButton.click(); await expect.poll(() => ids.length).toBe(3);
  expect(ids[1]).not.toBe(ids[0]);          // after the 409: a new id
  expect(ids[2]).toBe(ids[1]);              // after the 503: the same id, so a retry replays
});
