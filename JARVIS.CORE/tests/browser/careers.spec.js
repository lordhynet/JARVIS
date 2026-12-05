const { test, expect } = require('@playwright/test');
const { randomUUID } = require('crypto');

// ADR 0057 §2 browser slice: the applications board. Under a (paused) career goal the owner adds an application with a past follow-up
// date, sees it in Interested and in the due follow-ups, moves it to Applied, moves the follow-up into the future (no longer due), then
// withdraws it into Closed and deletes it. Each change names the revision the board was showing.
test('the owner tracks a job application on the board', async ({ page }) => {
  const headers = { 'X-Jarvis-Key': 'browser-test-only-key' };
  const now = new Date();
  const goal = await page.request.post('/api/goals', { headers, data: { requestId: randomUUID(), expectedRevision: null, title: 'Career ' + randomUUID().slice(0, 8),
    brief: 'Find a backend role', workflow: 'career-plan', allowCloudProcessing: true,   // required for this workflow; the goal stays paused and tests have no provider keys nextReviewAt: new Date(now.getTime() + 86400000).toISOString(),
    deadline: new Date(now.getTime() + 30 * 86400000).toISOString(), status: 'Paused' } });
  expect(goal.ok(), await goal.text()).toBeTruthy();
  const company = 'Board Co ' + randomUUID().slice(0, 8);
  const changes = [];
  page.on('request', r => { if (/\/api\/career\/applications\/[^/]+(\/status)?(\?|$)/.test(r.url()) && r.method() !== 'GET') changes.push([r.method(), r.postDataJSON?.() ?? null]); });

  await page.goto('/'); await page.getByLabel('API key', { exact: true }).fill(headers['X-Jarvis-Key']);
  await page.getByRole('button', { name: 'Connect', exact: true }).click();
  await page.getByRole('button', { name: 'Job applications', exact: true }).click();
  const panel = page.locator('[data-panel=careers]');
  const yesterday = new Date(now.getTime() - 86400000).toISOString().slice(0, 10);
  await panel.getByLabel('Company', { exact: true }).fill(company);
  await panel.getByLabel('Role', { exact: true }).fill('Backend engineer');
  await panel.getByLabel('Next follow-up', { exact: true }).fill(yesterday);
  await panel.getByRole('button', { name: 'Add application', exact: true }).click();

  const card = panel.locator('[data-application]').filter({ hasText: company });
  await expect(panel.locator('[data-column="interested"] [data-application]').filter({ hasText: company })).toHaveCount(1);
  await expect(panel.locator('[data-follow-ups]')).toContainText(company);

  await card.getByRole('button', { name: 'Move to applied', exact: true }).click();
  await expect(panel.locator('[data-column="applied"]').locator('[data-application]').filter({ hasText: company })).toHaveCount(1);
  const later = new Date(now.getTime() + 5 * 86400000).toISOString().slice(0, 10);
  const moved = panel.locator('[data-application]').filter({ hasText: company });
  await moved.getByLabel(`Follow-up for ${company}`, { exact: true }).fill(later);
  await moved.getByRole('button', { name: 'Save follow-up', exact: true }).click();
  await expect(panel.locator('[data-follow-ups]')).not.toContainText(company);
  await expect(panel.locator('[data-application]').filter({ hasText: company })).toContainText(`Next follow-up ${later}`);

  await panel.locator('[data-application]').filter({ hasText: company }).getByRole('button', { name: 'Move to withdrawn', exact: true }).click();
  await expect(panel.locator('[data-column="closed"]').locator('[data-application]').filter({ hasText: company })).toHaveCount(1);
  await panel.locator('[data-application]').filter({ hasText: company }).getByRole('button', { name: 'Delete application', exact: true }).click();
  await expect(panel.locator('[data-application]').filter({ hasText: company })).toHaveCount(0);

  expect(changes.map(([method, body]) => [method, body?.expectedRevision ?? null, body?.status ?? null])).toEqual(
    [['POST', 1, 'applied'], ['PUT', 2, null], ['POST', 3, 'withdrawn'], ['DELETE', null, null]]);
});
