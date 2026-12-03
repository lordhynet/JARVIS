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

// ADR 0046: the owner sets and manages the Lab-sources PIN in the browser. Every change goes out with owner step-up and the
// data epoch the panel loaded; the PIN is cleared from the page once sent and Core never returns it.
test('the owner sets, switches off, switches on and removes the phone approvals PIN', async ({ page }) => {
  const headers = { 'X-Jarvis-Key': 'browser-test-only-key' };
  const ownerKey = 'browser-test-only-owner-management-123456789';
  const pinPath = '/api/lab/v1/source-pin';
  const epoch = String((await (await page.request.get('/api/privacy/status', { headers })).json()).epoch);
  // The desktop and mobile projects share one Core, so start with no PIN (404 when there is none).
  await page.request.delete(pinPath, { headers: { ...headers, 'X-Jarvis-Owner-Key': ownerKey, 'X-Jarvis-Data-Epoch': epoch } });
  expect((await (await page.request.get(pinPath, { headers })).json()).set).toBe(false);
  // Without owner step-up Core refuses a change, so the shell's owner header is what makes the controls work.
  expect((await page.request.post(pinPath, { headers: { ...headers, 'X-Jarvis-Data-Epoch': epoch }, data: { pin: '271828' } })).status()).toBe(403);

  await page.goto('/'); await page.getByLabel('API key', { exact: true }).fill(headers['X-Jarvis-Key']);
  await page.getByLabel('Owner key (optional)', { exact: true }).fill(ownerKey);
  await page.getByRole('button', { name: 'Connect', exact: true }).click();
  await page.getByRole('button', { name: 'Lab sources', exact: true }).click();
  const card = page.locator('[data-panel=sources] [data-pin]');
  const state = card.locator('[data-pin-state]');
  await expect(state).toHaveText('No PIN is set.');

  const sent = [];
  page.on('request', request => { if (new URL(request.url()).pathname.startsWith(pinPath) && request.method() !== 'GET') sent.push({ method: request.method(), path: new URL(request.url()).pathname, headers: request.headers(), body: request.postData() }); });
  const input = card.getByLabel('New Lab sources PIN');

  // A guessable PIN is refused by Core and nothing is set.
  await input.fill('123456');
  const refused = page.waitForResponse(response => new URL(response.url()).pathname === pinPath && response.request().method() === 'POST');
  await card.getByRole('button', { name: 'Set PIN', exact: true }).click();
  expect((await refused).status()).toBe(400);
  await expect(input).toHaveValue('');
  await expect(state).toHaveText('No PIN is set.');

  await input.fill('271828');
  await card.getByRole('button', { name: 'Set PIN', exact: true }).click();
  await expect(state).toHaveText('A PIN is set. Phone approvals are on. Wrong guesses: 0.');
  await expect(input).toHaveValue('');                                                                  // not kept on the page
  await expect(card.getByRole('button', { name: 'Replace PIN', exact: true })).toBeVisible();
  expect(sent[1].headers['x-jarvis-owner-key']).toBeTruthy();
  expect(sent[1].headers['x-jarvis-data-epoch']).toBe(epoch);
  expect(JSON.parse(sent[1].body)).toEqual({ pin: '271828' });
  const status = await (await page.request.get(pinPath, { headers })).json();
  expect(Object.keys(status).sort()).toEqual(['enabled', 'failures', 'gate', 'lockedUntil', 'set', 'setAt']);
  expect(JSON.stringify(status)).not.toContain('271828');

  await card.getByRole('button', { name: 'Turn phone approvals off', exact: true }).click();
  await expect(state).toHaveText('A PIN is set. Phone approvals are off. Wrong guesses: 0.');
  await expect(card.getByRole('button', { name: 'Replace PIN and turn phone approvals on', exact: true })).toBeVisible();
  await card.getByRole('button', { name: 'Turn phone approvals on', exact: true }).click();
  await expect(state).toHaveText('A PIN is set. Phone approvals are on. Wrong guesses: 0.');
  await card.getByRole('button', { name: 'Remove PIN', exact: true }).click();
  await expect(state).toHaveText('No PIN is set.');
  await expect(card.getByRole('button', { name: 'Remove PIN', exact: true })).toHaveCount(0);
  expect(sent.map(s => `${s.method} ${s.path.slice(pinPath.length)}`)).toEqual(['POST ', 'POST ', 'POST /disable', 'POST /reenable', 'DELETE ']);
  expect(sent.every(s => s.headers['x-jarvis-owner-key'] && s.headers['x-jarvis-data-epoch'] === epoch)).toBe(true);
  expect((await (await page.request.get(pinPath, { headers })).json()).set).toBe(false);
});

