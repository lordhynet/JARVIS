const { test, expect } = require('@playwright/test');

// ADR 0067: the monthly AI ceiling card, against a fixture API. Core enforces every rule; these check what the browser sends and shows.
async function mount(page, status, responses = {}) {
  await page.goto('/');
  await page.evaluate(async ({ status, responses }) => {
    const { initBudgetApproval } = await import('/budget-approval.js');
    document.body.replaceChildren(); const target = document.createElement('section'); document.body.append(target);
    const node = (tag, text = '', css = '') => { const e = document.createElement(tag); e.textContent = text; e.className = css; return e; };
    const button = (text, action) => { const e = node('button', text); e.addEventListener('click', action); return e; };
    const sent = [], reloads = [];
    const api = async (path, body) => {
      sent.push({ path, body });
      const reply = responses[path] ?? responses['*'];
      if (reply?.status || reply?.ownerAccess) { const error = new Error('PRIVATE_CORE_DETAIL'); error.status = reply.status; error.ownerAccess = reply.ownerAccess; throw error; }
      return reply ?? {};
    };
    const card = initBudgetApproval({ api, node, button });
    window.budgetFixture = { card, target, sent, reloads, status };
    // Like the real panel, a reload renders the card again (BAC-M2: the outcome must survive it).
    const reload = async () => { reloads.push(1); card.render(target, status, reload); };
    card.render(target, status, reload);
  }, { status, responses });
}
const later = new Date(Date.now() + 86400000).toISOString(), earlier = new Date(Date.now() - 86400000).toISOString();
const production = (extra = {}) => ({ ready: true, detail: 'Ready', environment: 'Production', month: '2026-12', policyHash: 'P1', revision: 7,
  ceilingGbp: 100, committedGbp: 40, conversionBasis: { enabled: true }, approvals: [], ...extra });

test('shown when the ceiling is exhausted, with honest unavailable states', async ({ page }) => {
  await mount(page, production({ ready: false, detail: 'GBP AI budget exhausted; no new paid dispatch is authorized.', committedGbp: 100 }));
  await expect(page.locator('section')).toContainText('GBP AI budget exhausted');
  await expect(page.getByRole('button', { name: 'Approve this month’s ceiling' })).toBeVisible();
  await mount(page, null);
  await expect(page.locator('section')).toContainText('Budget approval is unavailable.');
  await mount(page, production({ conversionBasis: { enabled: false } }));
  await expect(page.locator('section')).toContainText('Budget approval is unavailable.');
  expect(await page.getByRole('button').count()).toBe(0);
});

test('development shows no controls', async ({ page }) => {
  await mount(page, production({ environment: 'Development' }));
  await expect(page.locator('section')).toContainText('Development budgets can’t be raised.');
  expect(await page.getByRole('button').count()).toBe(0);
});

test('approve sends the status binding, the typed phrase unchanged, whole pence and the UTC month end', async ({ page }) => {
  await mount(page, production());
  await page.getByLabel('Monthly AI ceiling in pounds').fill('150.5');
  await page.getByLabel('Type APPROVE MONTHLY AI CEILING to approve').fill(' approve monthly ai ceiling');
  await page.getByRole('button', { name: 'Approve this month’s ceiling' }).click();
  await expect(page.locator('section')).toContainText('Approved £150.50 for 2026-12.');
  const { sent, reloads } = await page.evaluate(() => window.budgetFixture);
  expect(sent).toHaveLength(1);
  const body = sent[0].body;
  expect(sent[0].path).toBe('/budget/approvals');
  expect({ ...body, requestId: undefined }).toEqual({ requestId: undefined, policyHash: 'P1', month: '2026-12', ceilingGbp: 150.5,
    expiresAt: '2027-01-01T00:00:00.000Z', expectedRevision: 7, confirmation: ' approve monthly ai ceiling' });
  expect(body.requestId).toMatch(/^[0-9a-f-]{36}$/);
  expect(reloads).toHaveLength(1);
});

for (const amount of ['100', '100.00', '200.01', '250', '150.555', 'abc', ''])
  test(`an amount of "${amount}" is refused before sending`, async ({ page }) => {
    await mount(page, production());
    await page.getByLabel('Monthly AI ceiling in pounds').fill(amount);
    await page.getByRole('button', { name: 'Approve this month’s ceiling' }).click();
    await expect(page.locator('section')).toContainText('Enter an amount above £100 and at most £200');
    expect((await page.evaluate(() => window.budgetFixture.sent)).length).toBe(0);
  });

test('the month end is computed in UTC, rolling December into January', async ({ page }) => {
  await page.goto('/');
  const ends = await page.evaluate(async () => {
    const { monthEnd } = await import('/budget-approval.js');
    return ['2026-11', '2026-12', '2027-01'].map(monthEnd);
  });
  expect(ends).toEqual(['2026-12-01T00:00:00.000Z', '2027-01-01T00:00:00.000Z', '2027-02-01T00:00:00.000Z']);
});

