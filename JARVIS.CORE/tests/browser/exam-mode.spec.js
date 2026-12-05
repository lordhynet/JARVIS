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
