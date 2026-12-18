const { test, expect } = require('@playwright/test');

// ADR 0091 slice 2: the training week card against the real Core.
const headers = { 'X-Jarvis-Key': 'browser-test-only-key' };

test('the owner sees the training week and changes a preference', async ({ page }) => {
  await page.goto('/'); await page.getByLabel('API key', { exact: true }).fill('browser-test-only-key');
  await page.getByRole('button', { name: 'Connect', exact: true }).click();
  await page.getByRole('button', { name: 'Daily briefing', exact: true }).click();
  const card = page.locator('#training');
  await expect(card).toContainText('JARVIS never books a court or moves a shift.');
  await expect(card.locator('h4')).toHaveCount(7);
  await expect(card.locator('[data-kind=session]').first()).toContainText('Gym');
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBeTruthy();

  const before = await (await page.request.get('/api/workouts/preferences', { headers })).json();
  const sessions = card.getByLabel('Main sessions a day', { exact: true });
  const wanted = before.preferences.sessionsPerDay === 1 ? '2' : '1';
  await sessions.fill(wanted);
  await card.getByRole('button', { name: 'Save training preferences', exact: true }).click();
  await expect(card).toContainText('Training preferences saved.');
  const after = await (await page.request.get('/api/workouts/preferences', { headers })).json();
  expect(after.revision).toBe(before.revision + 1);
  expect(after.preferences.sessionsPerDay).toBe(Number(wanted));
  await expect(sessions).toHaveValue(wanted);

  // A value Core refuses is shown in Core's words, and what was typed stays.
  await card.getByLabel('Least sleep (hours)', { exact: true }).evaluate(input => { input.min = ''; input.max = ''; });
  await card.getByLabel('Least sleep (hours)', { exact: true }).fill('2');
  await card.getByRole('button', { name: 'Save training preferences', exact: true }).click();
  await expect(card).toContainText('Sleep is 4 to 12 hours.');
  await expect(card.getByLabel('Least sleep (hours)', { exact: true })).toHaveValue('2');
});
