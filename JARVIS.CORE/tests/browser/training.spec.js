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

// Review E409-1: replies are applied in the order they were asked for, not the order they arrive.
async function openTraining(page) {
  await page.goto('/'); await page.getByLabel('API key', { exact: true }).fill('browser-test-only-key');
  await page.getByRole('button', { name: 'Connect', exact: true }).click();
  await page.getByRole('button', { name: 'Daily briefing', exact: true }).click();
  const card = page.locator('#training');
  await expect(card.locator('h4')).toHaveCount(7);
  return card;
}

async function hold(page, path, fail = false) {
  let release, arrived; const released = new Promise(r => { release = r; }); const seen = new Promise(r => { arrived = r; });
  let used = false;
  await page.route(url => new URL(url).pathname === path, async route => {
    if (used || route.request().method() !== 'GET') return route.fallback();
    used = true; const response = fail ? null : await route.fetch(); arrived(); await released;
    if (fail) await route.abort(); else await route.fulfill({ response });
  });
  return { release: () => release(), seen };
}

test('a read that started before a save does not bring the old preferences back', async ({ page }) => {
  const card = await openTraining(page);
  const read = await hold(page, '/api/workouts/preferences');
  await page.getByRole('button', { name: 'Daily briefing', exact: true }).click(); await read.seen;   // a reload is in flight
  const before = await (await page.request.get('/api/workouts/preferences', { headers })).json();
  const sessions = card.getByLabel('Main sessions a day', { exact: true });
  const wanted = before.preferences.sessionsPerDay === 1 ? '2' : '1';
  await sessions.fill(wanted);
  await card.getByRole('button', { name: 'Save training preferences', exact: true }).click();
  await expect(card).toContainText('Training preferences saved.');
  read.release(); await page.waitForTimeout(300);
  await expect(sessions).toHaveValue(wanted);
  // The page still holds the saved revision, so the next save is accepted rather than refused as a change elsewhere.
  await card.getByLabel('Rest days a week', { exact: true }).fill(String(before.preferences.restDaysPerWeek === 1 ? 2 : 1));
  await card.getByRole('button', { name: 'Save training preferences', exact: true }).click();
  await expect.poll(async () => (await (await page.request.get('/api/workouts/preferences', { headers })).json()).revision).toBe(before.revision + 2);
  await expect(card).not.toContainText('changed somewhere else');
});

test('an older read that fails does not wipe a newer training week', async ({ page }) => {
  const card = await openTraining(page);
  const failing = await hold(page, '/api/workouts/preferences', true);
  await page.getByRole('button', { name: 'Daily briefing', exact: true }).click(); await failing.seen;   // first reload, held
  await page.getByRole('button', { name: 'Daily briefing', exact: true }).click();                         // second reload succeeds
  await expect(card.locator('h4')).toHaveCount(7);
  failing.release(); await page.waitForTimeout(300);
  await expect(card).not.toContainText('The training week is unavailable.');
  await expect(card.locator('h4')).toHaveCount(7);
});

test('half hours of sleep can be saved', async ({ page }) => {
  const card = await openTraining(page);
  await card.getByLabel('Least sleep (hours)', { exact: true }).fill('6.5');
  await card.getByRole('button', { name: 'Save training preferences', exact: true }).click();
  await expect(card).toContainText('Training preferences saved.');
  const after = await (await page.request.get('/api/workouts/preferences', { headers })).json();
  expect(after.preferences.minSleepMinutes).toBe(390);
});
