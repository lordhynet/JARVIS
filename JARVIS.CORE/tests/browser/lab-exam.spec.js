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
