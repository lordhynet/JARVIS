const { test, expect } = require('@playwright/test');
// ADR 0083 slice 2: a .docx goes to Core as raw bytes and fills the source box for review; a text file stays local; nothing is
// imported until the owner submits; only the latest selection on the current connection may fill the box.
async function connect(page) { await page.goto('/'); await page.getByLabel('API key', { exact: true }).fill('browser-test-only-key'); await page.getByLabel('Owner key (optional)', { exact: true }).fill('browser-test-only-owner-management-123456789'); await page.getByRole('button', { name: 'Connect', exact: true }).click(); }
async function open(page) {
  await connect(page);
  await expect(page.locator('#notice')).toContainText('Connected');
  await page.getByRole('button', { name: 'CV & interview archive', exact: true }).click();
  return page.locator('[data-panel=imports]');
}
const docx = (name, text) => ({ name, mimeType: 'application/vnd.openxmlformats-officedocument.wordprocessingml.document', buffer: Buffer.from('PK\u0003\u0004' + text) });

test('a Word file is sent as raw bytes and fills the box without importing', async ({ page }) => {
  const seen = { extract: [], imports: 0 };
  await page.route('**/api/imports/extract', async route => {
    seen.extract.push({ type: route.request().headers()['content-type'], body: route.request().postDataBuffer().toString('latin1') });
    await route.fulfill({ json: { text: 'Jane Doe\nPayments engineer', characters: 26, truncated: false, format: 'docx' } });
  });
  page.on('request', request => { if (request.method() === 'POST' && new URL(request.url()).pathname === '/api/imports') seen.imports++; });
  const panel = await open(page);
  await panel.getByLabel('Load a text or Word (.docx) file', { exact: true }).setInputFiles(docx('cv.docx', 'fixture-bytes'));
  await expect(panel.getByLabel('Source text or interview transcript', { exact: true })).toHaveValue('Jane Doe\nPayments engineer');
  await expect(page.locator('#notice')).toContainText('Check the extracted text before importing. Formatting is not kept.');
  expect(seen.extract).toEqual([{ type: 'application/octet-stream', body: 'PK\u0003\u0004fixture-bytes' }]);
  expect(seen.imports).toBe(0);
});

test('a text file stays in the browser', async ({ page }) => {
  let extracts = 0;
  await page.route('**/api/imports/extract', route => { extracts++; return route.abort(); });
  const panel = await open(page);
  await panel.getByLabel('Load a text or Word (.docx) file', { exact: true }).setInputFiles({ name: 'cv.txt', mimeType: 'text/plain', buffer: Buffer.from('Plain CV text') });
  await expect(panel.getByLabel('Source text or interview transcript', { exact: true })).toHaveValue('Plain CV text');
  expect(extracts).toBe(0);
});

test('a refused Word file shows the fixed message and leaves the box alone', async ({ page }) => {
  await page.route('**/api/imports/extract', route => route.fulfill({ status: 415, json: { error: 'Only Word .docx documents are supported.' } }));
  const panel = await open(page);
  const box = panel.getByLabel('Source text or interview transcript', { exact: true });
  await box.fill('kept');
  await panel.getByLabel('Load a text or Word (.docx) file', { exact: true }).setInputFiles(docx('macro.docx', 'x'));
  await expect(page.locator('#notice')).toContainText('Only Word .docx documents are supported.');
  await expect(box).toHaveValue('kept');
});

test('a truncated extraction says so', async ({ page }) => {
  await page.route('**/api/imports/extract', route => route.fulfill({ json: { text: 'Long CV', characters: 7, truncated: true, format: 'docx' } }));
  const panel = await open(page);
  await panel.getByLabel('Load a text or Word (.docx) file', { exact: true }).setInputFiles(docx('long.docx', 'x'));
  await expect(page.locator('#notice')).toContainText('Only the first 100,000 characters were kept.');
});

test('only the latest selection fills the box', async ({ page }) => {
  let release; const held = new Promise(resolve => { release = resolve; });
  await page.route('**/api/imports/extract', async route => {
    const body = route.request().postDataBuffer().toString('latin1');
    if (body.includes('first')) { await held; return route.fulfill({ json: { text: 'FIRST', characters: 5, truncated: false, format: 'docx' } }); }
    return route.fulfill({ json: { text: 'SECOND', characters: 6, truncated: false, format: 'docx' } });
  });
  const panel = await open(page);
  const input = panel.getByLabel('Load a text or Word (.docx) file', { exact: true });
  const box = panel.getByLabel('Source text or interview transcript', { exact: true });
  const firstSent = page.waitForRequest(request => request.url().endsWith('/api/imports/extract'));
  await input.setInputFiles(docx('a.docx', 'first')); await firstSent;
  await input.setInputFiles(docx('b.docx', 'second'));
  await expect(box).toHaveValue('SECOND');
  const firstAnswered = page.waitForResponse(response => response.url().endsWith('/api/imports/extract'));
  release(); await firstAnswered;
  await panel.getByRole('button', { name: 'Refresh imported sources', exact: true }).click();
  await expect(box).toHaveValue('SECOND');
});

