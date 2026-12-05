const { test, expect } = require('@playwright/test');

// ADR 0055 §5 browser slice: the capacity page shows Core's estimate for the default assumptions with every formula, recomputes when a
// slider or an exact value changes, keeps slider and number in step, and shows Core's refusal for an out-of-range value. Nothing is
// written: the page only calls the free calculator.
test('the owner sizes a service on the capacity page', async ({ page }) => {
  const headers = { 'X-Jarvis-Key': 'browser-test-only-key' };
  const bodies = [];
  page.on('request', request => {
    if (request.method() === 'POST' && request.url().endsWith('/api/lab/v1/labs/capacity')) bodies.push(request.postDataJSON());
  });

  await page.goto('/'); await page.getByLabel('API key', { exact: true }).fill(headers['X-Jarvis-Key']);
  await page.getByRole('button', { name: 'Connect', exact: true }).click();
  await page.getByRole('button', { name: 'Lab calculators', exact: true }).click();
  const panel = page.locator('[data-panel=labs]');
  const workers = panel.locator('[data-figure="Workers"]');
  // 1,200 requests a second over 200 per worker with 25% headroom: ceil(7.5) = 8 workers, graded exactly, with its formula.
  await expect(workers.getByText('Workers: 8 workers')).toBeVisible();
  await expect(workers.getByText('Graded exactly')).toBeVisible();
  await expect(workers.locator('p').first()).not.toBeEmpty();
  await expect(panel.getByText('An estimate from your assumptions, not measured performance.')).toBeVisible();

  // An exact value moves its slider and recomputes: 2,400 requests a second needs ceil(15) = 15 workers.
  await panel.getByLabel('Peak requests per second', { exact: true }).fill('2400');
  await expect(workers.getByText('Workers: 15 workers')).toBeVisible();
  await expect(panel.getByLabel('Peak requests per second slider', { exact: true })).toHaveValue('2400');

  // The slider moves the number: 4 replicas.
  await panel.getByLabel('Replication factor slider', { exact: true }).fill('4');
  await expect(panel.getByLabel('Replication factor', { exact: true })).toHaveValue('4');
  await expect.poll(() => bodies.at(-1)?.replicationFactor).toBe(4);

  // Core refuses an out-of-range value; the page shows Core's message and no stale figures.
  await panel.getByLabel('Replication factor', { exact: true }).fill('11');
  await expect(page.getByText('Replication factor must be between 1 and 10.')).toBeVisible();
  await expect(panel.locator('[data-figure]')).toHaveCount(0);
  expect(bodies.every(body => Object.keys(body).length === 7)).toBe(true);
});

// E227-1: a blank assumption is missing, not zero. Each of headroom, write fraction and retention, blanked, shows which assumption is
// missing and sends nothing; an explicit 0 is a real value (0% headroom: ceil(1200/200) = 6 workers). An older answer released after a
// field went blank never replaces the notice. After the shell's erase wipe blanks every field, opening the page again restores the
// public defaults instead of sending zeros.
test('a blank capacity assumption is missing, never zero', async ({ page }) => {
  const bodies = []; let hold = false, release, held = false;
  const gate = new Promise(resolve => { release = resolve; });
  await page.route(url => url.pathname === '/api/lab/v1/labs/capacity', async route => {
    bodies.push(route.request().postDataJSON());
    if (hold) { hold = false; const response = await route.fetch(); held = true; await gate; return route.fulfill({ response }); }
    return route.continue();
  });
  await page.goto('/'); await page.getByLabel('API key', { exact: true }).fill('browser-test-only-key');
  await page.getByRole('button', { name: 'Connect', exact: true }).click();
  const tab = page.getByRole('button', { name: 'Lab calculators', exact: true });
  await tab.click();
  const panel = page.locator('[data-panel=labs]');
  const workers = panel.locator('[data-figure="Workers"]');
  await expect(workers.getByText('Workers: 8 workers')).toBeVisible();

  for (const [label, key] of [['Headroom percent', 'headroomPercent'], ['Write fraction', 'writeFraction'], ['Retention days', 'retentionDays']]) {
    const before = bodies.length;
    await panel.getByLabel(label, { exact: true }).fill('');
    await expect(panel.locator('[data-capacity-missing]')).toContainText(label.toLowerCase());
    await expect(panel.locator('[data-figure]')).toHaveCount(0);
    await page.waitForTimeout(400);                                                              // past the debounce
    expect(bodies.length).toBe(before);                                                          // nothing sent
    await panel.getByLabel(label, { exact: true }).fill('0');                                    // an explicit zero is sent as 0
    await expect.poll(() => bodies.at(-1)?.[key]).toBe(0);
    await expect(panel.locator('[data-figure]').first()).toBeVisible();
    await panel.getByLabel(label, { exact: true }).fill(key === 'headroomPercent' ? '25' : key === 'writeFraction' ? '0.5' : '7');
  }
  await panel.getByLabel('Headroom percent', { exact: true }).fill('0');
  await expect(workers.getByText('Workers: 6 workers')).toBeVisible();
  await panel.getByLabel('Headroom percent', { exact: true }).fill('25');
  await expect(workers.getByText('Workers: 8 workers')).toBeVisible();

  // An older answer released after a field went blank: the notice stays.
  hold = true;
  await panel.getByLabel('Peak requests per second', { exact: true }).fill('2400');
  await expect.poll(() => held).toBe(true);
  await panel.getByLabel('Peak requests per second', { exact: true }).fill('');
  await expect(panel.locator('[data-capacity-missing]')).toBeVisible();
  release(); await page.waitForTimeout(500);
  await expect(panel.locator('[data-capacity-missing]')).toBeVisible();
  await expect(panel.locator('[data-figure]')).toHaveCount(0);

  // The shell's erase wipe blanks every panel field after the page's own clear; opening the page again restores the defaults.
  await page.evaluate(() => { for (const field of document.querySelectorAll('[data-panel] input,[data-panel] textarea')) { if (field.type === 'checkbox' || field.type === 'radio') field.checked = false; else field.value = ''; } });
  await page.getByRole('button', { name: 'Conversations', exact: true }).click();
  await tab.click();
  await expect(workers.getByText('Workers: 8 workers')).toBeVisible();
  expect(bodies.at(-1)).toEqual({ peakRequestsPerSecond: 1200, meanPayloadBytes: 2000, writeFraction: 0.5, retentionDays: 7, perWorkerRequestsPerSecond: 200, headroomPercent: 25, replicationFactor: 2 });
});
