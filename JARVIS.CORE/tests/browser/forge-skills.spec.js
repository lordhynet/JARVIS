const { test, expect } = require('@playwright/test');

// ADR 0064 slice 3: the skill map is read only on request, shows honest nulls and provenance, and stale replies are discarded.
async function setup(page, mode) {
  await page.goto('/');
  await page.evaluate(async mode => {
    const { initForgeToday } = await import('/forge.js');
    document.body.replaceChildren(); const panel = document.createElement('section'); panel.dataset.panel = 'briefing'; document.body.append(panel);
    const node = (tag, text = '', css = '') => { const e = document.createElement(tag); e.textContent = text; e.className = css; return e; };
    const button = (text, action) => { const e = node('button', text); e.addEventListener('click', action); return e; };
    const calls = [], pending = [];
    const map = { rubricVersion: 'forge-skill-scores-v1', skills: [
      { key: 'tech.async', divisionKey: 'forge.tech', evidenceType: 'training-attempts', title: '.NET async and cancellation', confidence: 'medium', accuracy: 3.25, accuracyProvenance: 'self-rated',
        independence: 0.75, retention: 0.5, meanStrongStreak: 1.5, fluency: null, readiness: 'ready' },
      { key: 'tech.payments', divisionKey: 'forge.tech', evidenceType: 'training-attempts', title: 'Payments', confidence: 'not started', accuracy: null, accuracyProvenance: null,
        independence: null, retention: null, readiness: 'ahead' },
      { key: 'tech.messaging', divisionKey: 'forge.tech', evidenceType: 'training-attempts', title: 'Messaging and retries', confidence: 'none', accuracy: null, accuracyProvenance: null,
        independence: 1, retention: null, readiness: 'ready' },
      { key: 'voice.structure', divisionKey: 'forge.voice', evidenceType: 'coaching-attempts', title: 'Point-first structure', confidence: 'low',
        accuracy: 2.75, accuracyProvenance: 'AI-assessed', independence: null, retention: null, meanStrongStreak: null, fluency: 0.6,
        fluencyTurns: 10, fluencyGuideVersion: 'pace-targets-v1', readiness: 'ready' },
      { key: 'voice.pace', divisionKey: 'forge.voice', evidenceType: 'coaching-attempts', title: 'Calm pace and pauses', confidence: 'none',
        accuracy: null, accuracyProvenance: null, independence: null, retention: null, fluency: null, fluencyTurns: 0,
        fluencyGuideVersion: null, readiness: 'ready' },
      { key: 'career.stories', divisionKey: 'forge.career', evidenceType: 'coaching-attempts', title: 'Telling real stories', confidence: 'not started',
        accuracy: null, accuracyProvenance: null, independence: null, retention: null, fluency: null, fluencyTurns: 0,
        fluencyGuideVersion: null, readiness: 'ready' } ] };
    const skill = (key, title, more = {}) => ({ key, version: 1, title, needs: [], explanations: [], exercises: [], revisit: [], labMistakes: [], startHere: [], ...more });
    const graph = {
      skills: [skill('tech.async', '.NET async and cancellation'),
        skill('tech.payments', 'Payments', { explanations: ['idempotency-key', 'outbox'], exercises: ['sort'], startHere: ['tech.messaging'],
          labMistakes: [{ key: 'sort', title: 'Insertion sort by hand', open: [{ criterion: 'Swaps' }, { criterion: 'Result' }] }] }),
        skill('tech.messaging', 'Messaging and retries', { explanations: ['outbox'] })],
      explanations: [{ id: 'idempotency-key', title: 'How an idempotency key makes a retry safe' }, { id: 'outbox', title: 'How an outbox closes the dual-write gap' }],
      exercises: [{ key: 'sort', title: 'Insertion sort by hand', practises: 'tech.payments' }] };
    const api = path => {
      calls.push(path);
      if (path === '/forge/today') return Promise.resolve({ status: 'active', day: 2, days: 261, dueReviews: 0, scheduled: false, top: [] });
      if (path === '/forge/week') return Promise.resolve({ from: '2026-12-01', to: '2026-12-07', reviews: 0, trainingAnswers: 0, coachingAnswers: 0, practiceCoverage: null, divisions: [] });
      if (path === '/forge/evening') return Promise.resolve({ tomorrow: { status: 'active', day: 3, days: 261, scheduled: false, top: [] } });
      if (path === '/forge/concepts' && mode === 'no-links') return Promise.reject(new Error('PRIVATE_SKILL_DETAIL'));
      if (path === '/forge/concepts' && mode === 'pending-links') return new Promise(resolve => pending.push({ resolve }));
      if (path === '/forge/concepts') return Promise.resolve(graph);
      if (mode === 'failure') return Promise.reject(new Error('PRIVATE_SKILL_DETAIL'));
      if (mode === 'pending') return new Promise((resolve, reject) => pending.push({ resolve, reject }));
      return Promise.resolve(map);
    };
    const view = initForgeToday({ api, node, button }); await view.load();
    window.skillFixture = { view, panel, calls, pending, map, graph };
  }, mode);
}