// ADR 0047: the owner can see what has been stored for a site. Fetching is off in this test Core, so nothing is stored: the
// panel says so, asks Core once, and sends no owner step-up for this read.
test('the stored pages list is read without step-up and says when nothing is stored', async ({ page }) => {
  const headers = { 'X-Jarvis-Key': 'browser-test-only-key' };
  const versions = '/api/lab/v1/sources/google-sre-book/versions';
  const direct = await page.request.get(versions, { headers });
  expect(direct.ok()).toBe(true);
  expect(await direct.json()).toEqual({ key: 'google-sre-book', total: 0, newest: [] });
  expect((await page.request.get('/api/lab/v1/sources/no-such-source/versions', { headers })).status()).toBe(404);

  await page.goto('/'); await page.getByLabel('API key', { exact: true }).fill(headers['X-Jarvis-Key']);
  await page.getByRole('button', { name: 'Connect', exact: true }).click();
  await page.getByRole('button', { name: 'Lab sources', exact: true }).click();
  const row = page.locator('[data-panel=sources] [data-source="google-sre-book"]');
  const sent = [];
  page.on('request', request => { if (new URL(request.url()).pathname === versions) sent.push(request.headers()); });
  await row.getByRole('button', { name: 'Stored pages', exact: true }).click();
  await expect(row.getByText('Stored pages (0)')).toBeVisible();
  await expect(row.getByText('Nothing has been fetched for this site yet.')).toBeVisible();
  expect(sent.length).toBe(1);
  expect(sent[0]['x-jarvis-owner-key']).toBeUndefined();
  expect(sent[0]['x-jarvis-owner-elevation']).toBeUndefined();
});

// Supplement §3: the panel says whether fetching is switched on and shows Core's counts. This test Core has fetching off.
test('the panel says fetching is off and the summary is read without step-up', async ({ page }) => {
  const headers = { 'X-Jarvis-Key': 'browser-test-only-key' };
  const direct = await (await page.request.get('/api/lab/v1/sources/summary', { headers })).json();
  expect(direct.fetchingEnabled).toBe(false);
  expect(Array.isArray(direct.sources)).toBe(true);
  expect(direct.sources.every(tally => tally.stored === 0 && tally.quarantined === 0)).toBe(true);   // nothing can be stored while fetching is off

  const sent = [];
  page.on('request', request => { if (new URL(request.url()).pathname === '/api/lab/v1/sources/summary') sent.push(request.headers()); });
  await page.goto('/'); await page.getByLabel('API key', { exact: true }).fill(headers['X-Jarvis-Key']);
  await page.getByRole('button', { name: 'Connect', exact: true }).click();
  await page.getByRole('button', { name: 'Lab sources', exact: true }).click();
  const panel = page.locator('[data-panel=sources]');
  await expect(panel.locator('[data-fetching="false"]')).toHaveText('Fetching is switched off on this Core. Sites can be approved, but no page is requested.');
  await expect(panel.locator('[data-source="google-sre-book"]')).toBeVisible();
  expect(sent.length).toBeGreaterThan(0);
  expect(sent[0]['x-jarvis-owner-key']).toBeUndefined();
});

