const { test, expect } = require('@playwright/test');

// ADR 0053 §6 browser slice: the Lab recall panel shows today's queue for a chosen length, the topic evidence and the plan, and a replan
// reaches Core with the current data epoch and the revision the panel showed, then appears in the history. Lab cards come only from
// published lessons (a paid path that is off in tests), so this covers the empty evidence state; the queue and evidence rendering of
// real cards is covered by the Core route tests.
test('the owner opens Lab recall, sees the empty state and saves a replan', async ({ page }) => {
  const headers = { 'X-Jarvis-Key': 'browser-test-only-key' };
  const replans = [];
  page.on('request', request => {
    if (request.method() === 'POST' && request.url().endsWith('/api/lab/v1/recall/plan'))
      replans.push({ epoch: request.headers()['x-jarvis-data-epoch'], body: request.postDataJSON() });
  });

  await page.goto('/'); await page.getByLabel('API key', { exact: true }).fill(headers['X-Jarvis-Key']);
  await page.getByRole('button', { name: 'Connect', exact: true }).click();
  await page.getByRole('button', { name: 'Lab recall', exact: true }).click();
  const panel = page.locator('[data-panel=recall]');
  await expect(panel.getByRole('heading', { name: 'Topic evidence' })).toBeVisible();

  await panel.getByLabel('Minutes', { exact: true }).selectOption('60');
  await panel.getByRole('button', { name: "Today's recall", exact: true }).click();
  await expect(panel.getByRole('heading', { name: "Today's recall (60 minutes)" })).toBeVisible();

  // The desktop and mobile projects share one Core, so the base is whatever the plan currently shows.
  const before = await (await page.request.get('/api/lab/v1/recall/plan', { headers })).json();
  const base = before.latest?.revision ?? 0;
  await panel.getByRole('button', { name: 'Replan', exact: true }).click();
  await expect(panel.locator(`[data-plan-revision="${base + 1}"]`)).toBeVisible();

  const epoch = String((await (await page.request.get('/api/privacy/status', { headers })).json()).epoch);
  expect(replans.length).toBe(1);
  expect(replans[0].epoch).toBe(epoch);
  expect(replans[0].body.baseRevision).toBe(base);
  expect(typeof replans[0].body.requestId).toBe('string');
});