test('the skill map is not read until asked, then shows scores with provenance and honest nulls', async ({ page }) => {
  await setup(page, 'ok');
  expect(await page.evaluate(() => window.skillFixture.calls)).not.toContain('/forge/skills');
  await page.getByRole('button', { name: 'Show skill map' }).click();
  const text = await page.evaluate(async () => { await new Promise(r => setTimeout(r, 0)); return window.skillFixture.panel.textContent; });
  expect(text).toContain('.NET async and cancellation · accuracy 3.3 of 4 (self-rated) · independence 75% · confidence medium · retention 50%, strong streak 1.5 · fluency not measured · ready');
  expect(text).toContain('Payments · not started · retention: no cards · fluency not measured · ahead of its prerequisites');
  expect(text).toContain('Messaging and retries · accuracy: no assessed answer · independence 100% · confidence none');
  expect(text).not.toMatch(/accuracy 0|NaN|null|undefined/);
});

test('a failed skill read shows a calm message without the error detail', async ({ page }) => {
  await setup(page, 'failure');
  await page.getByRole('button', { name: 'Show skill map' }).click();
  await expect(page.locator('[data-panel=briefing]')).toContainText('Skill map is unavailable');
  expect(await page.evaluate(() => window.skillFixture.panel.textContent)).not.toContain('PRIVATE_SKILL_DETAIL');
});

test('clear discards a pending skill map reply', async ({ page }) => {
  await setup(page, 'pending');
  await page.getByRole('button', { name: 'Show skill map' }).click();
  const text = await page.evaluate(async () => {
    const f = window.skillFixture; f.view.clear(); f.pending[0].resolve(f.map);
    await new Promise(r => setTimeout(r, 0)); return f.panel.textContent;
  });
  expect(text).toBe('');
});

// ADR 0079: VOICE skills are grouped under their division and say "not measured" for evidence coaching cannot have.
test('voice skills are grouped by division with not-measured independence and retention and a guided fluency share', async ({ page }) => {
  await setup(page, 'ok');
  await page.getByRole('button', { name: 'Show skill map' }).click();
  const headings = await page.evaluate(async () => { await new Promise(r => setTimeout(r, 0));
    return [...window.skillFixture.panel.querySelectorAll('h4')].map(h => h.textContent); });
  expect(headings).toEqual(['TECH', 'VOICE', 'CAREER']);
  expect(await page.evaluate(() => window.skillFixture.panel.textContent)).toContain('Telling real stories · not started · retention not measured · fluency not measured · ready');
  const text = await page.evaluate(() => window.skillFixture.panel.textContent);
  expect(text).toContain('Point-first structure · accuracy 2.8 of 4 (AI-assessed) · independence not measured · confidence low · retention not measured · fluency 60% of the last 10 timed answers within the pace guide (pace-targets-v1) · ready');
  expect(text).toContain('Calm pace and pauses · accuracy: no assessed answer · independence not measured · confidence none · retention not measured · fluency not measured · ready');
  expect(text).not.toMatch(/NaN|null|undefined/);
});