// ADR 0045: the owner adds a site and chooses what it is asked for. A new site is proposed and link-only, and asking for more
// grants nothing until a terms check permits it.
test('the owner adds a site and changes what it is asked for', async ({ page }) => {
  const headers = { 'X-Jarvis-Key': 'browser-test-only-key' };
  const key = `added-${Date.now().toString(36)}-${Math.floor(Math.random() * 1e6).toString(36)}`;
  const read = async () => (await (await page.request.get('/api/lab/v1/sources', { headers })).json()).find(s => s.key === key);
  const epoch = String((await (await page.request.get('/api/privacy/status', { headers })).json()).epoch);

  await page.goto('/'); await page.getByLabel('API key', { exact: true }).fill(headers['X-Jarvis-Key']);
  await page.getByRole('button', { name: 'Connect', exact: true }).click();
  await page.getByRole('button', { name: 'Lab sources', exact: true }).click();
  const panel = page.locator('[data-panel=sources]');
  const form = panel.locator('[data-add-source]');
  const sent = [];
  page.on('request', request => { if (new URL(request.url()).pathname === '/api/lab/v1/sources' && request.method() === 'POST') sent.push({ headers: request.headers(), body: request.postDataJSON() }); });

  await form.getByLabel('New site key (lower-case letters, digits and hyphens)').fill(key);
  await form.getByLabel('New site name').fill('Added in the browser');
  await form.getByLabel('New site address').fill(`https://${key}.example.org/docs/`);
  await expect(form.getByLabel('Link asked for the new site')).toBeChecked();
  await expect(form.getByLabel('Link asked for the new site')).toBeDisabled();
  await form.getByLabel('Excerpt asked for the new site').check();
  await form.getByRole('button', { name: 'Add site', exact: true }).click();

  const row = panel.locator(`[data-source="${key}"]`);
  await expect(row.getByText('Added in the browser · Proposed')).toBeVisible();
  await expect(row.getByText('No terms check recorded: link only.')).toBeVisible();
  await expect(row.getByRole('button', { name: 'Approve', exact: true })).toHaveCount(0);            // no terms check: no approval
  expect(sent.length).toBe(1);
  expect(sent[0].headers['x-jarvis-data-epoch']).toBe(epoch);
  expect(sent[0].body).toEqual({ key, name: 'Added in the browser', root: `https://${key}.example.org/docs/`, requested: 'Link, Excerpt' });
  let stored = await read();
  expect(stored.state).toBe('Proposed'); expect(stored.requested).toBe('Link, Excerpt'); expect(stored.permitted).toBe('Link');   // asked for, not granted

  // Change what is asked for.
  await expect(row.getByText('Now: Link, Excerpt')).toBeVisible();
  await row.getByLabel(`Excerpt asked for ${key}`).uncheck();
  await row.getByLabel(`StoreFull asked for ${key}`).check();
  await row.getByRole('button', { name: 'Save what is asked for', exact: true }).click();
  await expect(row.getByText('Now: Link, StoreFull')).toBeVisible();
  stored = await read();
  expect(stored.requested).toBe('Link, StoreFull'); expect(stored.revision).toBe(2); expect(stored.permitted).toBe('Link');

  // The same key again is refused by Core, and nothing changes.
  await form.getByLabel('New site key (lower-case letters, digits and hyphens)').fill(key);
  await form.getByLabel('New site name').fill('Duplicate');
  await form.getByLabel('New site address').fill(`https://${key}.example.org/other/`);
  const refused = page.waitForResponse(response => new URL(response.url()).pathname === '/api/lab/v1/sources' && response.request().method() === 'POST');
  await form.getByRole('button', { name: 'Add site', exact: true }).click();
  expect((await refused).ok()).toBe(false);
  expect((await read()).name).toBe('Added in the browser');
});

