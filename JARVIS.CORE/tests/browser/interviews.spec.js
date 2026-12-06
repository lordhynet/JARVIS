const { test, expect } = require('@playwright/test');
const { randomUUID } = require('crypto');

// ADR 0056 browser slice: the private interview page. The owner adds an interview, adds a typed question and answer, sees the labelled
// pre-mark and text heuristic and a suggested story, confirms the suggestion as a link, and marks the answer weak. Every write carries
// the data epoch and the record revision shown.
test('the owner records an interview and works through its comparison', async ({ page }) => {
  const headers = { 'X-Jarvis-Key': 'browser-test-only-key' };
  const tag = randomUUID().slice(0, 8);
  const story = await page.request.post('/api/stories', { headers, data: { requestId: randomUUID(), content: { title: `Payments retry queue ${tag}`, companyProject: 'Acme', serviceFeature: 'Payments',
    problem: 'Duplicate charges when the payments retry queue fired twice', result: 'Idempotency keys stopped duplicates' } } });
  expect(story.ok()).toBeTruthy();
  const writes = [];
  page.on('request', r => { if (r.url().includes('/api/interviews') && r.method() !== 'GET') writes.push([r.method(), r.headers()['x-jarvis-data-epoch'], r.postDataJSON()]); });

  await page.goto('/'); await page.getByLabel('API key', { exact: true }).fill(headers['X-Jarvis-Key']);
  await page.getByRole('button', { name: 'Connect', exact: true }).click();
  await page.getByRole('button', { name: 'Interviews', exact: true }).click();
  const panel = page.locator('[data-panel=interviews]');
  await panel.getByLabel('Company', { exact: true }).fill(`Beta ${tag}`);
  await panel.getByLabel('Role', { exact: true }).fill('Backend engineer');
  await panel.getByLabel('Interview date', { exact: true }).fill('2026-12-04');
  await panel.getByLabel('Stage', { exact: true }).selectOption('technical');
  await panel.getByRole('button', { name: 'Add interview', exact: true }).click();
  const detail = panel.locator('[data-interview]');
  await expect(detail.locator('h3')).toHaveText(`Beta ${tag} · Backend engineer`);

  await detail.getByLabel('Question', { exact: true }).fill('How did you stop duplicate payments?');
  await detail.getByLabel('Your answer (typed)', { exact: true }).fill('We built a retry queue for payments with idempotency keys.');
  await detail.getByRole('button', { name: 'Add question', exact: true }).click();
  const question = detail.locator('[data-question]');
  await expect(question).toHaveCount(1);
  await expect(question.locator('[data-premark]')).toContainText('no-first-person-ownership');
  await expect(question.getByText(/^Text heuristic: /).first()).toBeVisible();
  const suggestion = question.locator('[data-suggestion="story"]').filter({ hasText: tag });
  await expect(suggestion).toContainText('idempotency');

  await suggestion.getByRole('button', { name: 'Link this', exact: true }).click();
  await expect(question.locator('[data-link="current"]')).toHaveText('Linked story');
  await question.getByRole('button', { name: 'Mark weak', exact: true }).click();
  await expect(question.locator('[data-weak]')).toHaveText('Marked weak');

  const epoch = String((await (await page.request.get('/api/privacy/status', { headers })).json()).epoch);
  expect(writes.every(([, sent]) => sent === epoch)).toBe(true);
  expect(writes.slice(1).map(([method, , body]) => [method, body.expectedRecordRevision])).toEqual([['PUT', 1], ['PUT', 2], ['PUT', 3]]);
});

