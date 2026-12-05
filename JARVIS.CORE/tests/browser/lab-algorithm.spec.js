const { test, expect } = require('@playwright/test');

// ADR 0055 §5 browser slice: the algorithm step player. Core traces its own implementation; the player steps forward and back, plays
// to the end, resets, and shows the running counts and the result. A graph walk takes nodes and edges. Input that isn't whole numbers
// is refused on the page without calling Core. Nothing is written.
test('the owner steps through a sort and a graph walk', async ({ page }) => {
  const headers = { 'X-Jarvis-Key': 'browser-test-only-key' };
  const bodies = [];
  page.on('request', request => {
    if (request.method() === 'POST' && request.url().endsWith('/api/lab/v1/labs/algorithm')) bodies.push(request.postDataJSON());
  });

  await page.goto('/'); await page.getByLabel('API key', { exact: true }).fill(headers['X-Jarvis-Key']);
  await page.getByRole('button', { name: 'Connect', exact: true }).click();
  await page.getByRole('button', { name: 'Lab calculators', exact: true }).click();
  const panel = page.locator('[data-panel=labs]');
  const player = panel.locator('[data-algorithm-player]');

  // Insertion sort of [3, 1, 2]: the result and counts, then step, back, play to the end and reset.
  await panel.getByLabel('Algorithm', { exact: true }).selectOption('insertion-sort');
  await panel.getByRole('button', { name: 'Trace', exact: true }).click();
  await expect(player.getByText('Result [1, 2, 3] · 3 comparisons · 2 swaps · algorithms-v1')).toBeVisible();
  const first = await player.locator('[data-step] strong').textContent();
  const total = Number(/of (\d+)/.exec(first)[1]);
  expect(first.startsWith(`Step 1 of ${total}:`)).toBe(true);
  await expect(player.getByRole('button', { name: 'Back', exact: true })).toBeDisabled();
  await player.getByRole('button', { name: 'Step', exact: true }).click();
  await expect(player.locator('[data-step="1"]')).toBeVisible();
  await player.getByRole('button', { name: 'Back', exact: true }).click();
  await expect(player.locator('[data-step="0"]')).toBeVisible();
  await player.getByRole('button', { name: 'Play', exact: true }).click();
  await expect(player.locator(`[data-step="${total - 1}"]`)).toBeVisible({ timeout: 600 * total + 5000 });
  await expect(player.getByRole('button', { name: 'Step', exact: true })).toBeDisabled();
  await expect(player.getByRole('button', { name: 'Play', exact: true })).toBeVisible();     // stopped at the end
  await player.getByRole('button', { name: 'Reset', exact: true }).click();
  await expect(player.locator('[data-step="0"]')).toBeVisible();

  // A breadth-first walk over a path 0-1-2-3 visits the nodes in order.
  await panel.getByLabel('Algorithm', { exact: true }).selectOption('bfs');
  await expect(panel.getByLabel('Values', { exact: true })).toBeHidden();
  await panel.getByRole('button', { name: 'Trace', exact: true }).click();
  await expect(player.getByText(/^Result \[0, 1, 2, 3\]/)).toBeVisible();
  expect(bodies.at(-1)).toEqual({ algorithm: 'bfs', nodes: 4, start: 0, edges: [{ from: 0, to: 1 }, { from: 1, to: 2 }, { from: 2, to: 3 }] });

  // Letters are refused on the page, without a request.
  await panel.getByLabel('Algorithm', { exact: true }).selectOption('merge-sort');
  await panel.getByLabel('Values', { exact: true }).fill('3, x, 1');
  const before = bodies.length;
  await panel.getByRole('button', { name: 'Trace', exact: true }).click();
  await expect(page.getByText('Values: use whole numbers separated by commas.')).toBeVisible();
  await expect(player.locator('[data-step]')).toHaveCount(0);
  expect(bodies.length).toBe(before);
});

// E227-1 carried here: the shell's erase wipe blanks every panel field after the page's own clear; reopening the page restores the
// algorithm defaults, so a trace runs on [3, 1, 2] rather than refusing blank input.
test('the algorithm defaults come back after the erase wipe', async ({ page }) => {
  await page.goto('/'); await page.getByLabel('API key', { exact: true }).fill('browser-test-only-key');
  await page.getByRole('button', { name: 'Connect', exact: true }).click();
  const tab = page.getByRole('button', { name: 'Lab calculators', exact: true }); await tab.click();
  const panel = page.locator('[data-panel=labs]');
  await page.evaluate(() => { for (const field of document.querySelectorAll('[data-panel] input,[data-panel] textarea')) { if (field.type === 'checkbox' || field.type === 'radio') field.checked = false; else field.value = ''; } });
  await page.getByRole('button', { name: 'Conversations', exact: true }).click(); await tab.click();
  await expect(panel.getByLabel('Values', { exact: true })).toHaveValue('3, 1, 2');
  await panel.getByLabel('Algorithm', { exact: true }).selectOption('insertion-sort');
  await panel.getByRole('button', { name: 'Trace', exact: true }).click();
  await expect(panel.locator('[data-algorithm-player]').getByText('Result [1, 2, 3] · 3 comparisons · 2 swaps · algorithms-v1')).toBeVisible();
});

// E228-1: while a new trace's answer is held, no Pause stays on screen (stopping redraws the player); the controls shown only do what
// they say; and the new trace arrives paused at its first step and doesn't advance on its own.
test('a held new trace never leaves a playing player behind', async ({ page }) => {
  let hold = false, release, held = false;
  const gate = new Promise(resolve => { release = resolve; });
  await page.route(url => url.pathname === '/api/lab/v1/labs/algorithm', async route => {
    if (hold) { hold = false; const response = await route.fetch(); held = true; await gate; return route.fulfill({ response }); }
    return route.continue();
  });
  await page.goto('/'); await page.getByLabel('API key', { exact: true }).fill('browser-test-only-key');
  await page.getByRole('button', { name: 'Connect', exact: true }).click();
  await page.getByRole('button', { name: 'Lab calculators', exact: true }).click();
  const panel = page.locator('[data-panel=labs]'); const player = panel.locator('[data-algorithm-player]');
  await panel.getByLabel('Algorithm', { exact: true }).selectOption('insertion-sort');
  await panel.getByRole('button', { name: 'Trace', exact: true }).click();
  await player.getByRole('button', { name: 'Play', exact: true }).click();
  await expect(player.getByRole('button', { name: 'Pause', exact: true })).toBeVisible();

  hold = true;
  await panel.getByLabel('Algorithm', { exact: true }).selectOption('merge-sort');
  await panel.getByLabel('Values', { exact: true }).fill('5, 4, 3, 2, 1');
  await panel.getByRole('button', { name: 'Trace', exact: true }).click();
  await expect.poll(() => held).toBe(true);
  await expect(player.getByRole('button', { name: 'Pause', exact: true })).toHaveCount(0);           // nothing left to resume by mistake
  const shown = await player.locator('[data-step]').getAttribute('data-step');
  await page.waitForTimeout(1300);
  await expect(player.locator('[data-step]')).toHaveAttribute('data-step', shown);                    // and the old trace isn't playing

  release();
  await expect(player.getByText(/^merge-sort on \[5, 4, 3, 2, 1\]/)).toBeVisible();
  await expect(player.locator('[data-step="0"]')).toBeVisible();
  await page.waitForTimeout(1300);
  await expect(player.locator('[data-step="0"]')).toBeVisible();                                     // the new trace starts paused
  await expect(player.getByRole('button', { name: 'Play', exact: true })).toBeVisible();
});