// ADR 0048: a stored page of a source cleared to derive exercises offers a lesson; the request carries the owner step-up and the
// epoch; lessons show their source, licence and the not-verified label, with quotes as quotes; the owner accepts a draft. Mocked:
// the shared test Core keeps lessons switched off and never calls a model.
test('lessons are asked for with the owner step-up and shown with their source, licence and label', async ({ page }) => {
  const lessonPath = '/api/lab/v1/sources/google-sre-book/versions/1/lesson';
  const reviewPath = '/api/lab/v1/lessons/11111111-1111-1111-1111-111111111111/review';
  const asked = []; const reviewed = [];
  await page.route('**/api/lab/v1/sources', async route => {
    if (route.request().method() !== 'GET') return route.continue();
    const response = await route.fetch(); const sources = await response.json();
    for (const source of sources) if (source.key === 'google-sre-book') { source.state = 'Approved'; source.permitted = 'StoreFull, DeriveExercise'; }
    await route.fulfill({ response, json: sources });
  });
  await page.route('**/api/lab/v1/sources/google-sre-book/versions', route => route.fulfill({ json: { key: 'google-sre-book', total: 1, newest: [
    { sequence: 1, url: 'https://sre.google/sre-book/service-level-objectives/', title: 'Service Level Objectives', storedMode: 'Full', textBytes: 1200,
      retrievedAt: '2026-12-03T10:00:00Z', licence: 'CC BY-NC-ND 4.0', privateUseOnly: true, status: 'Stored', quarantineReason: null, textPurgedAt: null, contentHash: 'c' }] } }));
  const content = JSON.stringify({ Lesson: { Title: 'Reliability targets', KeyPoints: [{ Point: 'Teams agree a goal.', Quote: 'Service level objectives give a team a shared target for reliability.' }] },
    Question: { Prompt: 'How would you set a first target?', ReferenceOutline: 'Start from user journeys.', FollowUps: ['Which signal?', 'How to review?'] } });
  let status = 'Draft', revision = 1;
  await page.route('**/api/lab/v1/sources/google-sre-book/lessons', route => route.fulfill({ json: { enabled: true, items: [{ id: '11111111-1111-1111-1111-111111111111',
    requestId: '22222222-2222-2222-2222-222222222222', sourceKey: 'google-sre-book', versionSequence: 1, attribution: 'Site Reliability Engineering, https://sre.google/sre-book/service-level-objectives/ (CC BY-NC-ND 4.0)',
    privateUseOnly: true, licence: 'CC BY-NC-ND 4.0', status, revision, content }] } }));
  await page.route('**' + lessonPath, async route => { asked.push({ headers: route.request().headers(), body: route.request().postDataJSON() });
    await route.fulfill({ json: { requestId: route.request().postDataJSON().requestId, state: 'Stored', sourceKey: 'google-sre-book', versionSequence: 1 } }); });
  await page.route('**' + reviewPath, async route => { reviewed.push({ headers: route.request().headers(), body: route.request().postDataJSON() });
    status = 'Accepted'; revision = 2; await route.fulfill({ json: { status, revision } }); });

  await page.goto('/'); await page.getByLabel('API key', { exact: true }).fill('browser-test-only-key');
  await page.getByLabel('Owner key (optional)', { exact: true }).fill('browser-test-only-owner-management-123456789');
  await page.getByRole('button', { name: 'Connect', exact: true }).click();
  await page.getByRole('button', { name: 'Lab sources', exact: true }).click();
  const row = page.locator('[data-panel=sources] [data-source="google-sre-book"]');
  await row.getByRole('button', { name: 'Stored pages', exact: true }).click();
  await row.getByRole('button', { name: 'Ask for a lesson from version 1', exact: true }).click();
  await expect.poll(() => asked.length).toBe(1);
  expect(asked[0].headers['x-jarvis-owner-key']).toBeTruthy();                      // the owner step-up
  expect(asked[0].headers['x-jarvis-data-epoch']).toBeTruthy();
  expect(asked[0].body.requestId).toMatch(/^[0-9a-f-]{36}$/);

  await row.getByRole('button', { name: 'Lessons', exact: true }).click();
  const card = row.locator('[data-lesson="11111111-1111-1111-1111-111111111111"]');
  await expect(card.getByText('Reliability targets', { exact: true })).toBeVisible();
  await expect(card.getByText('AI-written from this page; not verified.', { exact: true })).toBeVisible();
  await expect(card.getByText(/CC BY-NC-ND 4\.0\) · private use only · version 1 · Draft/)).toBeVisible();
  await expect(card.locator('blockquote')).toHaveText('Service level objectives give a team a shared target for reliability.');
  await expect(card.getByText('Follow-up: Which signal?', { exact: true })).toBeVisible();
  // LROUTE-L2: the page and the licence are links.
  await expect(card.getByRole('link', { name: 'Open the page', exact: true })).toHaveAttribute('href', 'https://sre.google/sre-book/service-level-objectives/');
  await expect(card.getByRole('link', { name: 'Licence: CC BY-NC-ND 4.0', exact: true })).toHaveAttribute('href', 'https://creativecommons.org/licenses/by-nc-nd/4.0/');
  await card.getByRole('button', { name: 'Accept', exact: true }).click();
  await expect.poll(() => reviewed.length).toBe(1);
  expect(reviewed[0].body).toEqual({ expectedRevision: 1, accept: true });
  expect(reviewed[0].headers['x-jarvis-owner-key']).toBeUndefined();              // reviewing is an owner action without step-up
  await expect(card.getByText(/version 1 · Accepted/)).toBeVisible();
});

