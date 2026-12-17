const { test, expect } = require('@playwright/test');

// ADR 0055 browser slice: a lab exercise taken as an exam. The catalogue lists tasks without solutions; starting the insertion sort hides
// its worked solution; a typed prediction is graded by Core (3 of 3) and only then is the solution shown. A capacity exam revealed first
// shows the solution and grades the later answer as assisted. Both exams end, so the desktop and mobile runs don't block each other.
test('the owner takes lab exercises as exams', async ({ page }) => {
  const attempts = [];
  page.on('request', request => {
    if (request.method() === 'POST' && request.url().endsWith('/api/training/attempts')) attempts.push(request.postDataJSON());
  });
  page.on('dialog', dialog => dialog.accept());

  await page.goto('/'); await page.getByLabel('API key', { exact: true }).fill('browser-test-only-key');
  await page.getByRole('button', { name: 'Connect', exact: true }).click();
  await page.getByRole('button', { name: 'Lab calculators', exact: true }).click();
  const panel = page.locator('[data-panel=labs]');
  await panel.getByRole('button', { name: 'Load exercises', exact: true }).click();
  const sortRow = panel.locator('[data-exercise="insertion-sort-three"]');
  await expect(sortRow).toContainText('Sort [3, 1, 2] with insertion sort.');
  await expect(panel.locator('[data-lab-catalogue]')).not.toContainText('Worked solution');

  // The sort: hidden, predicted, graded, then shown.
  await sortRow.getByRole('button', { name: 'Start exam', exact: true }).click();
  const examView = panel.locator('[data-lab-exam]');
  await expect(examView).toContainText('The worked solution is hidden until you answer, reveal or skip.');
  await expect(examView.locator('[data-lab-solution]')).toHaveCount(0);
  await examView.getByLabel('Result', { exact: true }).fill('1, 2, 3');
  await examView.getByLabel('Comparisons', { exact: true }).fill('3');
  await examView.getByLabel('Swaps', { exact: true }).fill('2');
  await examView.getByRole('button', { name: 'Submit prediction', exact: true }).click();
  await expect(examView.getByText('3 of 3 criteria met', { exact: true })).toBeVisible();
  await expect(examView.locator('[data-lab-solution]')).toHaveText('Worked solution: Result: [1, 2, 3]; Comparisons: 3; Swaps: 2');
  expect(attempts.at(-1).prediction).toEqual({ result: [1, 2, 3], comparisons: 3, swaps: 2 });
  expect(attempts.at(-1).text).toBeNull();

  // Capacity: reveal first (assisted), then answer only the worker count.
  await panel.locator('[data-exercise="capacity-orders"]').getByRole('button', { name: 'Start exam', exact: true }).click();
  await expect(examView).toContainText('Exam: Size an order service');
  await examView.getByRole('button', { name: 'Reveal (marks this attempt assisted)', exact: true }).click();
  await expect(examView.locator('[data-lab-solution]')).toContainText('Workers (workers): 8');
  await examView.getByLabel('Workers (workers)', { exact: true }).fill('8');
  await examView.getByRole('button', { name: 'Submit prediction', exact: true }).click();
  await expect(examView.getByText('1 of 3 criteria met (assisted)', { exact: true })).toBeVisible();
  expect(attempts.at(-1).prediction).toEqual({ figures: { 'Workers (workers)': 8 } });

  // A malformed result is refused on the page, without a request.
  await panel.locator('[data-exercise="insertion-sort-three"]').getByRole('button', { name: 'Start exam', exact: true }).click();
  await examView.getByLabel('Result', { exact: true }).fill('1, x');
  const before = attempts.length;
  await examView.getByRole('button', { name: 'Submit prediction', exact: true }).click();
  await expect(page.getByText('Result: use whole numbers separated by commas.')).toBeVisible();
  expect(attempts.length).toBe(before);
  await examView.getByRole('button', { name: 'Skip', exact: true }).click();                       // end it, so the next run can start
  await expect(examView.getByText('Skipped.', { exact: true })).toBeVisible();
  expect(attempts.at(-1).skipped).toBe(true);
});