test('disconnecting discards a pending extraction', async ({ page }) => {
  let release; const held = new Promise(resolve => { release = resolve; });
  await page.route('**/api/imports/extract', async route => { await held; return route.fulfill({ json: { text: 'LATE', characters: 4, truncated: false, format: 'docx' } }); });
  const panel = await open(page);
  const sent = page.waitForRequest(request => request.url().endsWith('/api/imports/extract'));
  await panel.getByLabel('Load a text or Word (.docx) file', { exact: true }).setInputFiles(docx('cv.docx', 'x')); await sent;
  await page.getByRole('button', { name: 'Connections', exact: true }).click(); await page.getByRole('button', { name: 'Disconnect this tab', exact: true }).click();
  release();
  await connect(page);
  await page.getByRole('button', { name: 'CV & interview archive', exact: true }).click();
  await expect(panel.getByLabel('Source text or interview transcript', { exact: true })).toHaveValue('');
});

// E371-1: a pending extraction owns the draft. The box is read-only and import is refused until it settles, and a reset abandons it.
async function heldExtraction(page, reply = 'EXTRACTED FILE TEXT') {
  let release; const held = new Promise(resolve => { release = resolve; });
  await page.route('**/api/imports/extract', async route => { await held; return route.fulfill({ json: { text: reply, characters: reply.length, truncated: false, format: 'docx' } }); });
  return () => release();
}

test('the box is read-only while a Word file is read, so the reply cannot overwrite later edits', async ({ page }) => {
  const release = await heldExtraction(page);
  const panel = await open(page);
  const box = panel.getByLabel('Source text or interview transcript', { exact: true });
  await box.fill('OWNER TEXT');
  const sent = page.waitForRequest(request => request.url().endsWith('/api/imports/extract'));
  await panel.getByLabel('Load a text or Word (.docx) file', { exact: true }).setInputFiles(docx('cv.docx', 'x')); await sent;
  await expect(box).toHaveJSProperty('readOnly', true);
  await expect(page.locator('#notice')).toContainText('Reading the Word file');
  release();
  await expect(box).toHaveValue('EXTRACTED FILE TEXT');
  await expect(box).toHaveJSProperty('readOnly', false);
  await box.fill('OWNER EDIT AFTER');
  await expect(box).toHaveValue('OWNER EDIT AFTER');
});

test('import is refused while a newly selected file is still loading', async ({ page }) => {
  const release = await heldExtraction(page);
  let imports = 0;
  await page.route('**/api/imports', route => { if (route.request().method() === 'POST') imports++; return route.continue(); });
  const panel = await open(page);
  await panel.getByLabel('Document title', { exact: true }).fill('New CV');
  const box = panel.getByLabel('Source text or interview transcript', { exact: true });
  await box.fill('OLD DOCUMENT TEXT');
  await panel.getByLabel('I consent to storing this document in Core', { exact: true }).check();
  const sent = page.waitForRequest(request => request.url().endsWith('/api/imports/extract'));
  await panel.getByLabel('Load a text or Word (.docx) file', { exact: true }).setInputFiles(docx('new.docx', 'x')); await sent;
  await panel.getByRole('button', { name: 'Import into Core', exact: true }).click();
  await expect(page.locator('#notice')).toContainText('Wait for the file to finish loading before importing.');
  expect(imports).toBe(0);
  release();
  await expect(box).toHaveValue('EXTRACTED FILE TEXT');
  expect(imports).toBe(0);
});

test('a reset draft is not refilled by a late reply', async ({ page }) => {
  const release = await heldExtraction(page, 'LATE');
  const panel = await open(page);
  const box = panel.getByLabel('Source text or interview transcript', { exact: true });
  const sent = page.waitForRequest(request => request.url().endsWith('/api/imports/extract'));
  await panel.getByLabel('Load a text or Word (.docx) file', { exact: true }).setInputFiles(docx('cv.docx', 'x')); await sent;
  await page.evaluate(() => document.querySelector('[data-panel=imports] form').reset());
  await expect(box).toHaveJSProperty('readOnly', false);
  const answered = page.waitForResponse(response => response.url().endsWith('/api/imports/extract'));
  release(); await answered;
  await panel.getByRole('button', { name: 'Refresh imported sources', exact: true }).click();
  await expect(box).toHaveValue('');
});
