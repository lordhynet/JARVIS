const { test, expect } = require('@playwright/test');

// ADR 0072 slice 3: the timers card, against a fixture API.
async function mount(page, timers = [], responses = {}) {
  await page.goto('/');
  await page.evaluate(async ({ timers, responses }) => {
    const { initTimers } = await import('/timers.js');
    document.body.replaceChildren(); const panel = document.createElement('section'); panel.dataset.panel = 'briefing'; document.body.append(panel);
    const node = (tag, text = '', css = '') => { const e = document.createElement(tag); e.textContent = text; e.className = css; return e; };
    const button = (text, action) => { const e = node('button', text); e.addEventListener('click', action); return e; };
    const sent = [];
    const api = async (path, body) => {
      sent.push({ path, body });
      if (responses[path]) { const e = new Error('PRIVATE_CORE_DETAIL'); e.status = responses[path]; throw e; }
      if (path === '/timers' && body) return { id: '11111111-1111-4111-8111-111111111111', label: body.label ?? 'Timer', dueAt: new Date(Date.now() + body.seconds * 1000).toISOString(), status: 'running' };
      if (path === '/timers') return timers;
      return { status: responses.cancelStatus ?? 'cancelled' };
    };
    const card = initTimers({ api, node, button }); await card.load();
    window.timerFixture = { card, panel, sent };
  }, { timers, responses });
}

test('lists running timers with cancel, and says it never controls a device', async ({ page }) => {
  await mount(page, [{ id: '22222222-2222-4222-8222-222222222222', label: 'Pasta', dueAt: new Date(Date.now() + 600000).toISOString(), status: 'running' }]);
  const panel = page.locator('[data-panel=briefing]');
  await expect(panel).toContainText('Pasta · ends');
  await expect(panel).toContainText('never turns anything on or off');
  await panel.getByRole('button', { name: 'Cancel' }).click();
  await expect(panel).toContainText('Timer cancelled.');
  const sent = await page.evaluate(() => window.timerFixture.sent);
  expect(sent.some(s => s.path === '/timers/22222222-2222-4222-8222-222222222222/cancel')).toBeTruthy();
});

test('start sends whole seconds, the label and a request id', async ({ page }) => {
  await mount(page);
  await page.getByLabel('Timer minutes').fill('2.5'); await page.getByLabel('Timer label').fill(' Tea ');
  await page.getByRole('button', { name: 'Start timer' }).click();
  await expect(page.locator('[data-panel=briefing]')).toContainText('Tea started.');
  const post = (await page.evaluate(() => window.timerFixture.sent)).find(s => s.path === '/timers' && s.body);
  expect(post.body.seconds).toBe(150); expect(post.body.label).toBe('Tea'); expect(post.body.requestId).toMatch(/^[0-9a-f-]{36}$/);
});

for (const value of ['0', '-1', '1441', 'abc', '0.1'])
  test(`minutes "${value}" are refused before sending`, async ({ page }) => {
    await mount(page);
    await page.getByLabel('Timer minutes').fill(value);
    await page.getByRole('button', { name: 'Start timer' }).click();
    await expect(page.locator('[data-panel=briefing]')).toContainText('Enter minutes from 0.2 to 1,440');
    expect((await page.evaluate(() => window.timerFixture.sent)).filter(s => s.body).length).toBe(0);
  });

test('cancelling a timer that already finished says so (TB-M2)', async ({ page }) => {
  await mount(page, [{ id: '22222222-2222-4222-8222-222222222222', label: 'Pasta', dueAt: new Date().toISOString(), status: 'running' }], { cancelStatus: 'done' });
  await page.getByRole('button', { name: 'Cancel' }).click();
  const panel = page.locator('[data-panel=briefing]');
  await expect(panel).toContainText('That timer had already finished.');
  await expect(panel).not.toContainText('Timer cancelled.');
});

test('clear leaves nothing behind for the next load (TB-M1)', async ({ page }) => {
  await mount(page, [{ id: '22222222-2222-4222-8222-222222222222', label: 'PRIVATE_LIST_LABEL', dueAt: new Date(Date.now() + 600000).toISOString(), status: 'running' }]);
  await page.getByLabel('Timer label').fill('PRIVATE_STARTED'); await page.getByRole('button', { name: 'Start timer' }).click();
  await expect(page.locator('[data-panel=briefing]')).toContainText('PRIVATE_STARTED started.');
  await page.getByLabel('Timer label').fill('PRIVATE_DRAFT'); await page.getByLabel('Timer minutes').fill('42');
  const after = await page.evaluate(async () => {
    const f = window.timerFixture; f.card.clear();
    // The next load (after reconnecting) has no timers.
    f.sent.length = 0; const original = f.card.load; await original();
    return { text: document.getElementById('timers').textContent, label: document.querySelector('[aria-label="Timer label"]').value,
      minutes: document.querySelector('[aria-label="Timer minutes"]').value };
  });
  expect(after.text).not.toContain('PRIVATE_STARTED'); expect(after.label).toBe(''); expect(after.minutes).toBe('10');
});

test('a 409 explains the limit without the error detail, and clear empties the card', async ({ page }) => {
  await mount(page, [], { '/timers': 409 });
  await page.getByRole('button', { name: 'Start timer' }).click();
  const panel = page.locator('[data-panel=briefing]');
  await expect(panel).toContainText('At most 20 timers can run at once.');
  await expect(panel).not.toContainText('PRIVATE_CORE_DETAIL');
  await page.evaluate(() => window.timerFixture.card.clear());
  expect(await page.evaluate(() => document.getElementById('timers').textContent)).toBe('');
});
