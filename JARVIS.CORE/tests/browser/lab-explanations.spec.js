const { test, expect } = require('@playwright/test');

// ADR 0061: the worked explanations in the browser's Lab tab. The same authored lessons the phone plays, stepped through with
// captions, prediction stops, a transcript and the analogy's limit; text only, nothing saved. Practise next appears on the last
// scene and opens Technical practice with the linked question selected, refusing one that is in an open exam.
async function openLab(page) {
  await page.goto('/'); await page.getByLabel('API key', { exact: true }).fill('browser-test-only-key');
  await page.getByRole('button', { name: 'Connect', exact: true }).click();
  await page.getByRole('button', { name: 'Lab calculators', exact: true }).click();
  return page.locator('[data-explanations]');
}

async function toLastScene(section) {
  const next = section.getByRole('button', { name: 'Next', exact: true });
  while (await next.isEnabled()) await next.click();
}

test('the lessons step through their scenes with captions, a transcript and the analogy limit, saving nothing', async ({ page }) => {
  const writes = [];
  page.on('request', r => { if (r.method() !== 'GET' && r.url().includes('/api/')) writes.push(`${r.method()} ${new URL(r.url()).pathname}`); });
  const section = await openLab(page);
  const picker = section.getByLabel('Explanation', { exact: true });
  await expect(picker.locator('option')).toHaveCount(9);
  await picker.selectOption('message-queue');
  await expect(section.locator('[data-step]')).toHaveText(/^Step 1 of \d+: Start with a shop$/);
  await expect(section.locator('[data-route]')).toContainText('Customer → Waiting line');
  await expect(section.getByRole('button', { name: 'Back', exact: true })).toBeDisabled();
  await section.getByRole('button', { name: 'Next', exact: true }).click();
  await expect(section.locator('[data-predict]')).toContainText('What happens to the line');
  await expect(section.locator('[data-practise-next]')).toHaveCount(0);   // not before the last scene
  await section.getByRole('button', { name: 'Show transcript', exact: true }).click();
  const scenes = Number((await section.locator('[data-step]').textContent()).match(/of (\d+)/)[1]);
  await expect(section.locator('[data-transcript] p')).toHaveCount(scenes);
  await expect(section).toContainText('Where the analogy stops: Real queues can process in parallel');
  await section.getByRole('button', { name: 'Restart', exact: true }).click();
  await expect(section.locator('[data-step]')).toHaveText(/^Step 1 of /);
  writes.length = 0;
  await toLastScene(section);
  expect(writes.filter(w => !w.startsWith('POST /api/labs/'))).toEqual([]);   // viewing writes nothing
});

test('text from the lessons is shown literally, never as markup', async ({ page }) => {
  await page.route('**/api/lab/v1/explanations', async route => {
    const response = await route.fetch(); const lessons = await response.json();
    lessons[0].scenes[0].caption = '<b>bold?</b> <img src=x onerror=alert(1)>';
    await route.fulfill({ response, json: lessons });
  });
  const section = await openLab(page);
  await expect(section.locator('[data-explanation-view]')).toContainText('<b>bold?</b> <img src=x onerror=alert(1)>');
  await expect(section.locator('[data-explanation-view] b, [data-explanation-view] img')).toHaveCount(0);
});

test('Practise next on the last scene opens the linked question, and a question in an open exam is refused', async ({ page }) => {
  const section = await openLab(page);
  await section.getByLabel('Explanation', { exact: true }).selectOption('cache');
  await toLastScene(section);
  await section.locator('[data-practise-next]').getByRole('button', { name: "A cache that doesn't lie · System design", exact: true }).click();
  await expect(page.locator('[data-panel=training]')).toBeVisible();
  await expect(page.locator('[data-panel=training]').getByLabel('Technical question', { exact: true })).toHaveValue('735a3100-44bf-4f9b-8db5-000000000030');
  await expect(page.locator('#notice')).toHaveText("Selected for practice: A cache that doesn't lie");

  await page.route('**/api/training/questions', async route => {
    const response = await route.fetch(); const questions = await response.json();
    await route.fulfill({ response, json: questions.map(q => q.id === '735a3100-44bf-4f9b-8db5-000000000065' ? { ...q, withheld: true } : q) });
  });
  await page.getByRole('button', { name: 'Lab calculators', exact: true }).click();
  await section.getByLabel('Explanation', { exact: true }).selectOption('web-request');
  await toLastScene(section);
  await section.locator('[data-practise-next]').getByRole('button').first().click();
  await expect(page.locator('#notice')).toHaveText('That question is part of an open exam. Finish or cancel the exam first.');
});

test('a disconnect while the lessons load leaves the section empty', async ({ page }) => {
  let release; const held = new Promise(resolve => { release = resolve; }); let holding = true;
  await page.route('**/api/lab/v1/explanations', async route => { if (holding) { holding = false; await held; } await route.continue(); });
  const section = await openLab(page);
  await expect.poll(() => holding).toBe(false);
  await page.evaluate(() => document.getElementById('disconnect').click());
  release();
  await page.waitForTimeout(500);
  await expect(section.getByLabel('Explanation', { exact: true }).locator('option')).toHaveCount(0);
  await expect(section.locator('[data-step]')).toHaveCount(0);
});

// BEX-M1: a disconnect while the capacity estimate is still in flight must not start an explanations read afterwards, and must leave
// no error message behind.
test('a disconnect during the capacity estimate starts no later explanations read and leaves the section empty', async ({ page }) => {
  let release; const held = new Promise(resolve => { release = resolve; }); let holding = true;
  await page.route('**/api/lab/v1/labs/capacity', async route => { if (holding) { holding = false; await held; } await route.continue(); });
  let disconnected = false; const lateReads = [];
  page.on('request', r => { if (disconnected && r.url().includes('/api/lab/v1/explanations')) lateReads.push(r.url()); });
  const section = await openLab(page);
  await expect.poll(() => holding).toBe(false);                               // the estimate is in flight
  await page.evaluate(() => document.getElementById('disconnect').click()); disconnected = true;
  release();
  await page.waitForTimeout(500);
  expect(lateReads).toEqual([]);
  await expect(section.getByLabel('Explanation', { exact: true }).locator('option')).toHaveCount(0);
  await expect(section.locator('[data-explanation-view]')).toHaveText('');
});

// BEX-M2: a lesson chosen while a reload of the list is in flight is kept when the reload lands.
test('a lesson picked during a reload is kept when the reload lands', async ({ page }) => {
  const section = await openLab(page);
  const picker = section.getByLabel('Explanation', { exact: true });
  await expect(picker.locator('option')).toHaveCount(9);
  await picker.selectOption('cache');
  let release; const held = new Promise(resolve => { release = resolve; }); let holding = true;
  await page.route('**/api/lab/v1/explanations', async route => { if (holding) { holding = false; await held; } await route.continue(); });
  await page.getByRole('button', { name: 'Technical practice', exact: true }).click();
  await page.getByRole('button', { name: 'Lab calculators', exact: true }).click();   // reloads the list
  await expect.poll(() => holding).toBe(false);
  await picker.selectOption('web-request');
  await section.getByRole('button', { name: 'Next', exact: true }).click();
  release();
  await page.waitForTimeout(500);
  await expect(picker).toHaveValue('web-request');
  await expect(section.locator('[data-step]')).toHaveText(/^Step 2 of /);
});
