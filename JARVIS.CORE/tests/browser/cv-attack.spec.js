const { test, expect } = require('@playwright/test');
const { randomUUID } = require('crypto');

// ADR 0057 §1 browser slice: CV Attack in Coaching. Core's plan puts this story's two unmarked claims first (the title sorts first); the owner
// steps through a claim's challenges, sends it to the existing cv-defence exercise with story and claim chosen, marks it needs work (moving to
// the next claim) and marks the next one defended. Each mark carries the story version and mark revision shown.
test('the owner works through a CV Attack', async ({ page }) => {
  const headers = { 'X-Jarvis-Key': 'browser-test-only-key' };
  const tag = randomUUID().slice(0, 8);
  const claims = [`Moved order events to Kafka ${tag}`, `Owned the payments ledger ${tag}`];
  const created = await page.request.post('/api/stories', { headers, data: { requestId: randomUUID(), content: { title: '!CV Attack ' + tag, companyProject: 'Fixture', serviceFeature: 'Payments', cvClaims: claims } } });
  expect(created.ok()).toBeTruthy(); const story = await created.json();
  const marks = [];
  page.on('request', request => { if (request.method() === 'POST' && /\/claims\/[0-9a-f]{64}\/status$/.test(request.url())) marks.push(request.postDataJSON()); });

  await page.goto('/'); await page.getByLabel('API key', { exact: true }).fill(headers['X-Jarvis-Key']);
  await page.getByRole('button', { name: 'Connect', exact: true }).click();
  await page.getByRole('button', { name: 'Coaching', exact: true }).click();
  const panel = page.locator('[data-panel=coaching]'); const attack = panel.locator('[data-cv-attack]');
  await panel.getByRole('button', { name: 'Start CV Attack', exact: true }).click();
  const heading = attack.locator('h4');
  await expect(heading).toContainText('Claim 1 of ');
  const first = (await heading.textContent()).includes(claims[0]) ? claims[0] : claims[1];     // within the story, order is by claim hash
  const second = first === claims[0] ? claims[1] : claims[0];
  await expect(heading).toContainText(first);
  await expect(attack.locator('[data-attack-mark]')).toContainText('Not marked yet');

  // The ladder: scope first, then the next rung; Previous is disabled at the start.
  await expect(attack.locator('[data-challenge]')).toHaveAttribute('data-challenge', 'scope');
  await expect(attack.getByRole('button', { name: 'Previous challenge', exact: true })).toBeDisabled();
  await attack.getByRole('button', { name: 'Next challenge', exact: true }).click();
  await expect(attack.locator('[data-challenge]')).toHaveAttribute('data-challenge', 'decision');

  // Answer in coaching: the cv-defence exercise with this story and claim chosen.
  await attack.getByRole('button', { name: 'Answer in coaching', exact: true }).click();
  await expect(panel.getByLabel('Exercise', { exact: true })).toHaveValue('cv-defence');
  await expect(panel.getByLabel('Source story', { exact: true })).toHaveValue(story.id);
  await expect(panel.getByLabel('Saved CV claim', { exact: true })).toHaveValue(String(claims.indexOf(first)));

  // Mark it needs work: the next claim comes up; mark that one defended.
  await attack.getByRole('button', { name: 'Mark needs work', exact: true }).click();
  await expect(heading).toContainText('Claim 2 of ');
  await expect(heading).toContainText(second);
  await attack.getByRole('button', { name: 'Mark defended', exact: true }).click();
  await expect.poll(() => marks.length).toBe(2);
  expect(marks.map(m => [m.mark, m.expectedStoryVersion, m.expectedMarkRevision])).toEqual([['needs-work', story.version, 0], ['defended', story.version, 0]]);
  const views = await (await page.request.get(`/api/stories/${story.id}/claims`, { headers })).json();
  expect(Object.fromEntries(views.map(v => [v.text, v.mark]))).toEqual({ [first]: 'needs-work', [second]: 'defended' });
});

// CVAB-1: a mark answered after the owner has stepped to the next claim updates the claim it was sent for, and leaves the claim on screen
// (and the plan's other claims) untouched.
test('a late mark updates its own claim, not the one on screen', async ({ page }) => {
  const headers = { 'X-Jarvis-Key': 'browser-test-only-key' };
  const tag = randomUUID().slice(0, 8);
  const claims = [`Cut cloud spend by a third ${tag}`, `Led the on-call rota redesign ${tag}`];
  const made = await page.request.post('/api/stories', { headers, data: { requestId: randomUUID(), content: { title: '~Late mark ' + tag, companyProject: 'Fixture', serviceFeature: 'Platform', cvClaims: claims } } });
  expect(made.ok()).toBeTruthy(); const story = await made.json();
  // Only this story's claims, so other tests' stories never share the plan (the title sorts last for the same reason).
  await page.route(url => url.pathname === '/api/stories/cv-attack', async route => {
    const response = await route.fetch(); const plan = await response.json();
    return route.fulfill({ response, json: { ...plan, claims: plan.claims.filter(c => c.storyId === story.id) } });
  });
  let hold = true, held = false, release; const gate = new Promise(r => { release = r; });
  await page.route(url => /\/claims\/[0-9a-f]{64}\/status$/.test(url.pathname), async route => {
    if (hold) { hold = false; const response = await route.fetch(); held = true; await gate; return route.fulfill({ response }); }
    return route.continue();
  });

  await page.goto('/'); await page.getByLabel('API key', { exact: true }).fill(headers['X-Jarvis-Key']);
  await page.getByRole('button', { name: 'Connect', exact: true }).click();
  await page.getByRole('button', { name: 'Coaching', exact: true }).click();
  const panel = page.locator('[data-panel=coaching]'); const attack = panel.locator('[data-cv-attack]');
  await panel.getByRole('button', { name: 'Start CV Attack', exact: true }).click();
  const heading = attack.locator('h4');
  await expect(heading).toContainText('Claim 1 of ');
  const first = (await heading.textContent()).includes(claims[0]) ? claims[0] : claims[1];
  const second = first === claims[0] ? claims[1] : claims[0];
  await expect(heading).toContainText(first);

  await attack.getByRole('button', { name: 'Mark defended', exact: true }).click();         // held at Core's answer
  await expect.poll(() => held).toBe(true);
  await attack.getByRole('button', { name: 'Next claim', exact: true }).click();
  await expect(heading).toContainText(`Claim 2 of `); await expect(heading).toContainText(second);
  release(); await page.waitForTimeout(500);
  await expect(heading).toContainText('Claim 2 of '); await expect(heading).toContainText(second);
  await expect(attack.locator('[data-attack-mark]')).toContainText('Not marked yet');
  await attack.getByRole('button', { name: 'Previous claim', exact: true }).click();
  await expect(heading).toContainText(first);
  await expect(attack.locator('[data-attack-mark]')).toContainText('Defended');
});