// INTP-1, INTP-2, INTP-3: a current link hides its suggestion; once the story changes the link is stale and "Re-confirm link" sends one
// de-duplicated entry that makes it current again; Unlink removes it. An older open answering late never replaces the interview opened
// after it. Disconnecting clears the date and stage fields too.
test('links re-confirm cleanly, opens arrive in order and disconnect clears the form', async ({ page }) => {
  const headers = { 'X-Jarvis-Key': 'browser-test-only-key' };
  const tag = randomUUID().slice(0, 8);
  const content = { title: `Ledger rebuild ${tag}`, companyProject: 'Acme', serviceFeature: 'Ledger', problem: 'The ledger rebuild double counted refunds', result: 'Refunds reconciled nightly' };
  const story = await (await page.request.post('/api/stories', { headers, data: { requestId: randomUUID(), content } })).json();
  const linkBodies = []; let holdOpen = null, releaseOpen, opened = false;
  const gate = new Promise(r => { releaseOpen = r; });
  page.on('request', r => { if (r.method() === 'PUT' && r.url().endsWith('/links')) linkBodies.push(r.postDataJSON()); });
  await page.route(url => /^\/api\/interviews\/[0-9a-f-]{36}$/.test(url.pathname), async route => {
    if (holdOpen && route.request().url().includes(holdOpen)) { holdOpen = null; const response = await route.fetch(); opened = true; await gate; return route.fulfill({ response }); }
    return route.continue();
  });

  const connect = async () => { await page.getByLabel('API key', { exact: true }).fill(headers['X-Jarvis-Key']); await page.getByRole('button', { name: 'Connect', exact: true }).click(); };
  await page.goto('/'); await connect();
  await page.getByRole('button', { name: 'Interviews', exact: true }).click();
  const panel = page.locator('[data-panel=interviews]'); const detail = panel.locator('[data-interview]');
  async function add(name) {
    await panel.getByLabel('Company', { exact: true }).fill(name); await panel.getByLabel('Role', { exact: true }).fill('Engineer');
    await panel.getByLabel('Interview date', { exact: true }).fill('2026-12-03');
    await panel.getByRole('button', { name: 'Add interview', exact: true }).click();
    await expect(detail.locator('h3')).toHaveText(`${name} · Engineer`);
    return panel.locator('[data-record]').filter({ hasText: name }).getAttribute('data-record');
  }
  const first = await add(`Alpha ${tag}`);
  await detail.getByLabel('Question', { exact: true }).fill('How did you fix the ledger rebuild?');
  await detail.getByLabel('Your answer (typed)', { exact: true }).fill('We reconciled refunds in the ledger rebuild nightly.');
  await detail.getByRole('button', { name: 'Add question', exact: true }).click();
  const question = detail.locator('[data-question]');
  await question.locator('[data-suggestion="story"]').filter({ hasText: tag }).getByRole('button', { name: 'Link this', exact: true }).click();
  await expect(question.locator('[data-link="current"]')).toHaveCount(1);
  await expect(question.locator('[data-suggestion="story"]').filter({ hasText: tag })).toHaveCount(0);   // current: no suggestion

  // The story changes: the link is stale; re-confirming sends one entry and makes it current.
  expect((await page.request.put(`/api/stories/${story.id}`, { headers, data: { expectedVersion: story.version, content: { ...content, metrics: 'Zero refund drift' } } })).ok()).toBeTruthy();
  await detail.locator('h3').click(); await panel.locator(`[data-record="${first}"]`).getByRole('button', { name: 'Open', exact: true }).click();
  await expect(question.locator('[data-link="stale"]')).toHaveCount(1);
  await question.locator('[data-suggestion="story"]').filter({ hasText: tag }).getByRole('button', { name: 'Re-confirm link', exact: true }).click();
  await expect(question.locator('[data-link="current"]')).toHaveCount(1);
  expect(linkBodies.at(-1).links).toEqual([{ kind: 'story', storyId: story.id }]);
  await question.getByRole('button', { name: 'Unlink', exact: true }).click();
  await expect(question.locator('[data-link]')).toHaveCount(0);
  expect(linkBodies.at(-1).links).toEqual([]);

  // Overlapping opens: the first interview's open is held; the second is opened; the first lands late and must not replace it.
  const second = await add(`Beta ${tag}`);
  holdOpen = first;
  await panel.locator(`[data-record="${first}"]`).getByRole('button', { name: 'Open', exact: true }).click();
  await expect.poll(() => opened).toBe(true);
  await panel.locator(`[data-record="${second}"]`).getByRole('button', { name: 'Open', exact: true }).click();
  await expect(detail.locator('h3')).toHaveText(`Beta ${tag} · Engineer`);
  releaseOpen(); await page.waitForTimeout(500);
  await expect(detail.locator('h3')).toHaveText(`Beta ${tag} · Engineer`);

  // Disconnect clears the private form fields, the date and stage included.
  await panel.getByLabel('Interview date', { exact: true }).fill('2026-12-01'); await panel.getByLabel('Stage', { exact: true }).selectOption('final');
  await page.evaluate(() => document.getElementById('disconnect').click());
  await expect(panel.getByLabel('Interview date', { exact: true })).toHaveValue('');
  await expect(panel.getByLabel('Stage', { exact: true })).toHaveValue('screen');
});
