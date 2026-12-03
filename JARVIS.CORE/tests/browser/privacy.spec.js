const { test, expect } = require('@playwright/test');
test('owner credential is attached only to administrative requests', async ({ page }) => {
  const ordinary = []; const ownerCalls = [];
  page.on('request', request => {
    if (request.url().includes('/api/')) {
      const owner = request.headers()['x-jarvis-owner-key'];
      if (request.url().endsWith('/api/privacy/export')) ownerCalls.push(owner);
      else if (request.method() === 'GET') ordinary.push(owner);
    }
  });
  await page.goto('/'); await page.getByLabel('API key', { exact: true }).fill('browser-test-only-key');
  await page.getByLabel('Owner key (optional)', { exact: true }).fill('browser-test-only-owner-management-123456789');
  await page.getByRole('button', { name: 'Connect', exact: true }).click();
  await page.getByRole('button', { name: 'Privacy & data', exact: true }).click();
  await expect(page.locator('[data-panel=privacy]')).toContainText('Core active');
  const download = page.waitForEvent('download');
  await page.getByRole('button', { name: 'Download Core data export', exact: true }).click(); await download;
  expect(ordinary.length).toBeGreaterThan(0); expect(ordinary.every(value => value === undefined)).toBeTruthy();
  expect(ownerCalls).toEqual(['browser-test-only-owner-management-123456789']);
});
test('privacy preview and export are available without destructive confirmation', async ({ page }) => {
  await page.goto('/'); await page.getByLabel('API key', { exact: true }).fill('browser-test-only-key'); await page.getByLabel('Owner key (optional)', { exact: true }).fill('browser-test-only-owner-management-123456789');
  await page.getByRole('button', { name: 'Connect', exact: true }).click();
  await page.getByRole('button', { name: 'Privacy & data', exact: true }).click();
  const panel = page.locator('[data-panel=privacy]'); await expect(panel).toContainText('Core active');
  await expect(panel).toContainText('Automatic retention: disabled');
  await panel.getByLabel('Type ERASE MY CORE DATA', { exact: true }).fill('yes');
  await panel.getByRole('button', { name: 'Erase Core data', exact: true }).click();
  await expect(panel).toContainText('Core active');
  const download = page.waitForEvent('download'); await panel.getByRole('button', { name: 'Download Core data export', exact: true }).click();
  expect((await download).suggestedFilename()).toMatch(/^jarvis-core-.*\.json$/);
});

test('confirmed erasure clears private browser drafts and renders the reopen flow', async ({ page }) => {
  // Exercise browser state cleanup without erasing the shared test server database.
  let erased = false;
  await page.route('**/api/privacy/status', async route => route.fulfill({ json: {
    epoch: erased ? 1 : 0, revision: erased ? 2 : 1, erased, erasedAt: null, erasureRequestId: null
  } }));
  await page.route('**/api/privacy/erase', async route => {
    expect(route.request().postDataJSON().confirmation).toBe('ERASE MY CORE DATA'); erased = true;
    await route.fulfill({ json: { epoch: 1, revision: 2, erased: true } });
  });
  await page.goto('/'); await page.getByLabel('API key', { exact: true }).fill('browser-test-only-key'); await page.getByLabel('Owner key (optional)', { exact: true }).fill('browser-test-only-owner-management-123456789');
  await page.getByRole('button', { name: 'Connect', exact: true }).click();
  await page.locator('#session-title').fill('Private unsaved title');
  let release;
  const held = new Promise(resolve => { release = resolve; });
  let received;
  const started = new Promise(resolve => { received = resolve; });
  await page.route('**/api/sessions', async route => {
    received(); await held;
    await route.fulfill({ json: [{ id: 'old-session', title: 'Old private response', activity: 'General', status: 'Active' }] });
  });
  await page.getByRole('button', { name: 'Conversations', exact: true }).click(); await started;
  await page.getByRole('button', { name: 'Privacy & data', exact: true }).click();
  const panel = page.locator('[data-panel=privacy]'); await expect(panel).toContainText('Core active');
  await panel.getByLabel('Type ERASE MY CORE DATA', { exact: true }).fill('ERASE MY CORE DATA');
  await panel.getByRole('button', { name: 'Erase Core data', exact: true }).click();
  await expect(panel).toContainText('Core data erased');
  await expect(panel.getByLabel('Type START A NEW CORE', { exact: true })).toBeVisible();
  release();
  await expect(page.locator('#notice')).toContainText('previous Core connection');
  await expect(page.locator('#session-title')).toHaveValue('');
  await expect(page.locator('#session-list')).toBeEmpty();
});

test('removing language practice history needs the exact phrase and the owner credential', async ({ page }) => {
  // Mocked: the shared test server keeps its data. Core itself enforces the privacy step-up and the switch.
  const calls = []; let previews = 0, previewsBefore = 0;
  page.on('request', request => { if (request.url().endsWith('/api/privacy/retention/preview')) previews++; });
  await page.route('**/api/training/language-practice/remove', async route => {
    calls.push(route.request().headers()['x-jarvis-owner-key']);
    await route.fulfill({ json: { turns: 4, receipts: 4, drills: 2, pendingStarts: 1, bindings: 1 } });
  });
  await page.goto('/'); await page.getByLabel('API key', { exact: true }).fill('browser-test-only-key');
  await page.getByLabel('Owner key (optional)', { exact: true }).fill('browser-test-only-owner-management-123456789');
  await page.getByRole('button', { name: 'Connect', exact: true }).click();
  await page.getByRole('button', { name: 'Privacy & data', exact: true }).click();
  const panel = page.locator('[data-panel=privacy]'); await expect(panel).toContainText('Language practice history');
  await panel.getByLabel('Type REMOVE LANGUAGE PRACTICE', { exact: true }).fill('yes');
  await panel.getByRole('button', { name: 'Remove language practice history', exact: true }).click();
  await expect(page.locator('#notice')).toContainText('Type REMOVE LANGUAGE PRACTICE exactly.');
  expect(calls).toEqual([]);
  previewsBefore = previews;
  await panel.getByLabel('Type REMOVE LANGUAGE PRACTICE', { exact: true }).fill('REMOVE LANGUAGE PRACTICE');
  await panel.getByRole('button', { name: 'Remove language practice history', exact: true }).click();
  await expect(page.locator('#notice')).toContainText('Language practice history removed: 4 turns, 2 drills, 1 pending starts.');
  expect(calls).toEqual(['browser-test-only-owner-management-123456789']);
  await expect.poll(() => previews).toBeGreaterThan(previewsBefore);   // the view reloads after removal
});
