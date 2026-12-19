const { test, expect } = require('@playwright/test');

// ADR 0091 slice 1: the work shifts card against the real Core.
const headers = { 'X-Jarvis-Key': 'browser-test-only-key' };
const ahead = days => { const d = new Date(Date.now() + days * 86400000); return d.toISOString().slice(0, 10); };

test('the owner adds, checks, edits and deletes a shift', async ({ page }) => {
  page.on('dialog', dialog => dialog.accept());
  for (const s of await (await page.request.get('/api/shifts', { headers })).json())
    await page.request.delete(`/api/shifts/${s.id}?expectedRevision=${s.revision}`, { headers });
  await page.goto('/'); await page.getByLabel('API key', { exact: true }).fill('browser-test-only-key');
  await page.getByRole('button', { name: 'Connect', exact: true }).click();
  await page.getByRole('button', { name: 'Daily briefing', exact: true }).click();
  const card = page.locator('#shifts'); await expect(card).toContainText('JARVIS never changes a shift on its own.'); await expect(card).toContainText('No shifts yet.');

  async function add(date, from, to, place) {
    await card.getByLabel('Date', { exact: true }).fill(date); await card.getByLabel('Starts', { exact: true }).fill(from);
    await card.getByLabel('Ends (an earlier time means the next day)').fill(to); await card.getByLabel('Place (optional)').fill(place);
    await card.getByLabel('Time zone', { exact: true }).fill('Europe/London'); await card.getByRole('button', { name: 'Save shift', exact: true }).click();
  }
  const day = ahead(10);
  await add(day, '15:30', '23:59', '<b>Camden Road</b>');
  const rows = card.locator('[data-shift]'), first = rows.first(); await expect(rows).toHaveCount(1);
  await expect(first).toContainText('15:30 – 23:59'); await expect(first).toContainText('8 h 29 min'); await expect(first).toContainText('<b>Camden Road</b>');
  await expect(card.getByLabel('Date', { exact: true })).toHaveValue('');
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBeTruthy();

  // Core refuses an overlap with its own words, and the typed times stay.
  await add(day, '23:00', '07:00', 'Elsewhere'); await expect(card).toContainText('That overlaps your shift');
  await expect(card.getByLabel('Starts', { exact: true })).toHaveValue('23:00'); await expect(card.locator('[data-shift]')).toHaveCount(1);

  // A night shift ends the next day.
  await add(ahead(12), '22:00', '06:00', ''); const night = card.locator('[data-shift]').nth(1);
  await expect(night).toContainText('22:00 – 06:00 (next day)'); await expect(night).toContainText('8 h');

  // An edit starts from what is stored.
  await first.getByRole('button', { name: 'Edit', exact: true }).click();
  await expect(card.getByLabel('Starts', { exact: true })).toHaveValue('15:30'); await expect(card.getByLabel('Place (optional)')).toHaveValue('<b>Camden Road</b>');
  await card.getByLabel('Starts', { exact: true }).fill('14:00'); await card.getByRole('button', { name: 'Save shift', exact: true }).click();
  await expect(first).toContainText('14:00 – 23:59'); await expect(first).toContainText('9 h 59 min');

  // A change made elsewhere is reloaded and the typed times stay for the owner to decide.
  const stored = (await (await page.request.get('/api/shifts', { headers })).json()).find(s => s.localStart.startsWith(day));
  await first.getByRole('button', { name: 'Edit', exact: true }).click();
  expect((await page.request.put(`/api/shifts/${stored.id}`, { headers, data: { expectedRevision: stored.revision,
    shift: { localStart: `${day}T13:00:00`, localEnd: `${day}T23:59:00`, place: 'Moved', timeZone: 'Europe/London', source: 'typed' } } })).ok()).toBeTruthy();
  await card.getByLabel('Starts', { exact: true }).fill('12:00'); await card.getByRole('button', { name: 'Save shift', exact: true }).click();
  await expect(card).toContainText('changed'); await expect(first).toContainText('13:00 – 23:59'); await expect(card.getByLabel('Starts', { exact: true })).toHaveValue('12:00');
  await card.getByRole('button', { name: 'Save shift', exact: true }).click(); await expect(first).toContainText('12:00 – 23:59');

  await night.getByRole('button', { name: 'Delete', exact: true }).click(); await expect(card.locator('[data-shift]')).toHaveCount(1); await expect(card).toContainText('Shift deleted.');
  await page.evaluate(() => document.getElementById('disconnect').click()); await expect(card).toHaveText('');
});