// LEXAM-1, LEXAM-2: a Start exam still in flight when the owner disconnects sends nothing more; Reveal is offered only while the solution is
// hidden; when the read after an answer fails, the retry replays the same request id and then shows the result; and once the exam has
// ended the catalogue no longer says it is open. Desktop and mobile use different exercises so the runs never share an open exam.
test('exam actions respect disconnects, reveal once and retry by replay', async ({ page }, info) => {
  const key = info.project.name === 'mobile' ? 'binary-search-nine' : 'capacity-events';
  const attempts = [], drills = []; let holdSession = true, sessionHeld = false, releaseSession, failRead = false;
  const gate = new Promise(r => { releaseSession = r; });
  page.on('request', r => {
    if (r.method() === 'POST' && r.url().endsWith('/api/training/attempts')) attempts.push(r.postDataJSON());
    if (r.method() === 'POST' && r.url().endsWith('/api/training/drills')) drills.push(r.url());
  });
  page.on('dialog', dialog => dialog.accept());
  await page.route(url => url.pathname === '/api/sessions', async route => {
    if (holdSession && route.request().method() === 'POST') { holdSession = false; const response = await route.fetch(); sessionHeld = true; await gate; return route.fulfill({ response }); }
    return route.continue();
  });
  await page.route(url => /^\/api\/training\/drills\/[0-9a-f-]{36}$/.test(url.pathname), route => {
    if (failRead && route.request().method() === 'GET') { failRead = false; return route.fulfill({ status: 503, json: { error: 'Try again.' } }); }
    return route.continue();
  });

  const connect = async () => { await page.getByLabel('API key', { exact: true }).fill('browser-test-only-key'); await page.getByRole('button', { name: 'Connect', exact: true }).click(); };
  await page.goto('/'); await connect();
  await page.getByRole('button', { name: 'Lab calculators', exact: true }).click();
  const panel = page.locator('[data-panel=labs]'); const examView = panel.locator('[data-lab-exam]');
  const row = panel.locator(`[data-exercise="${key}"]`);
  await panel.getByRole('button', { name: 'Load exercises', exact: true }).click();

  // Disconnect while the exam's session is being created: no drill is opened afterwards.
  await row.getByRole('button', { name: 'Start exam', exact: true }).click();
  await expect.poll(() => sessionHeld).toBe(true);
  await page.evaluate(() => document.getElementById('disconnect').click());
  releaseSession(); await page.waitForTimeout(800);
  expect(drills).toEqual([]);

  // Reconnect and start it: Reveal shows the solution and is then gone.
  await connect(); await page.getByRole('button', { name: 'Lab calculators', exact: true }).click();
  await panel.getByRole('button', { name: 'Load exercises', exact: true }).click();
  await row.getByRole('button', { name: 'Start exam', exact: true }).click();
  await expect(row).toContainText('This exercise is an open exam.');
  await examView.getByRole('button', { name: 'Reveal (marks this attempt assisted)', exact: true }).click();
  await expect(examView.locator('[data-lab-solution]')).toHaveCount(1);
  await expect(examView.getByRole('button', { name: 'Reveal (marks this attempt assisted)', exact: true })).toHaveCount(0);

  // Skip, with the read after it failing once: the retry sends the same request id, then the result shows and the exam is no longer open.
  failRead = true;
  await examView.getByRole('button', { name: 'Skip', exact: true }).click();
  await expect(page.getByText('Try again.')).toBeVisible();
  await examView.getByRole('button', { name: 'Skip', exact: true }).click();
  await expect(examView.getByText('Skipped.', { exact: true })).toBeVisible();
  expect(attempts.length).toBe(2); expect(attempts[1].requestId).toBe(attempts[0].requestId);
  await expect(row).not.toContainText('This exercise is an open exam.');
});