// ADR 0049: the owner sets a source's practice topic, adds an accepted lesson to practice (owner action with the epoch, no step-up,
// one kept request id) and takes it out again; a Lab card in the review list carries its label. Mocked: nothing reaches a model.
test('a source gets a practice topic and an accepted lesson goes into practice and out again', async ({ page }) => {
  const id = '33333333-3333-3333-3333-333333333333';
  const actions = []; const published = []; const retired = [];
  await page.route('**/api/lab/v1/sources', async route => {
    if (route.request().method() !== 'GET') return route.continue();
    const response = await route.fetch(); const sources = await response.json();
    for (const source of sources) if (source.key === 'google-sre-book') { source.state = 'Approved'; source.permitted = 'StoreFull, DeriveExercise'; source.practiceDomain = 'ProductionDevOps'; }
    await route.fulfill({ response, json: sources });
  });
  await page.route('**/api/lab/v1/sources/google-sre-book/actions', async route => { actions.push(route.request().postDataJSON()); await route.fulfill({ json: {} }); });
  const content = JSON.stringify({ Lesson: { Title: 'Reliability targets', KeyPoints: [] },
    Question: { Prompt: 'How would you set a first target?', ReferenceOutline: 'Start from user journeys.', FollowUps: ['Which signal?', 'How to review?'] } });
  let status = 'Accepted', revision = 2, publishedDomain = null, removedReason = null;
  await page.route('**/api/lab/v1/sources/google-sre-book/lessons', route => route.fulfill({ json: { enabled: true, items: [{ id,
    requestId: '44444444-4444-4444-4444-444444444444', sourceKey: 'google-sre-book', versionSequence: 1, attribution: 'Site Reliability Engineering (CC BY-NC-ND 4.0)',
    privateUseOnly: true, licence: 'CC BY-NC-ND 4.0', status, revision, content, publishedDomain, removedReason }] } }));
  await page.route(`**/api/lab/v1/lessons/${id}/publish`, async route => { published.push({ headers: route.request().headers(), body: route.request().postDataJSON() });
    status = 'Published'; revision = 3; publishedDomain = 'ProductionDevOps'; await route.fulfill({ json: {} }); });
  await page.route(`**/api/lab/v1/lessons/${id}/retire`, async route => { retired.push({ headers: route.request().headers(), body: route.request().postDataJSON() });
    status = 'Retired'; revision = 4; removedReason = 'owner-retired'; await route.fulfill({ json: {} }); });

  await page.goto('/'); await page.getByLabel('API key', { exact: true }).fill('browser-test-only-key');
  await page.getByLabel('Owner key (optional)', { exact: true }).fill('browser-test-only-owner-management-123456789');
  await page.getByRole('button', { name: 'Connect', exact: true }).click();
  await page.getByRole('button', { name: 'Lab sources', exact: true }).click();
  const row = page.locator('[data-panel=sources] [data-source="google-sre-book"]');
  await expect(row.locator('[data-topic="google-sre-book"]')).toHaveText('Practice topic: ProductionDevOps');
  await row.getByLabel('Practice topic for Site Reliability Engineering (2017)', { exact: true }).selectOption('SystemDesign');
  await row.getByRole('button', { name: 'Set practice topic', exact: true }).click();
  await expect.poll(() => actions.length).toBe(1);
  expect(actions[0]).toMatchObject({ action: 'SetPracticeTopic', practiceDomain: 'SystemDesign' });

  await row.getByRole('button', { name: 'Lessons', exact: true }).click();
  const card = row.locator(`[data-lesson="${id}"]`);
  await expect(card.getByRole('button', { name: 'Accept', exact: true })).toHaveCount(0);   // already accepted
  await card.getByRole('button', { name: 'Add to practice', exact: true }).click();
  await expect.poll(() => published.length).toBe(1);
  expect(published[0].body.expectedRevision).toBe(2);
  expect(published[0].body.requestId).toMatch(/^[0-9a-f-]{36}$/);
  expect(published[0].headers['x-jarvis-data-epoch']).toBeTruthy();
  expect(published[0].headers['x-jarvis-owner-key']).toBeUndefined();                  // no step-up: publishing spends nothing
  await expect(card.getByText("In practice under ProductionDevOps. Checked by Core's rules; accepted by you.", { exact: true })).toBeVisible();
  await expect(card.getByRole('button', { name: 'Reject', exact: true })).toHaveCount(0);   // a lesson in practice isn't reviewed again

  await card.getByRole('button', { name: 'Take out of practice', exact: true }).click();
  await expect.poll(() => retired.length).toBe(1);
  expect(retired[0].body).toEqual({ expectedRevision: 3 });
  await expect(card.getByText("Taken out of practice: you took it out. It can't be put back.", { exact: true })).toBeVisible();
  await expect(card.getByRole('button', { name: 'Add to practice', exact: true })).toHaveCount(0);
});