// Review E406-2: replies that arrive late never overwrite newer state in the card.
async function openShifts(page, shifts) {
  page.on('dialog', dialog => dialog.accept());
  for (const s of await (await page.request.get('/api/shifts', { headers })).json())
    await page.request.delete(`/api/shifts/${s.id}?expectedRevision=${s.revision}`, { headers });
  const made = [];
  for (const [day, from, to, place] of shifts) made.push(await (await page.request.post('/api/shifts', { headers, data: { requestId: crypto.randomUUID(),
    shift: { localStart: `${ahead(day)}T${from}:00`, localEnd: `${ahead(day)}T${to}:00`, place, timeZone: 'Europe/London', source: 'typed' } } })).json());
  await page.goto('/'); await page.getByLabel('API key', { exact: true }).fill('browser-test-only-key');
  await page.getByRole('button', { name: 'Connect', exact: true }).click();
  await page.getByRole('button', { name: 'Daily briefing', exact: true }).click();
  const card = page.locator('#shifts'); await expect(card.locator('[data-shift]')).toHaveCount(shifts.length);
  return { card, made };
}
// Holds the next matching request until release() is called; the reply is fetched from Core first, so it is the state of that moment.
async function hold(page, method, path) {
  let release, arrived; const released = new Promise(r => { release = r; }); const seen = new Promise(r => { arrived = r; });
  let used = false;
  await page.route(url => new URL(url).pathname.startsWith(path), async route => {
    if (used || route.request().method() !== method) return route.fallback();
    used = true; const response = await route.fetch(); arrived(); await released; await route.fulfill({ response });
  });
  return { release: () => release(), seen };
}

test('a list read that started before a delete does not bring the shift back', async ({ page }) => {
  const { card } = await openShifts(page, [[20, '09:00', '17:00', 'Late read']]);
  const read = await hold(page, 'GET', '/api/shifts');
  await page.getByRole('button', { name: 'Daily briefing', exact: true }).click(); await read.seen;   // a reload is in flight
  await card.locator('[data-shift]').getByRole('button', { name: 'Delete', exact: true }).click();
  await expect(card).toContainText('Shift deleted.'); await expect(card.locator('[data-shift]')).toHaveCount(0);
  read.release(); await page.waitForTimeout(300);
  await expect(card.locator('[data-shift]')).toHaveCount(0); await expect(card).not.toContainText('Late read');
});

test('a late save reply keeps the newer draft the owner moved on to', async ({ page }) => {
  const { card } = await openShifts(page, [[20, '09:00', '17:00', 'First'], [21, '10:00', '18:00', 'Second']]);
  const rows = card.locator('[data-shift]');
  await rows.nth(0).getByRole('button', { name: 'Edit', exact: true }).click();
  await card.getByLabel('Starts', { exact: true }).fill('08:00');
  const put = await hold(page, 'PUT', '/api/shifts/');
  await card.getByRole('button', { name: 'Save shift', exact: true }).click(); await put.seen;
  await rows.nth(1).getByRole('button', { name: 'Edit', exact: true }).click();
  await card.getByLabel('Place (optional)').fill('Typed while waiting');
  put.release();
  await expect(rows.nth(0)).toContainText('08:00 – 17:00');
  await expect(card.getByLabel('Place (optional)')).toHaveValue('Typed while waiting');
  await expect(card.getByLabel('Starts', { exact: true })).toHaveValue('10:00');
  await expect(card.locator('h3')).toContainText('Edit the');
  await expect(card).not.toContainText('shift saved.');
});

test('a reload after an old conflict says nothing once the card was cleared', async ({ page }) => {
  const { card, made } = await openShifts(page, [[20, '09:00', '17:00', 'Before']]);
  await card.locator('[data-shift]').getByRole('button', { name: 'Edit', exact: true }).click();
  const s = made[0]; expect((await page.request.put(`/api/shifts/${s.id}`, { headers, data: { expectedRevision: s.revision,
    shift: { localStart: `${ahead(20)}T07:00:00`, localEnd: `${ahead(20)}T17:00:00`, place: 'Elsewhere', timeZone: 'Europe/London', source: 'typed' } } })).ok()).toBeTruthy();
  const reload = await hold(page, 'GET', '/api/shifts');
  await card.getByRole('button', { name: 'Save shift', exact: true }).click(); await reload.seen;   // the 409 is in, its reload waits
  await page.evaluate(() => document.getElementById('disconnect').click()); await expect(card).toHaveText('');
  await page.getByLabel('API key', { exact: true }).fill('browser-test-only-key');
  await page.getByRole('button', { name: 'Connect', exact: true }).click();
  await page.getByRole('button', { name: 'Daily briefing', exact: true }).click();
  await expect(card.locator('[data-shift]')).toHaveCount(1); await expect(card.locator('[data-shift]')).toContainText('07:00 – 17:00');
  reload.release(); await page.waitForTimeout(300);
  await expect(card.locator('[role=status]')).toHaveText(''); await expect(card.locator('[data-shift]')).toHaveCount(1);
});
