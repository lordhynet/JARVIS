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
