const { test, expect } = require('@playwright/test');

// ADR 0052 §5 browser slice: start a guided drill as an exam, see the stage's answer hidden, reveal it with a confirmation (which marks it
// assisted), and save it with a confidence; the saved stage shows the assisted badge and the confidence. The desktop and mobile projects
// share one Core and overlapping exams on a question are refused, so each run cancels its exam at the end.
test('the owner starts an exam, reveals a stage with confirmation and saves it with a confidence', async ({ page }) => {
  await page.goto('/'); await page.getByLabel('API key', { exact: true }).fill('browser-test-only-key');
  await page.getByRole('button', { name: 'Connect', exact: true }).click();
  await page.getByRole('button', { name: 'Technical practice', exact: true }).click();
  const panel = page.locator('[data-panel=training]');
  await panel.getByLabel('Guided drill mode').selectOption('RapidDrill');
  await panel.getByLabel('Start as exam', { exact: true }).check();
  const started = page.waitForResponse(r => r.url().endsWith('/api/training/drills') && r.request().method() === 'POST');
  await panel.getByRole('button', { name: 'Start guided drill', exact: true }).click();
  const startResponse = await started;
  expect(startResponse.request().postDataJSON().exam).toBe(true);
  const { drill } = await startResponse.json();
  await expect(panel).toContainText('RapidDrill · Active · exam');
  await expect(panel.locator('[data-withheld="true"]')).toHaveText('Answer hidden until you submit.');

  const dialogs = [];
  page.on('dialog', async dialog => { dialogs.push(dialog.message()); await dialog.accept(); });
  const revealed = page.waitForResponse(r => /\/steps\/0\/reveal$/.test(r.url()));
  await panel.getByRole('button', { name: 'Reveal (marks this attempt assisted)', exact: true }).click();
  expect((await revealed).ok()).toBe(true);
  expect(dialogs[0]).toContain('marked assisted');
  await expect(panel.locator('[data-revealed="true"]')).toContainText('Revealed (assisted):');

  await panel.getByLabel('Guided answer', { exact: true }).fill('await releases the thread back to the pool while the I/O completes.');
  await panel.getByLabel('Confidence (optional)', { exact: true }).selectOption('4');
  const saved = page.waitForResponse(r => r.url().endsWith('/api/training/attempts') && r.request().method() === 'POST');
  await panel.getByRole('button', { name: 'Save guided stage', exact: true }).click();
  const attempt = await (await saved).json();
  expect([attempt.assisted, attempt.confidence]).toEqual([true, 4]);
  await expect(panel.locator('[data-provenance="assisted"]')).toContainText('confidence 4/5');

  // Close the exam so the other project's run can start its own.
  const view = await (await page.request.get(`/api/training/drills/${drill.id}`, { headers: { 'X-Jarvis-Key': 'browser-test-only-key' } })).json();
  if (view.drill.status === 'Active')
    await page.request.post(`/api/training/drills/${drill.id}/cancel`, { headers: { 'X-Jarvis-Key': 'browser-test-only-key' }, data: { expectedRevision: view.drill.revision } });
});