test('409 reloads and asks again; 403 explains unlocking; the error detail is never shown', async ({ page }) => {
  await mount(page, production(), { '/budget/approvals': { status: 409 } });
  await page.getByRole('button', { name: 'Approve this month’s ceiling' }).click();
  await expect(page.locator('section')).toContainText('The budget changed.');
  expect((await page.evaluate(() => window.budgetFixture.reloads)).length).toBe(1);
  await mount(page, production(), { '/budget/approvals': { status: 403 } });
  await page.getByRole('button', { name: 'Approve this month’s ceiling' }).click();
  await expect(page.locator('section')).toContainText('Unlock owner access for budget management in Connections first.');
  await expect(page.locator('section')).not.toContainText('PRIVATE_CORE_DETAIL');
  expect((await page.evaluate(() => window.budgetFixture.reloads)).length).toBe(0);
});

test('an outcome carried into an unavailable card is dropped, not shown later (BAC-L1)', async ({ page }) => {
  await page.goto('/');
  const text = await page.evaluate(async () => {
    const { initBudgetApproval } = await import('/budget-approval.js');
    document.body.replaceChildren(); const target = document.createElement('section'); document.body.append(target);
    const node = (tag, text = '', css = '') => { const e = document.createElement(tag); e.textContent = text; e.className = css; return e; };
    const button = (text, action) => { const e = node('button', text); e.addEventListener('click', action); return e; };
    const card = initBudgetApproval({ api: async () => ({}), node, button });
    const ready = { ready: true, environment: 'Production', month: '2026-12', policyHash: 'P1', revision: 1, ceilingGbp: 100, committedGbp: 0,
      conversionBasis: { enabled: true }, approvals: [] };
    // The approval succeeds; the reload finds the budget unavailable; a later reload finds it available again.
    card.render(target, ready, async () => card.render(target, null, async () => {}));
    target.querySelectorAll('input')[1].value = 'APPROVE MONTHLY AI CEILING';
    target.querySelector('button').click(); await new Promise(r => setTimeout(r, 0));
    const unavailable = target.textContent;
    card.render(target, ready, async () => {});
    return { unavailable, later: target.querySelector('[role=status]').textContent };
  });
  expect(text.unavailable).toContain('Budget approval is unavailable.');
  expect(text.later).toBe('');
});

test('a locked owner elevation shows the unlock guidance, not the error text (BAC-M3)', async ({ page }) => {
  await mount(page, production(), { '/budget/approvals': { ownerAccess: true } });
  await page.getByRole('button', { name: 'Approve this month’s ceiling' }).click();
  await expect(page.locator('section')).toContainText('Unlock owner access for budget management in Connections first.');
  await expect(page.locator('section')).not.toContainText('PRIVATE_CORE_DETAIL');
});

test('only live approvals are listed, each with its own revoke', async ({ page }) => {
  await mount(page, production({ approvals: [
    { id: 'a1', policyHash: 'P1', ceilingGbp: 150, expiresAt: later, revoked: false },
    { id: 'a2', policyHash: 'P1', ceilingGbp: 180, expiresAt: later, revoked: false },
    { id: 'gone', policyHash: 'P1', ceilingGbp: 190, expiresAt: later, revoked: true },
    { id: 'old', policyHash: 'P1', ceilingGbp: 170, expiresAt: earlier, revoked: false },
    { id: 'other', policyHash: 'P0', ceilingGbp: 160, expiresAt: later, revoked: false } ] }));
  await expect(page.getByRole('button', { name: 'Revoke this approval' })).toHaveCount(2);
  const section = page.locator('section');
  await expect(section).toContainText('Approved £150.00'); await expect(section).toContainText('Approved £180.00');
  for (const hidden of ['£190.00', '£170.00', '£160.00']) await expect(section).not.toContainText(`Approved ${hidden}`);
  await page.getByLabel('Type REVOKE AI CEILING APPROVAL to revoke').nth(1).fill('REVOKE AI CEILING APPROVAL');
  await page.getByRole('button', { name: 'Revoke this approval' }).nth(1).click();
  await expect(section).toContainText('Approval revoked.');
  const sent = await page.evaluate(() => window.budgetFixture.sent);
  expect(sent[0].path).toBe('/budget/approvals/a2/revoke');
  expect({ ...sent[0].body, requestId: undefined }).toEqual({ requestId: undefined, expectedRevision: 7, confirmation: 'REVOKE AI CEILING APPROVAL' });
});

test('clear discards a reply that arrives afterwards', async ({ page }) => {
  await page.goto('/');
  const text = await page.evaluate(async () => {
    const { initBudgetApproval } = await import('/budget-approval.js');
    document.body.replaceChildren(); const target = document.createElement('section'); document.body.append(target);
    const node = (tag, text = '', css = '') => { const e = document.createElement(tag); e.textContent = text; e.className = css; return e; };
    const button = (text, action) => { const e = node('button', text); e.addEventListener('click', action); return e; };
    let resolve; const api = () => new Promise(r => { resolve = r; });
    const card = initBudgetApproval({ api, node, button });
    card.render(target, { ready: true, environment: 'Production', month: '2026-12', policyHash: 'P1', revision: 1, ceilingGbp: 100, committedGbp: 0,
      conversionBasis: { enabled: true }, approvals: [] }, async () => {});
    target.querySelectorAll('button')[0].click();
    card.clear(); resolve({}); await new Promise(r => setTimeout(r, 0));
    return target.querySelector('[role=status]').textContent;
  });
  expect(text).toBe('');
});
