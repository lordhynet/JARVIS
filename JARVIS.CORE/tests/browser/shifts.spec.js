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
