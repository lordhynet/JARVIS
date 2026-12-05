const { test, expect } = require('@playwright/test');
const { randomUUID } = require('crypto');

// ADR 0057 §1a browser slice: a story's saved CV claims in the Story Bank. The owner marks a claim needs work, makes its practice card,
// then marks it defended; each mark sends the story version and the mark revision it was showing, and Core keeps the marks and cards.
test('the owner marks a CV claim and makes its practice card', async ({ page }) => {
  const headers = { 'X-Jarvis-Key': 'browser-test-only-key' };
  const claim = 'Cut payment retries by 40% with idempotency keys ' + randomUUID().slice(0, 8);
  const created = await page.request.post('/api/stories', { headers, data: { requestId: randomUUID(), content: { title: 'Claims ' + randomUUID(), companyProject: 'Fixture', serviceFeature: 'Payments', cvClaims: [claim] } } });
  expect(created.ok()).toBeTruthy(); const story = await created.json();
  const marks = [];
  page.on('request', request => { if (request.method() === 'POST' && /\/claims\/[0-9a-f]{64}\/status$/.test(request.url())) marks.push(request.postDataJSON()); });

  await page.goto('/'); await page.getByLabel('API key', { exact: true }).fill(headers['X-Jarvis-Key']);
  await page.getByRole('button', { name: 'Connect', exact: true }).click();
  await page.getByRole('button', { name: 'Story Bank', exact: true }).click();
  const card = page.locator('.list-item').filter({ hasText: story.content.title });
  await card.getByRole('button', { name: 'CV claims', exact: true }).click();
  const row = page.locator(`[data-claims="${story.id}"] [data-claim]`).filter({ hasText: claim });
  await expect(row.locator('[data-mark]')).toHaveText('Not marked yet');

  await row.getByRole('button', { name: 'Mark needs work', exact: true }).click();
  await expect(row.locator('[data-mark]')).toHaveText('Needs work');
  await row.getByRole('button', { name: 'Make practice card', exact: true }).click();
  await expect(row.getByText('Practice card made', { exact: true })).toBeVisible();
  await row.getByRole('button', { name: 'Mark defended', exact: true }).click();
  await expect(row.locator('[data-mark]')).toHaveText('Defended');

  expect(marks.map(m => [m.mark, m.expectedStoryVersion, m.expectedMarkRevision])).toEqual([['needs-work', story.version, 0], ['defended', story.version, 1]]);
  expect(marks.every(m => typeof m.requestId === 'string')).toBe(true);
  const views = await (await page.request.get(`/api/stories/${story.id}/claims`, { headers })).json();
  expect([views[0].mark, views[0].markRevision, typeof views[0].cardId]).toEqual(['defended', 2, 'string']);
});
