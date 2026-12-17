const { test, expect } = require('@playwright/test');

test('speech delivery shows measured pace, honest pause labels and a session trend', async ({ page }) => {
  await page.route('**/api/coaching/delivery', route => route.fulfill({ json: [{ sessionId: '12345678-1111-4111-8111-111111111111', turns: 1, words: 11, timedTurns: 1, wordsPerMinute: 22,
    fillers: 1, firstPersonSingular: 2, firstPersonPlural: 1, pauseRatio: 0.2, openingScore: 2,
    trend: [{ at: '2026-11-18T12:00:00Z', words: 11, wordsPerMinute: 22, fillers: 1, openingScore: 2 }] }] }));
  await page.goto('/'); await page.getByLabel('API key', { exact: true }).fill('browser-test-only-key');
  await page.getByRole('button', { name: 'Connect', exact: true }).click(); await page.getByRole('button', { name: 'Coaching', exact: true }).click();
  const panel = page.locator('[data-panel=coaching]'); await expect(panel.getByRole('heading', { name: 'Speech delivery', exact: true })).toBeVisible();
  await panel.getByText('Session 12345678 · 1 turns · 11 words', { exact: true }).click();
  await expect(panel).toContainText('22 words/min'); await expect(panel).toContainText('20% (quiet-audio heuristic)');
  await expect(panel).toContainText('I: 2 · We: 1'); await expect(panel).toContainText('not time between speakers');
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBeTruthy();
});

test('speech delivery shows the practice-guide labels only where Core set them (ADR 0071)', async ({ page }) => {
  await page.route('**/api/coaching/pace-guides', route => route.fulfill({ json: { version: 'pace-targets-v1', guides: [
    { context: 'recruiter', minimumWordsPerMinute: 140, maximumWordsPerMinute: 170, minimumQuietShare: 0.1, maximumQuietShare: 0.25, note: 'Concise.' }] } }));
  await page.route('**/api/coaching/delivery', route => route.fulfill({ json: [{ sessionId: '12345678-1111-4111-8111-111111111111', turns: 2, words: 160, timedTurns: 2, wordsPerMinute: 160,
    fillers: 0, firstPersonSingular: 2, firstPersonPlural: 0, pauseRatio: 0.2, openingScore: 2,
    paceContext: 'recruiter', paceLabel: 'within the guide', quietLabel: 'pauses within the guide', paceGuideVersion: 'pace-targets-v1',
    trend: [{ at: '2026-11-18T12:00:00Z', words: 80, wordsPerMinute: 160, fillers: 0, openingScore: 2,
      paceContext: 'recruiter', paceLabel: 'within the guide', quietLabel: null, paceGuideVersion: 'pace-targets-v1' },
      { at: '2026-11-18T12:01:00Z', words: 80, wordsPerMinute: 160, fillers: 0, openingScore: 1 }] }] }));
  await page.goto('/'); await page.getByLabel('API key', { exact: true }).fill('browser-test-only-key');
  await page.getByRole('button', { name: 'Connect', exact: true }).click(); await page.getByRole('button', { name: 'Coaching', exact: true }).click();
  const panel = page.locator('[data-panel=coaching]');
  await panel.getByText('Session 12345678 · 2 turns · 160 words', { exact: true }).click();
  await expect(panel).toContainText('recruiter guide 140–170 words/min: within the guide, pauses within the guide (pace-targets-v1, guidance only)');
  const items = panel.locator('details ol li');
  await expect(items.nth(0)).toContainText('recruiter guide 140–170 words/min: within the guide (pace-targets-v1');
  await expect(items.nth(1)).not.toContainText('guide');
});

test('speech delivery shows the slower-repeat sentence only on the repeat (ADR 0085)', async ({ page }) => {
  const summary = "150 words a minute in 'Point first', then 120 in the repeat: 20% slower.";
  await page.route('**/api/coaching/delivery', route => route.fulfill({ json: [{ sessionId: '12345678-1111-4111-8111-111111111111', turns: 2, words: 200, timedTurns: 2, wordsPerMinute: 133.3,
    fillers: 0, firstPersonSingular: 2, firstPersonPlural: 0, pauseRatio: null, openingScore: 1,
    trend: [{ at: '2026-12-17T12:00:00Z', words: 100, wordsPerMinute: 150, fillers: 0, openingScore: 1, repeat: null },
      { at: '2026-12-17T12:01:00Z', words: 100, wordsPerMinute: 120, fillers: 0, openingScore: 1, repeat: { label: 'about 20% slower', summary } }] }] }));
  await page.goto('/'); await page.getByLabel('API key', { exact: true }).fill('browser-test-only-key');
  await page.getByRole('button', { name: 'Connect', exact: true }).click(); await page.getByRole('button', { name: 'Coaching', exact: true }).click();
  const panel = page.locator('[data-panel=coaching]');
  await panel.getByText('Session 12345678 · 2 turns · 200 words', { exact: true }).click();
  const items = panel.locator('details ol li');
  await expect(items.nth(0)).not.toContainText('Slower repeat'); await expect(items.nth(1)).toContainText('Slower repeat: ' + summary);
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBeTruthy();
});
