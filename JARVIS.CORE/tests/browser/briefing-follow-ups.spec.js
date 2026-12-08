const { test, expect } = require('@playwright/test');
const { randomUUID } = require('crypto');

// ADR 0077 slice 1 (CBF-M1): the daily briefing shows each due job follow-up as company, role and due date, never "undefined".
test('the daily briefing lists due job follow-ups', async ({ page }) => {
  const headers = { 'X-Jarvis-Key': 'browser-test-only-key' };
  const now = new Date();
  const goal = await page.request.post('/api/goals', { headers, data: { requestId: randomUUID(), expectedRevision: null, title: 'Career ' + randomUUID().slice(0, 8),
    brief: 'Find a backend role', workflow: 'career-plan', allowCloudProcessing: true,
    nextReviewAt: new Date(now.getTime() + 86400000).toISOString(), deadline: new Date(now.getTime() + 30 * 86400000).toISOString(), status: 'Paused' } });
  expect(goal.ok(), await goal.text()).toBeTruthy();
  const goalId = (await goal.json()).id;
  const company = 'Briefing Co ' + randomUUID().slice(0, 8);
  const twoDaysAgo = new Date(now.getTime() - 2 * 86400000).toISOString().slice(0, 10);
  const created = await page.request.post('/api/career/applications', { headers, data: { requestId: randomUUID(), goalId, company,
    role: 'Platform engineer', nextFollowUp: twoDaysAgo } });
  expect(created.ok(), await created.text()).toBeTruthy();

  await page.goto('/'); await page.getByLabel('API key', { exact: true }).fill(headers['X-Jarvis-Key']);
  await page.getByRole('button', { name: 'Connect', exact: true }).click();
  await page.getByRole('button', { name: 'Daily briefing', exact: true }).click();
  await page.getByRole('button', { name: 'Get live briefing', exact: true }).click();
  const section = page.locator('#briefing-content .card').filter({ has: page.getByRole('heading', { name: 'Job follow-ups', exact: true }) });
  const line = section.locator('p').filter({ hasText: company });
  await expect(line).toHaveCount(1);
  await expect(line).toContainText(`${company} · Platform engineer · due ${twoDaysAgo}`);
  await expect(line).toContainText('overdue');
  await expect(section).not.toContainText('undefined');
});