// ADR 0082: up to three questions to revisit under a TECH skill, rendered as text; skills without entries show no line.
test('questions to revisit are listed as text under their skill', async ({ page }) => {
  await setup(page, 'ok');
  await page.evaluate(() => { window.skillFixture.map.skills[0].revisit = [
    { questionId: 'q1', questionVersion: 1, title: '<img src=x onerror="window.revisitInjected=true">', score: 2.5, provenance: 'self-rated', answeredAt: '2026-12-07T12:00:00Z' },
    { questionId: 'q2', questionVersion: 1, title: 'Retries that make it worse', score: 1, provenance: 'AI-assessed', answeredAt: '2026-12-06T12:00:00Z' }];
    window.skillFixture.map.skills[1].revisit = []; });
  await page.getByRole('button', { name: 'Show skill map' }).click();
  const panel = page.locator('[data-panel=briefing]');
  await expect(panel).toContainText('Revisit: <img src=x onerror="window.revisitInjected=true"> (2.5 of 4, self-rated)');
  await expect(panel).toContainText('Revisit: Retries that make it worse (1 of 4, AI-assessed)');
  await expect(panel.locator('li', { hasText: /^Revisit:/ })).toHaveCount(2);
  await expect(panel.locator('img')).toHaveCount(0); expect(await page.evaluate(() => !!window.revisitInjected)).toBe(false);
});

// ADR 0088: explanations, Lab exercises and the prerequisite to start with, added under their skill after the map is drawn.
test('each skill lists what helps with it, its Lab practice and where to start', async ({ page }) => {
  await setup(page, 'ok');
  await page.evaluate(() => { window.skillFixture.graph.explanations[1].title = '<img src=x onerror="window.linkInjected=true">'; });
  await page.getByRole('button', { name: 'Show skill map' }).click();
  const panel = page.locator('[data-panel=briefing]'), payments = panel.locator('li', { hasText: /^Payments/ });
  await expect(payments.locator('li')).toHaveText(['Start here: Messaging and retries (also needs work)',
    'Explanations that help: How an idempotency key makes a retry safe, <img src=x onerror="window.linkInjected=true">',
    'Lab practice: Insertion sort by hand', 'Still to put right in the Lab: Insertion sort by hand (Swaps, Result)']);
  await expect(panel.locator('li', { hasText: /^Messaging and retries/ }).locator('li')).toHaveCount(1);
  await expect(panel.locator('li', { hasText: /^\.NET async/ }).locator('li')).toHaveCount(0);
  await expect(panel.locator('img')).toHaveCount(0); expect(await page.evaluate(() => !!window.linkInjected)).toBe(false);
  await expect(panel).not.toContainText('unavailable');
});

test('the skill map stays when its links cannot be read, and none are half shown', async ({ page }) => {
  await setup(page, 'no-links');
  const panel = page.locator('[data-panel=briefing]'), show = page.getByRole('button', { name: 'Show skill map' });
  await show.click();
  await expect(panel).toContainText('Links to explanations and Lab exercises are unavailable');
  await expect(panel).toContainText('Payments · not started'); await expect(panel).not.toContainText('PRIVATE_SKILL_DETAIL');
  await expect(show).toBeEnabled();
  await page.reload(); await setup(page, 'ok');
  await page.evaluate(() => { delete window.skillFixture.graph.skills[2].explanations; });
  await show.click();
  await expect(panel).toContainText('Links to explanations and Lab exercises are unavailable');
  await expect(panel).not.toContainText('Start here');
});

test('clear discards links that arrive late', async ({ page }) => {
  await setup(page, 'pending-links');
  await page.getByRole('button', { name: 'Show skill map' }).click();
  await expect(page.locator('[data-panel=briefing]')).toContainText('Payments · not started');
  const text = await page.evaluate(async () => {
    const f = window.skillFixture; f.view.clear(); f.pending[0].resolve(f.graph);
    await new Promise(r => setTimeout(r, 0)); return f.panel.textContent;
  });
  expect(text).toBe('');
});
