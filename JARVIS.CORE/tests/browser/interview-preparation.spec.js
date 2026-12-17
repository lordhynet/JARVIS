const { test, expect } = require('@playwright/test');
const { randomUUID } = require('crypto');

// ADR 0090 slice 2: the interview date on an application, and the block that shows the nearest interview and the stories to strengthen.
const headers = { 'X-Jarvis-Key': 'browser-test-only-key' };
const VIEW = '**/api/career/interview-preparation';

async function application(page) {
  const now = new Date();
  const goal = await page.request.post('/api/goals', { headers, data: { requestId: randomUUID(), expectedRevision: null, title: 'Career ' + randomUUID().slice(0, 8),
    brief: 'Find a backend role', workflow: 'career-plan', allowCloudProcessing: true,
    nextReviewAt: new Date(now.getTime() + 86400000).toISOString(), deadline: new Date(now.getTime() + 30 * 86400000).toISOString(), status: 'Paused' } });
  expect(goal.ok(), await goal.text()).toBeTruthy();
  const company = 'Interview Co ' + randomUUID().slice(0, 8);
  const made = await page.request.post('/api/career/applications', { headers, data: { requestId: randomUUID(), goalId: (await goal.json()).id, company, role: 'Engineer', status: 'applied' } });
  expect(made.ok(), await made.text()).toBeTruthy();
  return { company, id: (await made.json()).id };
}

async function open(page) {
  await page.goto('/'); await page.getByLabel('API key', { exact: true }).fill(headers['X-Jarvis-Key']);
  await page.getByRole('button', { name: 'Connect', exact: true }).click();
  await page.getByRole('button', { name: 'Job applications', exact: true }).click();
  const panel = page.locator('[data-panel=careers]');
  return { panel, block: panel.locator('[data-interview-preparation]') };
}

test('the owner sets, keeps and clears an interview date', async ({ page }) => {
  const { company, id } = await application(page);
  const sent = [];
  page.on('request', r => { if (r.url().endsWith(`/applications/${id}/interview-date`)) sent.push(r.postDataJSON()); });
  const { panel, block } = await open(page);
  const card = panel.locator(`[data-application="${id}"]`);
  await expect(card).toBeVisible();

  await card.getByRole('button', { name: 'Save interview date', exact: true }).click();                     // nothing chosen: nothing sent
  await expect(page.locator('#notice')).toContainText('Choose an interview date first.');
  expect(sent).toEqual([]);

  const date = new Date(Date.now() + 2 * 86400000).toISOString().slice(0, 10);
  await card.getByLabel(`Interview date for ${company}`, { exact: true }).fill(date);
  await card.getByRole('button', { name: 'Save interview date', exact: true }).click();
  await expect(card).toContainText(`Interview ${date}`);
  await expect(block).toContainText(`${company} · Engineer`);

  await card.getByLabel(`Follow-up for ${company}`, { exact: true }).fill(date);                            // an ordinary edit keeps it
  await card.getByRole('button', { name: 'Save follow-up', exact: true }).click();
  await expect(card).toContainText(`Next follow-up ${date}`); await expect(card).toContainText(`Interview ${date}`);

  await card.getByRole('button', { name: 'Move to withdrawn', exact: true }).click();                       // closed: not used, can only be cleared
  await expect(panel.locator('[data-column="closed"]').locator(`[data-application="${id}"]`)).toHaveCount(1);
  await expect(block).not.toContainText(company);
  await expect(card.getByRole('button', { name: 'Save interview date', exact: true })).toHaveCount(0);
  await card.getByRole('button', { name: 'Clear interview date', exact: true }).click();
  await expect(card).not.toContainText(`Interview ${date}`);
  await expect(card.getByRole('button', { name: 'Clear interview date', exact: true })).toHaveCount(0);
  expect(sent).toEqual([{ expectedRevision: 1, interviewOn: date }, { expectedRevision: 4, interviewOn: null }]);
});

test('stories to strengthen are shown as text and open in the Story Bank', async ({ page }) => {
  const title = '<img src=x onerror=alert(1)> ' + randomUUID().slice(0, 8), gone = randomUUID();
  const saved = await page.request.post('/api/stories', { headers, data: { requestId: randomUUID(), content: { title, companyProject: 'Acme', serviceFeature: 'Ledger' } } });
  expect(saved.ok(), await saved.text()).toBeTruthy();
  const story = await saved.json();
  await page.route(VIEW, route => route.fulfill({ json: { windowDays: 7, moreInterviews: 1, moreStories: 4, message: '6 stories to strengthen before the interview.',
    scoreMeaning: 'The score shows how complete the written story is.',
    interview: { applicationId: randomUUID(), company: '<b>Bold Co</b>', role: '<i>Engineer</i>', interviewOn: '2027-01-02', daysLeft: 1 },
    stories: [{ storyId: story.id, title, score: 6, level: 'draft', followUp: '<u>What was the situation?</u>' },
      { storyId: gone, title: 'Deleted since', score: 50, level: 'usable', followUp: null }] } }));
  const { panel, block } = await open(page);
  await expect(block).toContainText('<b>Bold Co</b> · <i>Engineer</i> · tomorrow (2027-01-02)');
  await expect(block).toContainText('1 more in the next 7 days.'); await expect(block).toContainText('4 more to strengthen');
  await expect(block).toContainText('<u>What was the situation?</u>'); await expect(block).toContainText('how complete the written story is');
  await expect(block.locator('img, b, i, u')).toHaveCount(0);

  await block.locator(`[data-strengthen="${story.id}"]`).getByRole('button').click();
  const stories = page.locator('[data-panel=stories]');
  await expect(stories).toBeVisible(); await expect(stories.getByLabel('Title', { exact: true })).toHaveValue(title);
  await expect(stories.getByRole('button', { name: 'Save changes · v1', exact: true })).toBeVisible();

  // A story deleted since the block was read: said so, and the editor keeps what it had.
  await page.getByRole('button', { name: 'Job applications', exact: true }).click(); await expect(panel).toBeVisible();
  await block.locator(`[data-strengthen="${gone}"]`).getByRole('button').click();
  await expect(page.locator('#notice')).toContainText('no longer in your Story Bank');
  await expect(stories.getByLabel('Title', { exact: true })).toHaveValue(title);
});

test('a failed read says unavailable, never that there is no interview', async ({ page }) => {
  const { id } = await application(page);
  await page.route(VIEW, route => route.fulfill({ status: 500, json: { error: 'Broken' } }));
  const { panel, block } = await open(page);
  await expect(block).toContainText('unavailable'); await expect(block).not.toContainText('No interview');
  await expect(panel.locator(`[data-application="${id}"]`)).toBeVisible();                                  // the board still loads
});