test('a Lab card in the review list says where it came from and who checked it', async ({ page }) => {
  await page.route('**/api/learning?due=true', r => r.fulfill({ json: [{ id: 'lab-card', domain: 'ProductionDevOps', prompt: 'How would you set a first target?',
    answer: 'Start from user journeys.', labProvenance: { itemId: '33333333-3333-3333-3333-333333333333', sourceName: 'Site Reliability Engineering (2017)',
      attribution: 'Site Reliability Engineering, https://sre.google/sre-book/service-level-objectives/ (CC BY-NC-ND 4.0)', licence: 'CC BY-NC-ND 4.0', privateUseOnly: true } },
    { id: 'plain-card', domain: 'Databases', prompt: 'What is an index?', answer: 'A lookup structure.' }] }));
  await page.goto('/'); await page.getByLabel('API key', { exact: true }).fill('browser-test-only-key');
  await page.getByRole('button', { name: 'Connect', exact: true }).click();
  await page.getByRole('button', { name: 'Learning', exact: true }).click();
  const panel = page.locator('[data-panel="learning"]');
  await expect(panel.locator('[data-lab="lab-card"]')).toHaveText("AI-written from Site Reliability Engineering (2017); checked by Core's rules; accepted by you.");
  await expect(panel.getByText(/CC BY-NC-ND 4\.0\) · CC BY-NC-ND 4\.0 · private use only/)).toBeVisible();
  await expect(panel.getByRole('link', { name: 'Open the page', exact: true })).toHaveAttribute('href', 'https://sre.google/sre-book/service-level-objectives/');
  await expect(panel.locator('[data-lab]')).toHaveCount(1);                              // an ordinary card carries no Lab label
  // LPBR-L1: the licence links to its Creative Commons deed.
  await expect(panel.getByRole('link', { name: 'Licence: CC BY-NC-ND 4.0', exact: true })).toHaveAttribute('href', 'https://creativecommons.org/licenses/by-nc-nd/4.0/');
});