// ADR 0087: the criteria still to put right, as Core lists them. Routed answers, so no real attempt is made.
test('lab exercises list what is still to put right, and survive a Core without that list', async ({ page }) => {
  const id = '0f4a3c52-6f0e-4c55-9b8e-1a7d2c0b5503'; let mistakes = { status: 200, json: [{ exerciseId: id, exerciseVersion: 1, key: 'insertion-sort-three', title: 'Insertion sort by hand',
    open: [{ criterion: 'Swaps', timesMissed: 2, lastMissedAt: '2026-12-16T12:00:00Z', lastMissedAttemptId: id }, { criterion: 'Result', timesMissed: 1, lastMissedAt: '2026-12-15T12:00:00Z', lastMissedAttemptId: id }] }] };
  const started = [];
  await page.route('**/api/lab/v1/labs/mistakes', route => route.fulfill(mistakes));
  await page.route('**/api/training/drills', route => { started.push(route.request().postDataJSON()); return route.fulfill({ status: 409, json: { title: 'Stopped by the test.' } }); });
  await page.goto('/'); await page.getByLabel('API key', { exact: true }).fill('browser-test-only-key');
  await page.getByRole('button', { name: 'Connect', exact: true }).click();
  await page.getByRole('button', { name: 'Lab calculators', exact: true }).click();
  const panel = page.locator('[data-panel=labs]'); const load = panel.getByRole('button', { name: 'Load exercises', exact: true });
  await load.click();
  const row = panel.locator('[data-mistake="insertion-sort-three"]');
  await expect(row).toContainText('Swaps: missed 2 times, last on 16/12/2026'); await expect(row).toContainText('Result: missed once, last on 15/12/2026');
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBeTruthy();
  await row.getByRole('button', { name: 'Try again', exact: true }).click();
  await expect.poll(() => started.length).toBe(1); expect(started[0]).toMatchObject({ questionId: id, exam: true });

  mistakes = { status: 200, json: [] }; await load.click(); await expect(row).toHaveCount(0);
  await expect(panel.getByRole('heading', { name: 'To put right', exact: true })).toHaveCount(0);
  mistakes = { status: 404, json: { title: 'Not found' } }; await load.click();
  await expect(panel.locator('[data-exercise="insertion-sort-three"]')).toBeVisible(); await expect(row).toHaveCount(0);
});

async function openLabs(page) {
  await page.goto('/'); await page.getByLabel('API key', { exact: true }).fill('browser-test-only-key');
  await page.getByRole('button', { name: 'Connect', exact: true }).click();
  await page.getByRole('button', { name: 'Lab calculators', exact: true }).click();
  return page.locator('[data-panel=labs]');
}
const missed = title => [{ exerciseId: '0f4a3c52-6f0e-4c55-9b8e-1a7d2c0b5503', exerciseVersion: 1, key: 'insertion-sort-three', title,
  open: [{ criterion: 'Swaps', timesMissed: 1, lastMissedAt: '2026-12-16T12:00:00Z', lastMissedAttemptId: '0f4a3c52-6f0e-4c55-9b8e-1a7d2c0b5503' }] }];
function deferred() { let resolve; const promise = new Promise(r => { resolve = r; }); return { promise, resolve }; }

