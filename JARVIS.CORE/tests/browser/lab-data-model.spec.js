const { test, expect } = require('@playwright/test');

// ADR 0055 §5 browser slice: the data-model editor. The sample model is checked by Core and each finding is shown with the kind of
// check that produced it (structural, naming heuristic, declared dependencies) and Core's notice. A fixed model clears the findings;
// a line the page can't read is refused with its number and no request. Nothing is written.
test('the owner checks a data model and fixes it', async ({ page }) => {
  const headers = { 'X-Jarvis-Key': 'browser-test-only-key' };
  const bodies = [];
  page.on('request', request => {
    if (request.method() === 'POST' && request.url().endsWith('/api/lab/v1/labs/data-model')) bodies.push(request.postDataJSON());
  });

  await page.goto('/'); await page.getByLabel('API key', { exact: true }).fill(headers['X-Jarvis-Key']);
  await page.getByRole('button', { name: 'Connect', exact: true }).click();
  await page.getByRole('button', { name: 'Lab calculators', exact: true }).click();
  const panel = page.locator('[data-panel=labs]');
  const findings = panel.locator('[data-model-findings]');

  // The sample: Customer has no key and a repeating phone group; OrderLine's product_name depends on part of its key.
  await panel.getByRole('button', { name: 'Check model', exact: true }).click();
  await expect(findings.locator('[data-finding="primary-key"]').getByText('Structural check')).toBeVisible();
  await expect(findings.locator('[data-finding="1nf-repeating-group"]').getByText('Naming heuristic')).toBeVisible();
  await expect(findings.locator('[data-finding="2nf-partial-dependency"]').getByText('From your declared dependencies')).toBeVisible();
  await expect(findings.getByText(/^2NF and 3NF findings follow only from the dependencies you declared/)).toBeVisible();
  expect(bodies[0].dependencies).toEqual([{ entity: 'OrderLine', determinant: ['product_id'], dependent: ['product_name'] }]);

  // A fixed model: products split out, Customer keyed with one phone column.
  await panel.getByLabel('Model', { exact: true }).fill([
    'Product: product_id pk, product_name',
    'OrderLine: order_id pk, product_id pk, product_id_ref fk Product, qty',
    'Customer: customer_id pk, phone, name',
    'rel OrderLine many-one Product',
  ].join('\n'));
  await panel.getByRole('button', { name: 'Check model', exact: true }).click();
  await expect(findings.getByRole('heading', { name: 'No findings' })).toBeVisible();
  await expect(findings.getByText("Normal form beyond 1NF can't be checked without your dependencies.")).toBeVisible();
  expect(bodies.at(-1).relationships).toEqual([{ from: 'OrderLine', to: 'Product', fromCardinality: 'many', toCardinality: 'one' }]);

  // A line the page can't read: refused with its number, no request, no stale findings.
  const before = bodies.length;
  await panel.getByLabel('Model', { exact: true }).fill('Order: id pk\nthis is not a line');
  await panel.getByRole('button', { name: 'Check model', exact: true }).click();
  await expect(page.getByText('Line 2: start with "Entity:", "dep" or "rel".')).toBeVisible();
  await expect(findings.locator('[data-finding]')).toHaveCount(0);
  expect(bodies.length).toBe(before);
});

// E227-1 carried here: after the shell's erase wipe blanks the model text, reopening the page restores the sample model.
test('the sample model comes back after the erase wipe', async ({ page }) => {
  await page.goto('/'); await page.getByLabel('API key', { exact: true }).fill('browser-test-only-key');
  await page.getByRole('button', { name: 'Connect', exact: true }).click();
  const tab = page.getByRole('button', { name: 'Lab calculators', exact: true }); await tab.click();
  const panel = page.locator('[data-panel=labs]');
  await page.evaluate(() => { for (const field of document.querySelectorAll('[data-panel] input,[data-panel] textarea')) { if (field.type === 'checkbox' || field.type === 'radio') field.checked = false; else field.value = ''; } });
  await page.getByRole('button', { name: 'Conversations', exact: true }).click(); await tab.click();
  await expect(panel.getByLabel('Model', { exact: true })).toHaveValue(/^OrderLine: order_id pk/);
  await panel.getByRole('button', { name: 'Check model', exact: true }).click();
  await expect(panel.locator('[data-model-findings] [data-finding="2nf-partial-dependency"]')).toBeVisible();
});
