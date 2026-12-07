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
      { key: 'tech.async', title: '.NET async and cancellation', confidence: 'medium', accuracy: 3.25, accuracyProvenance: 'self-rated',
        independence: 0.75, retention: 0.5, meanStrongStreak: 1.5, fluency: null, readiness: 'ready' },
      { key: 'tech.payments', title: 'Payments', confidence: 'not started', accuracy: null, accuracyProvenance: null,
        independence: null, retention: null, readiness: 'ahead' },
      { key: 'tech.messaging', title: 'Messaging and retries', confidence: 'none', accuracy: null, accuracyProvenance: null,
        independence: 1, retention: null, readiness: 'ready' } ] };
    const api = path => {
      calls.push(path);
      if (path === '/forge/today') return Promise.resolve({ status: 'active', day: 2, days: 261, dueReviews: 0, scheduled: false, top: [] });
      if (path === '/forge/week') return Promise.resolve({ from: '2026-12-01', to: '2026-12-07', reviews: 0, trainingAnswers: 0, coachingAnswers: 0, practiceCoverage: null, divisions: [] });
      if (path === '/forge/evening') return Promise.resolve({ tomorrow: { status: 'active', day: 3, days: 261, scheduled: false, top: [] } });
      if (mode === 'failure') return Promise.reject(new Error('PRIVATE_SKILL_DETAIL'));
      if (mode === 'pending') return new Promise((resolve, reject) => pending.push({ resolve, reject }));
      return Promise.resolve(map);
    };
    const view = initForgeToday({ api, node, button }); await view.load();
    window.skillFixture = { view, panel, calls, pending, map };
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