// E379-1: a failed read of the mistakes says so and offers another try; it never looks like "nothing to put right".
test('a failed read of what is still to put right is not shown as an empty list', async ({ page }) => {
  let answer = r => r.fulfill({ json: missed('Insertion sort by hand') });
  await page.route('**/api/lab/v1/labs/mistakes', route => answer(route));
  const panel = await openLabs(page); const load = panel.getByRole('button', { name: 'Load exercises', exact: true });
  const row = panel.locator('[data-mistake]'), unavailable = panel.getByText("This list couldn't be loaded", { exact: false });
  const exercise = panel.locator('[data-exercise="insertion-sort-three"]');
  await load.click(); await expect(row).toHaveCount(1); await expect(unavailable).toHaveCount(0);
  for (const fail of [r => r.fulfill({ status: 503, json: { title: 'Unavailable' } }), r => r.fulfill({ status: 500, body: 'not json' }), r => r.abort()]) {
    answer = fail; await load.click();
    await expect(unavailable).toBeVisible(); await expect(row).toHaveCount(0);
    await expect(exercise.getByRole('button', { name: 'Start exam', exact: true })).toBeEnabled();
    answer = r => r.fulfill({ json: missed('Insertion sort by hand') });
    await panel.getByRole('button', { name: 'Load this list again', exact: true }).click();
    await expect(row).toHaveCount(1); await expect(unavailable).toHaveCount(0);
  }
  // Nothing missed, and a Core without the route: no list and no warning.
  for (const none of [r => r.fulfill({ json: [] }), r => r.fulfill({ status: 404, json: { title: 'Not found' } })]) {
    answer = r => r.fulfill({ json: missed('Insertion sort by hand') }); await load.click(); await expect(row).toHaveCount(1);
    answer = none; await load.click(); await expect(row).toHaveCount(0);
    await expect(unavailable).toHaveCount(0); await expect(exercise).toBeVisible();
  }
  // Disconnecting clears the warning as it clears the list.
  answer = r => r.fulfill({ status: 503, json: { title: 'Unavailable' } }); await load.click(); await expect(unavailable).toBeVisible();
  await page.evaluate(() => document.getElementById('disconnect').click()); await expect(unavailable).toHaveCount(0);
});

// E379-2: only the newest load shows its result or its failure.
test('an older load of the exercises cannot report its failure over a newer one', async ({ page }) => {
  const reads = []; let titles = 0;
  await page.route('**/api/lab/v1/labs/mistakes', route => route.fulfill({ json: missed(`Load ${++titles}`) }));
  await page.route('**/api/lab/v1/labs/exercises', async route => { const gate = deferred(); reads.push(gate); const fail = await gate.promise;
    return fail ? route.fulfill({ status: 503, json: { error: fail } }) : route.continue(); });
  const panel = await openLabs(page); const load = panel.getByRole('button', { name: 'Load exercises', exact: true });
  const exercise = panel.locator('[data-exercise="insertion-sort-three"]');
  const startTwo = async () => { const from = reads.length; await page.evaluate(() => {
    const button = [...document.querySelectorAll('[data-panel=labs] button')].find(b => b.textContent === 'Load exercises');
    button.disabled = false; button.click(); button.disabled = false; button.click(); });
    await expect.poll(() => reads.length).toBe(from + 2); return reads.slice(from); };
  const settled = path => page.waitForResponse(r => r.url().endsWith(path) && r.status() === 503);

  // The older one fails after the newer one is shown: the newer view stays and no error appears.
  let [older, newer] = await startTwo(); newer.resolve(null); await expect(exercise).toBeVisible();
  let failed = settled('/labs/exercises'); older.resolve('Older load failed.'); await failed; await page.waitForTimeout(200);
  await expect(page.getByText('Older load failed.')).toHaveCount(0); await expect(exercise).toBeVisible(); await expect(panel.locator('[data-mistake]')).toHaveCount(1);

  // The older one fails first: still silent, and the newer one decides. Here it fails too, and that is reported.
  [older, newer] = await startTwo(); failed = settled('/labs/exercises'); older.resolve('Older load failed.'); await failed; await page.waitForTimeout(200);
  await expect(page.getByText('Older load failed.')).toHaveCount(0);
  newer.resolve('Newest load failed.'); await expect(page.getByText('Newest load failed.')).toBeVisible();

  // A load still running when the owner disconnects reports nothing.
  const from = reads.length; await load.click(); await expect.poll(() => reads.length).toBe(from + 1);
  await page.evaluate(() => document.getElementById('disconnect').click());
  failed = settled('/labs/exercises'); reads.at(-1).resolve('Late failure.'); await failed; await page.waitForTimeout(200);
  await expect(page.getByText('Late failure.')).toHaveCount(0); await expect(exercise).toHaveCount(0);
});