// LPBR-L4: a due Lab card in the daily briefing carries its label.
test('a Lab card in the daily briefing says where it came from', async ({ page }) => {
  await page.route('**/api/briefing', r => r.fulfill({ json: { generatedAt: '2026-12-03T23:00:00Z', sections: [{ name: 'Learning due', available: true, data: [
    { domain: 'ProductionDevOps', prompt: 'How would you set a first target?', labProvenance: { itemId: 'i', sourceName: 'Site Reliability Engineering (2017)', attribution: 'a', licence: 'CC BY-NC-ND 4.0', privateUseOnly: true } },
    { domain: 'Databases', prompt: 'What is an index?' }] }] } }));
  await page.goto('/'); await page.getByLabel('API key', { exact: true }).fill('browser-test-only-key');
  await page.getByRole('button', { name: 'Connect', exact: true }).click();
  await page.getByRole('button', { name: 'Daily briefing', exact: true }).click();
  await page.getByRole('button', { name: 'Get live briefing', exact: true }).click();
  await expect(page.getByText("ProductionDevOps: How would you set a first target? (AI-written from Site Reliability Engineering (2017); checked by Core's rules; accepted by you)", { exact: true })).toBeVisible();
  await expect(page.getByText('Databases: What is an index?', { exact: true })).toBeVisible();
});

// LPBR-L2: a publish that failed for a passing reason keeps its request for a retry at the same revision, but once the lesson has
// changed revision the next attempt is a new request with the new revision.
test('a lesson that changed since a failed publish is published with a new request at its new revision', async ({ page }) => {
  const id = '55555555-5555-5555-5555-555555555555';
  const published = [];
  await page.route('**/api/lab/v1/sources', async route => {
    if (route.request().method() !== 'GET') return route.continue();
    const response = await route.fetch(); const sources = await response.json();
    for (const source of sources) if (source.key === 'google-sre-book') { source.state = 'Approved'; source.permitted = 'StoreFull, DeriveExercise'; source.practiceDomain = 'ProductionDevOps'; }
    await route.fulfill({ response, json: sources });
  });
  const content = JSON.stringify({ Lesson: { Title: 'Reliability targets', KeyPoints: [] }, Question: { Prompt: 'Q?', ReferenceOutline: 'O.', FollowUps: ['a', 'b'] } });
  let revision = 2;
  await page.route('**/api/lab/v1/sources/google-sre-book/lessons', route => route.fulfill({ json: { enabled: true, items: [{ id,
    requestId: '66666666-6666-6666-6666-666666666666', sourceKey: 'google-sre-book', versionSequence: 1, attribution: 'SRE', privateUseOnly: true,
    licence: 'CC BY-NC-ND 4.0', status: 'Accepted', revision, content, publishedDomain: null, removedReason: null }] } }));
  await page.route(`**/api/lab/v1/lessons/${id}/publish`, async route => {
    published.push(route.request().postDataJSON());
    await route.fulfill({ status: 503, json: { error: 'Try again shortly.' } });
  });
  await page.goto('/'); await page.getByLabel('API key', { exact: true }).fill('browser-test-only-key');
  await page.getByLabel('Owner key (optional)', { exact: true }).fill('browser-test-only-owner-management-123456789');
  await page.getByRole('button', { name: 'Connect', exact: true }).click();
  await page.getByRole('button', { name: 'Lab sources', exact: true }).click();
  const row = page.locator('[data-panel=sources] [data-source="google-sre-book"]');
  await row.getByRole('button', { name: 'Lessons', exact: true }).click();
  const card = () => row.locator(`[data-lesson="${id}"]`);
  await card().getByRole('button', { name: 'Add to practice', exact: true }).click();
  await expect.poll(() => published.length).toBe(1);
  await card().getByRole('button', { name: 'Add to practice', exact: true }).click();     // a retry at the same revision reuses the request
  await expect.poll(() => published.length).toBe(2);
  expect(published[1]).toEqual(published[0]);
  revision = 4;                                                                          // rejected and accepted again elsewhere
  await row.getByRole('button', { name: 'Lessons', exact: true }).click();
  await card().getByRole('button', { name: 'Add to practice', exact: true }).click();
  await expect.poll(() => published.length).toBe(3);
  expect(published[2].expectedRevision).toBe(4);
  expect(published[2].requestId).not.toBe(published[0].requestId);
});
