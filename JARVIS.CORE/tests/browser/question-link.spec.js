const { test, expect } = require('@playwright/test');

// ADR 0060 slice 3: a worked explanation's practice link (?question=<id>) opens Technical practice with that question selected for an
// ordinary drill, once, and is removed from the address. Nothing is started or saved. A question in an open exam (ADR 0052) is never
// preselected; an unknown question only gives a notice.
const cache = '735a3100-44bf-4f9b-8db5-000000000030';   // "A cache that doesn't lie", linked from the cache lesson

async function connect(page, query) {
  await page.goto(`/${query}`);
  await page.getByLabel('API key', { exact: true }).fill('browser-test-only-key');
  await page.getByRole('button', { name: 'Connect', exact: true }).click();
}

test('a practice link selects its question in Technical practice and leaves the address clean', async ({ page }) => {
  const posts = [];
  page.on('request', r => { if (r.method() === 'POST' && r.url().includes('/api/training/')) posts.push(r.url()); });
  await connect(page, `?question=${cache}`);
  const panel = page.locator('[data-panel=training]');
  await expect(panel).toBeVisible();
  await expect(panel.getByLabel('Technical question', { exact: true })).toHaveValue(cache);
  await expect(page.locator('#notice')).toHaveText("Selected for practice: A cache that doesn't lie");
  expect(new URL(page.url()).search).toBe('');
  expect(posts).toEqual([]);   // selecting starts nothing
});

test('a question in an open exam is not preselected', async ({ page }) => {
  // The server marks a question withheld while it is in an open exam step; simulate that for the linked question only.
  await page.route('**/api/training/questions', async route => {
    const response = await route.fetch(); const questions = await response.json();
    await route.fulfill({ response, json: questions.map(q => q.id === cache ? { ...q, withheld: true } : q) });
  });
  await connect(page, `?question=${cache}`);
  const panel = page.locator('[data-panel=training]');
  await expect(panel).toBeVisible();
  await expect(page.locator('#notice')).toHaveText('That question is part of an open exam. Finish or cancel the exam first.');
  await expect(panel.getByLabel('Technical question', { exact: true })).not.toHaveValue(cache);
});

test('an unknown question only gives a notice, and a malformed link is ignored', async ({ page }) => {
  await connect(page, '?question=735a3100-44bf-4f9b-8db5-999999999999');
  await expect(page.locator('#notice')).toHaveText('That practice question is no longer available.');

  await connect(page, '?question=not-a-question');
  await expect(page.locator('#notice')).toHaveText('Connected. Your saved sessions are ready.');
  await expect(page.locator('[data-panel=training]')).toBeHidden();
});

// TQP-M2: when the refused open-exam question is the list's first (default) entry, it must not stay selected.
test('a refused question is moved off even when it is the first in the list', async ({ page }) => {
  let first = null;
  await page.route('**/api/training/questions', async route => {
    const response = await route.fetch(); const questions = await response.json(); first = questions[0].id;
    await route.fulfill({ response, json: questions.map((q, i) => i === 0 ? { ...q, withheld: true } : q) });
  });
  // Look up the first id before following a link to it.
  await connect(page, '');
  await page.getByRole('button', { name: 'Technical practice', exact: true }).click();
  await expect.poll(() => first).not.toBeNull();
  await connect(page, `?question=${first}`);
  await expect(page.locator('#notice')).toHaveText('That question is part of an open exam. Finish or cancel the exam first.');
  await expect(page.locator('[data-panel=training]').getByLabel('Technical question', { exact: true })).not.toHaveValue(first);
});

// TQP-M1: a link whose question list is still loading when the tab disconnects applies nothing, then or after reconnecting.
test('disconnecting while the linked question loads applies nothing, then or later', async ({ page }) => {
  let release; const held = new Promise(resolve => { release = resolve; }); let holding = true;
  await page.route('**/api/training/questions', async route => {
    if (holding) { holding = false; await held; }
    await route.continue();
  });
  await connect(page, `?question=${cache}`);
  await expect.poll(() => holding).toBe(false);                               // the first list read is in flight
  await page.evaluate(() => document.getElementById('disconnect').click());
  release();
  await page.waitForTimeout(500);
  await expect(page.locator('#notice')).not.toHaveText(/Selected for practice/);

  // Reconnect in the same tab, without reloading the page, so any state the module kept would still be there.
  await page.getByLabel('API key', { exact: true }).fill('browser-test-only-key');
  await page.getByRole('button', { name: 'Connect', exact: true }).click();
  await expect(page.locator('#notice')).toHaveText('Connected. Your saved sessions are ready.');
  await page.getByRole('button', { name: 'Technical practice', exact: true }).click();
  const select = page.locator('[data-panel=training]').getByLabel('Technical question', { exact: true });
  await expect(select).not.toHaveValue('');
  await expect(page.locator('#notice')).not.toHaveText(/Selected for practice/);
});

// TQP-L1: only the question parameter is removed from the address.
test('following a link keeps the rest of the address', async ({ page }) => {
  await connect(page, `?keep=1&question=${cache}#top`);
  await expect(page.locator('#notice')).toHaveText("Selected for practice: A cache that doesn't lie");
  const url = new URL(page.url());
  expect([url.search, url.hash]).toEqual(['?keep=1', '#top']);
});
