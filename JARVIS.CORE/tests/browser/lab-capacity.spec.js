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