// E223-1: the assistance read is held after the due cards arrive; disconnecting clears the list and changes the connection, and the late
// answer must not draw the old card back, before or after reconnecting. A current-connection assistance failure still shows the card,
// without the assisted label.
test('a late assistance answer never redraws cards after disconnect', async ({ page }, testInfo) => {
  const headers = { 'X-Jarvis-Key': 'browser-test-only-key' };
  const prompt = `Fence check ${testInfo.project.name} ${Date.now()}`;
  expect((await page.request.post('/api/learning', { headers, data: { domain: 'SystemDesign', prompt, answer: 'Secret answer' } })).ok()).toBe(true);

  let release; const held = new Promise(resolve => { release = resolve; });
  let seen = false; let mode = 'hold';
  await page.route(url => url.pathname === '/api/training/learning/assistance', async route => {
    if (mode === 'fail') return route.fulfill({ status: 500, contentType: 'application/json', body: '{"error":"unavailable"}' });
    seen = true; await held; return route.fulfill({ status: 200, contentType: 'application/json', body: '[]' });
  });

  const connect = async () => {
    await page.getByLabel('API key', { exact: true }).fill(headers['X-Jarvis-Key']);
    await page.getByRole('button', { name: 'Connect', exact: true }).click();
  };
  await page.goto('/'); await connect();
  await page.getByRole('button', { name: 'Learning', exact: true }).click();
  await expect.poll(() => seen).toBe(true);
  await page.evaluate(() => document.getElementById('disconnect').click());          // the shell's disconnect, from any tab
  await page.locator('#learning-list').evaluate(list => list.replaceChildren());   // the view as erase or disconnect leaves it
  release();
  await page.waitForTimeout(500);
  await expect(page.locator('#learning-list').getByText(prompt)).toHaveCount(0);
  await expect(page.locator('#learning-list').getByText('Secret answer')).toHaveCount(0);
  await connect();
  await expect(page.locator('#learning-list').getByText(prompt)).toHaveCount(0);

  // Control: on the current connection, a failed assistance read still shows the cards, just without the assisted label.
  mode = 'fail';
  await page.getByRole('button', { name: 'Learning', exact: true }).click();
  await expect(page.locator('#learning-list').getByText(prompt)).toBeVisible();
  await expect(page.locator('#learning-list [data-assisted]')).toHaveCount(0);
});

// E223-2: the drill read that follows a reveal is held; meanwhile the stage is saved and shows Completed. Releasing the older read must
// not draw the active stage back: the view stays Completed with one assisted answer and no answer form.
test('a late reveal read never replaces newer saved progress', async ({ page }) => {
  page.on('dialog', dialog => dialog.accept());
  let holdNext = false, release, held = false;
  const gate = new Promise(resolve => { release = resolve; });
  await page.route(url => /^\/api\/training\/drills\/[^/]+$/.test(url.pathname), async route => {
    // Core answers now (the post-reveal snapshot); only the delivery of that answer is held.
    if (route.request().method() === 'GET' && holdNext) { holdNext = false; const response = await route.fetch(); held = true; await gate; return route.fulfill({ response }); }
    return route.continue();
  });

  await page.goto('/'); await page.getByLabel('API key', { exact: true }).fill('browser-test-only-key');
  await page.getByRole('button', { name: 'Connect', exact: true }).click();
  await page.getByRole('button', { name: 'Technical practice', exact: true }).click();
  const panel = page.locator('[data-panel=training]');
  await panel.getByLabel('Guided drill mode').selectOption('RapidDrill');
  await panel.getByLabel('Start as exam', { exact: true }).check();
  await panel.getByRole('button', { name: 'Start guided drill', exact: true }).click();
  await expect(panel).toContainText('RapidDrill · Active · exam');

  const revealed = page.waitForResponse(r => /\/steps\/0\/reveal$/.test(r.url()));
  holdNext = true;
  await panel.getByRole('button', { name: 'Reveal (marks this attempt assisted)', exact: true }).click();
  expect((await revealed).ok()).toBe(true);
  await expect.poll(() => held).toBe(true);                                                     // the post-reveal read is in flight

  await panel.getByLabel('Guided answer', { exact: true }).fill('await frees the thread while the I/O completes, then resumes.');
  await panel.getByRole('button', { name: 'Save guided stage', exact: true }).click();
  await expect(panel).toContainText('RapidDrill · Completed · exam');

  release();
  await page.waitForTimeout(750);
  await expect(panel).toContainText('RapidDrill · Completed · exam');
  await expect(panel.getByLabel('Guided answer', { exact: true })).toHaveCount(0);
  await expect(panel.locator('[data-provenance="assisted"]')).toHaveCount(1);
});
