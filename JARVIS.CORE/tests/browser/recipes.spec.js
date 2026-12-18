const { test, expect } = require('@playwright/test');
const { randomUUID } = require('node:crypto');

// ADR 0089 slice 2: the recipes card. The first two tests use the real Core; the rest use a fixture API to control the order and the failures.
const headers = { 'X-Jarvis-Key': 'browser-test-only-key' };
const connect = async page => {
  await page.goto('/'); await page.getByLabel('API key', { exact: true }).fill('browser-test-only-key'); await page.getByRole('button', { name: 'Connect', exact: true }).click();
  await page.getByRole('button', { name: 'Daily briefing', exact: true }).click(); return page.locator('#recipes');
};
const press = (scope, name) => scope.getByRole('button', { name, exact: true }).click();
const step = (card, n) => card.getByLabel(`Step ${n}`, { exact: true }), wait = (card, n) => card.getByLabel(`Step ${n} waiting time in minutes (optional)`);
const consent = card => card.getByLabel('Allow voice to read this recipe (its words go to the voice provider)');
const fill = async (card, name, ...steps) => {
  await card.getByLabel('Recipe name').fill(name); await card.getByLabel('How much it makes').fill('Serves 4'); await card.getByLabel('Ingredients, one on each line').fill('2 onions');
  await step(card, 1).fill(steps.length ? steps.join('\n') : 'Chop');
};

test('the owner writes, cooks, edits and deletes a recipe', async ({ page }) => {
  const name = 'Soup ' + randomUUID(); page.on('dialog', dialog => dialog.accept()); const card = await connect(page);
  await expect(card).toContainText('It never turns anything on or off'); await expect(card).toContainText('doesn’t detect allergens'); await expect(consent(card)).not.toBeChecked();
  await fill(card, name, '<b>Chop</b> the onions', 'Simmer'); await card.getByLabel('Ingredients, one on each line').fill('1½ onions\n\n\t400 g tomatoes\n'); await wait(card, 2).fill('20');
  await press(card, 'Save recipe'); await expect(card).toContainText(`${name} saved.`); await expect(card.getByLabel('Recipe name')).toHaveValue('');
  const row = card.locator('[data-recipe]').filter({ has: page.getByText(name, { exact: true }) }), now = card.locator('[data-now]');
  await expect(row).toContainText('Serves 4 · 2 steps'); await press(row, 'Open');
  await expect(row.locator('ul li')).toHaveText(['1½ onions', '400 g tomatoes']); await expect(row.locator('ol li')).toHaveText(['<b>Chop</b> the onions', 'Simmer (waiting time: 20 minutes)']);
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBeTruthy();

  await press(row, 'Start cooking'); await expect(now).toContainText(`Cooking now: ${name}`); await expect(now).toContainText('Step 1 of 2'); await expect(now.getByRole('button', { name: /timer/ })).toHaveCount(0);
  const next = now.getByRole('button', { name: 'Next step' }); await next.focus(); await page.keyboard.press('Enter');
  await expect(now).toContainText('Step 2 of 2'); await expect(now.getByRole('heading')).toBeFocused();       // there is no next step to stay on
  await expect(row.locator('[aria-current=step]')).toContainText('Simmer');
  expect(await card.evaluate(c => c.querySelector('[data-now]').compareDocumentPosition(c.querySelector('[data-safety]')) & Node.DOCUMENT_POSITION_FOLLOWING)).toBeTruthy();   // the step comes before the notes

  // The place is in Core: it is still there after a reload. Nothing has set a timer.
  await page.reload(); await connect(page); await expect(now).toContainText('Step 2 of 2'); await expect(now).toContainText('Waiting time: 20 minutes');
  const timers = async () => (await (await page.request.get('/api/timers', { headers })).json()).filter(t => t.label === 'Cooking timer'); const before = (await timers()).length;
  await press(now, 'Set a timer for 20 minutes'); await expect(card).toContainText('Cooking timer set for 20 minutes.');
  expect((await timers()).length).toBe(before + 1); await expect(page.locator('#timers')).toContainText('Cooking timer');
  for (const t of await timers()) await page.request.post(`/api/timers/${t.id}/cancel`, { headers, data: {} });

  // A new name keeps the place; new steps end the cooking. An edit keeps the stored voice consent.
  const stored = async () => (await (await page.request.get('/api/household/recipes', { headers })).json()).find(r => r.title.startsWith(name));
  const { id, revision } = await stored(), { title, makes, ingredients, steps } = await (await page.request.get(`/api/household/recipes/${id}`, { headers })).json();
  expect((await page.request.put(`/api/household/recipes/${id}`, { headers, data: { expectedRevision: revision, recipe: { title, makes, ingredients, steps, voiceAllowed: true } } })).ok()).toBeTruthy();
  await press(page, 'Conversations'); const listed = page.waitForResponse(r => r.url().endsWith('/api/household/recipes')); await press(page, 'Daily briefing'); await listed;
  const mine = card.locator(`[data-recipe="${id}"]`); await press(mine, 'Open'); await expect(mine).toContainText('Voice can read it'); await press(mine, 'Edit'); await expect(consent(card)).toBeChecked(); await card.getByLabel('Recipe name').fill(name + ' II'); await press(card, 'Save recipe');
  await expect(now).toContainText(`Cooking now: ${name} II`); await expect(now).toContainText('Step 2 of 2'); expect(await stored()).toMatchObject({ voiceAllowed: true });
  await press(mine, 'Edit'); await consent(card).uncheck(); await press(card, 'Save recipe'); await expect(mine).not.toContainText('Voice can read it'); expect(await stored()).toMatchObject({ voiceAllowed: false }); await expect(now).toContainText('Step 2 of 2');
  await press(mine, 'Edit'); await step(card, 2).press('End'); await step(card, 2).press('Enter'); await expect(step(card, 3)).toBeFocused(); await page.keyboard.type('Serve'); await press(card, 'Save recipe');
  await expect(now).toHaveText(''); await expect(mine).toContainText('3 steps');
  await press(mine, 'Delete'); await expect(mine).toHaveCount(0); await expect(card).toContainText('Recipe deleted.');
  await page.evaluate(() => document.getElementById('disconnect').click()); await expect(card).toHaveText('');
});

test('each safety line shows its source and the day it was checked', async ({ page }) => {
  const card = await connect(page), lines = card.locator('[data-safety] li'); await expect(lines).toHaveCount(5);
  for (const line of await lines.all()) { await expect(line).toContainText('checked 17 December 2026'); await expect(line.getByRole('link')).toHaveAttribute('href', /^https:\/\/www\.(gov|london-fire\.gov)\.uk\//); }
  await expect(lines.nth(0)).toContainText('70°C for 2 minutes'); await expect(lines.nth(4)).toContainText('London Fire Brigade');
});

// A small stand-in for Core: revisions, 409s, one open recipe, held replies and a log of what was sent.
async function mount(page, recipes) {
  await page.goto('/');
  await page.evaluate(async recipes => {
    const { initRecipes } = await import('/recipes.js');
    document.body.replaceChildren(); const panel = document.createElement('section'); panel.dataset.panel = 'briefing'; document.body.append(panel);
    const node = (tag, text = '', css = '') => { const e = document.createElement(tag); e.textContent = text; e.className = css; return e; };
    const button = (text, action) => { const e = node('button', text); e.type = 'button'; e.addEventListener('click', action); return e; };
    const f = window.fixture = { recipes, sent: [], notices: [], fail: [], timers: 0 };
    const refuse = (status, message = 'PRIVATE_CORE_DETAIL') => { const e = new Error(message); if (status) e.status = status; throw e; };
    const summary = ({ requestId, ingredients, ...r }) => ({ ...r, steps: r.steps.length });
    const place = n => ({ id: crypto.randomUUID(), step: n, startedAt: '2026-12-17T18:00:00+00:00', endsAt: '2026-12-18T06:00:00+00:00' });
    const api = async (path, body, method) => {
      const verb = method || (body === undefined ? 'GET' : 'POST'); f.sent.push({ path, body: structuredClone(body), verb });
      if (path === '/household/recipes/safety') { if (f.noSafety) refuse(500); return [{ text: 'Cook it through.', source: 'Agency', url: 'https://example.test/a', checkedOn: '2026-12-17' }]; }
      const id = path.split('/')[3]?.split('?')[0], r = f.recipes.find(x => x.id === id);
      if (verb === 'GET') {
        const snapshot = structuredClone(id ? r : f.recipes.map(summary)); if (f.hold && !id) await f.hold; if (f.holdWhole && id) await f.holdWhole; if (f.failWhole && id) refuse(); if (!snapshot) refuse(404); return snapshot;
      }
      if (f.holdSave) await f.holdSave;
      const failure = f.fail.shift(); if (failure && !failure.after) refuse(failure.status, failure.message);
      const reply = value => { if (failure) refuse(failure.status, failure.message); return structuredClone(value); };
      if (path === '/timers') { f.timers++; return reply({ id: body.requestId, label: body.label, status: 'running' }); }
      if (!id) {
        let made = f.recipes.find(x => x.requestId === body.requestId);
        if (!made) { made = { ...body.recipe, id: crypto.randomUUID(), requestId: body.requestId, cooking: null, revision: 1 }; f.recipes.push(made); }
        return reply(made);
      }
      if (!r) refuse(404);
      if (Number(body?.expectedRevision ?? new URLSearchParams(path.split('?')[1]).get('expectedRevision')) !== r.revision) refuse(409);
      if (verb === 'DELETE') { f.recipes.splice(f.recipes.indexOf(r), 1); return {}; }
      if (path.endsWith('/start')) { if (f.recipes.some(x => x !== r && x.cooking)) refuse(409); r.cooking = place(1); }
      else if (path.endsWith('/step')) { if (!r.cooking) refuse(409); r.cooking = { ...r.cooking, step: body.step }; }
      else if (path.endsWith('/finish')) { if (!r.cooking) refuse(409); r.cooking = null; }
      else { if (JSON.stringify(r.steps) !== JSON.stringify(body.recipe.steps)) r.cooking = null; Object.assign(r, body.recipe); }
      r.revision++; return reply(r);
    };
    f.place = place; f.card = initRecipes({ api, node, button, notice: text => f.notices.push(text), timerSet: () => { f.refreshed = true; } }); await f.card.load();
  }, recipes);
  return page.locator('#recipes');
}
const A = '22222222-2222-4222-8222-222222222222', B = '33333333-3333-4333-8333-333333333333';
const cooking = (n, id = '55555555-5555-4555-8555-555555555555') => ({ id, step: n, startedAt: '2026-12-17T18:00:00+00:00', endsAt: '2026-12-18T06:00:00+00:00' });
const recipe = (over = {}) => ({ id: A, title: 'Soup', makes: 'Serves 4', ingredients: ['2 onions'], steps: [{ text: 'Chop' }, { text: 'Simmer', waitMinutes: 20 }, { text: 'Serve' }], voiceAllowed: false, cooking: null, revision: 3, ...over });
const bread = (over = {}) => recipe({ id: B, title: 'Bread', steps: [{ text: 'Knead' }], ...over });
const sent = (page, verb, end = '') => page.evaluate(([v, e]) => window.fixture.sent.filter(s => s.verb === v && s.path.endsWith(e)), [verb, end]);
const row = (card, id = A) => card.locator(`[data-recipe="${id}"]`), nowBox = card => card.locator('[data-now]');
const remote = (page, change) => page.evaluate(`(() => { const f = window.fixture, r = f.recipes[0]; ${change} })()`);

test('a press made from an older place moves nothing and shows the place as it is', async ({ page }) => {
  const card = await mount(page, [recipe({ cooking: cooking(1) })]), now = nowBox(card); await expect(now).toContainText('Chop');
  await remote(page, 'r.cooking.step = 3; r.revision++;'); await press(now, 'Next step');
  await expect(now).toContainText('Step 3 of 3'); await expect(now).toContainText('Serve'); await expect(card).toContainText('This is how it is now.');
  expect((await sent(page, 'POST', '/step')).map(s => s.body)).toEqual([{ expectedRevision: 3, step: 2 }]);   // sent once, and never again at the newer revision
  await press(now, 'Back'); await expect(now).toContainText('Step 2 of 3'); await press(row(card), 'Open'); await press(row(card), 'Go to step 1'); await expect(now).toContainText('Step 1 of 3');
  // Finished somewhere else, then started again there: the old finish leaves the new cooking open.
  await remote(page, `r.cooking = f.place(1); r.revision += 2;`); await press(now, 'Finish cooking'); await expect(card).toContainText('This is how it is now.'); await expect(now).toContainText('Step 1 of 3');
  await press(now, 'Finish cooking'); await expect(now).toHaveText(''); await expect(card).toContainText('Finished cooking Soup.');
  await remote(page, 'f.recipes.splice(0);'); await press(row(card), 'Start cooking'); await expect(card).toContainText('That recipe was deleted.'); await expect(row(card)).toHaveCount(0);
  await expect(card).not.toContainText('PRIVATE_CORE_DETAIL');
});

test('two quick presses send one move', async ({ page }) => {
  const card = await mount(page, [recipe({ cooking: cooking(1) })]), now = nowBox(card), next = now.getByRole('button', { name: 'Next step' }); await expect(now).toContainText('Chop');
  await holdSave(page); await next.focus(); await page.keyboard.press('Enter'); await expect(next).toHaveAttribute('aria-disabled', 'true'); await expect(next).toBeFocused(); await page.keyboard.press('Enter');
  await release(page); await expect(now).toContainText('Step 2 of 3'); await expect(next).toBeFocused(); await expect(next).not.toHaveAttribute('aria-disabled', 'true'); expect((await sent(page, 'POST', '/step')).length).toBe(1);
  // No answer came back although the move was saved: pressing again can't move two steps.
  await page.evaluate(() => window.fixture.fail.push({ after: true })); await press(now, 'Next step'); await expect(card).toContainText('didn’t confirm that'); await press(now, 'Next step');
  await expect(now).toContainText('Step 3 of 3'); await expect(card).toContainText('This is how it is now.');
});

test('a second recipe is refused and the open one is named', async ({ page }) => {
  const card = await mount(page, [recipe(), bread()]);
  await remote(page, 'r.cooking = f.place(2); r.revision++;');                                        // opened in another browser, so this page doesn't show it yet
  await press(row(card, B), 'Start cooking'); await expect(card).toContainText('“Soup” is still open. Finish it first.');
  await expect(nowBox(card)).toContainText('Cooking now: Soup'); await expect(nowBox(card)).toContainText('Simmer');
  await press(nowBox(card), 'Finish cooking'); await press(row(card, B), 'Start cooking'); await expect(nowBox(card)).toContainText('Cooking now: Bread');
  // Finished elsewhere and another started there: this page shows only the one that is open.
  await remote(page, 'f.recipes[1].cooking = null; f.recipes[1].revision++;'); await press(row(card), 'Start cooking');
  await expect(nowBox(card)).toContainText('Cooking now: Soup'); await expect(card.getByText('Cooking now', { exact: false }).filter({ hasText: 'Bread' })).toHaveCount(0); await expect(row(card, B)).not.toContainText('Cooking now');
});

test('a timer starts only from its button, with a label that says nothing about the recipe', async ({ page }) => {
  const card = await mount(page, [recipe({ title: 'PRIVATE_TITLE', steps: [{ text: 'PRIVATE_STEP', waitMinutes: 1 }, { text: 'Rest', waitMinutes: 20 }], cooking: cooking(1) })]), now = nowBox(card);
  await press(now, 'Next step'); await expect(now).toContainText('Waiting time: 20 minutes'); await press(now, 'Back'); await expect(now).toContainText('Waiting time: 1 minute'); expect((await sent(page, 'POST', '/timers')).length).toBe(0);
  await page.evaluate(() => window.fixture.fail.push({ after: true })); await press(now, 'Set a timer for 1 minute'); await expect(card).toContainText('didn’t confirm the timer');
  await press(now, 'Set a timer for 1 minute'); await expect(card).toContainText('Cooking timer set for 1 minute.'); const posts = await sent(page, 'POST', '/timers');
  expect(posts[1].body).toEqual(posts[0].body); expect(posts[0].body).toEqual({ requestId: posts[0].body.requestId, seconds: 60, label: 'Cooking timer' });   // the repeat can't set a second one
  await press(now, 'Set a timer for 1 minute'); await expect.poll(async () => (await sent(page, 'POST', '/timers')).length).toBe(3); expect((await sent(page, 'POST', '/timers'))[2].body.requestId).not.toBe(posts[0].body.requestId);
  await page.evaluate(() => window.fixture.fail.push({ status: 409 })); await press(now, 'Set a timer for 1 minute'); await expect(card).toContainText('At most 20 timers'); await expect(now).toContainText('Step 1 of 2');
  expect(await page.evaluate(() => window.fixture.refreshed)).toBe(true);
});

test('an edit keeps what was typed when the recipe changed somewhere else', async ({ page }) => {
  const card = await mount(page, [recipe({ cooking: cooking(1) })]), name = card.getByLabel('Recipe name'); const puts = async () => (await sent(page, 'PUT')).map(s => s.body.expectedRevision);
  await press(row(card), 'Open'); await press(row(card), 'Edit'); await name.fill('My soup'); await press(nowBox(card), 'Next step'); await expect(nowBox(card)).toContainText('Step 2 of 3');
  await press(card, 'Save recipe'); await expect(card).toContainText('My soup saved.'); expect(await puts()).toEqual([3, 4]); await expect(nowBox(card)).toContainText('Step 2 of 3');   // only the place had moved

  await press(row(card), 'Edit'); await name.fill('Typed here'); await remote(page, `r.title = 'Changed there'; r.revision++;`); await press(card, 'Save recipe');
  await expect(card).toContainText('Your text is still here.'); await expect(row(card)).toContainText('Changed there'); await expect(name).toHaveValue('Typed here');
  await press(card, 'Save recipe'); await expect(card).toContainText('Typed here saved.');

  // Cooking was started again elsewhere after the edit was opened: new steps would end it, so the owner decides.
  await press(row(card), 'Edit'); await step(card, 1).fill('Slice'); await remote(page, 'r.cooking = f.place(1); r.revision++;'); await press(card, 'Save recipe');
  await expect(card).toContainText('Your text is still here.'); await expect(nowBox(card)).toContainText('Step 1 of 3'); await expect(step(card, 1)).toHaveValue('Slice');
  await press(card, 'Save recipe'); await expect(nowBox(card)).toHaveText('');

  // Deleted somewhere else: the text can still be saved, as a new recipe.
  await press(row(card), 'Edit'); await remote(page, 'f.recipes.splice(0);'); await press(card, 'Save recipe'); await expect(card).toContainText('That recipe was deleted.'); await expect(card.getByRole('heading', { name: 'New recipe' })).toBeVisible();
  await press(card, 'Save recipe'); await expect(card.locator('[data-recipe]')).toHaveCount(1); expect((await sent(page, 'POST')).filter(s => s.path === '/household/recipes').length).toBe(1);
});

test('a whole method can be pasted, and leaving an unsaved recipe is asked first', async ({ page }) => {
  const card = await mount(page, [recipe()]), name = card.getByLabel('Recipe name'); let answer = false, asked = 0; page.on('dialog', d => { asked++; return answer ? d.accept() : d.dismiss(); });
  await fill(card, 'Pie', 'Roll the pastry', '', '  Fill it ', 'Bake'); await expect(step(card, 2)).toHaveValue('Fill it'); await expect(step(card, 3)).toBeFocused(); await wait(card, 3).fill('35');
  await press(card, 'Remove step 1'); await expect(step(card, 1)).toHaveValue('Fill it'); await expect(wait(card, 2)).toHaveValue('35'); await press(card, 'Add a step'); await expect(step(card, 3)).toBeFocused();
  await press(row(card), 'Open'); await press(row(card), 'Edit'); expect(asked).toBe(1); await expect(name).toHaveValue('Pie');
  await press(card, 'Save recipe'); await expect(card).toContainText('Pie saved.');                   // the empty step is left out
  expect((await sent(page, 'POST')).at(-1).body.recipe).toEqual({ title: 'Pie', makes: 'Serves 4', ingredients: ['2 onions'], steps: [{ text: 'Fill it' }, { text: 'Bake', waitMinutes: 35 }], voiceAllowed: false });
  await press(row(card), 'Edit'); expect(asked).toBe(1); await press(card, 'Stop editing'); expect(asked).toBe(1);      // nothing typed, nothing asked
  await name.fill('Other'); answer = true; await press(row(card), 'Edit'); expect(asked).toBe(2); await expect(name).toHaveValue('Soup');
});

test('a lost reply to a new recipe does not add it twice', async ({ page }) => {
  const card = await mount(page, []); await fill(card, 'Once'); await page.evaluate(() => window.fixture.fail.push({ after: true, message: 'Connection lost.' }));
  await press(card, 'Save recipe'); await expect.poll(() => page.evaluate(() => window.fixture.notices)).toEqual(['Connection lost.']); await expect(card.getByLabel('Recipe name')).toHaveValue('Once');
  await press(card, 'Save recipe'); await expect(card.locator('[data-recipe]')).toHaveCount(1); const posts = await sent(page, 'POST'); expect(posts.length).toBe(2); expect(posts[1].body).toEqual(posts[0].body);
  // Saved without a reply, then changed elsewhere: Core refuses the repeat, and the list shows what is there.
  await fill(card, 'Twice'); await page.evaluate(() => window.fixture.fail.push({ after: true, message: 'Lost.' }, { status: 409, message: 'It has changed since.' }));
  await press(card, 'Save recipe'); await expect.poll(() => page.evaluate(() => window.fixture.notices.at(-1))).toBe('Lost.'); await press(card, 'Save recipe');
  await expect.poll(() => page.evaluate(() => window.fixture.notices.at(-1))).toBe('It has changed since.'); await expect(card.locator('[data-recipe]')).toHaveCount(2); await expect(card.getByLabel('Recipe name')).toHaveValue('Twice');
});

// Holds the next list, or the next change, until it is released.
const holdList = page => page.evaluate(() => { const f = window.fixture; f.hold = new Promise((ok, no) => { f.release = ok; f.drop = no; }); f.slow = f.card.load(); f.hold = null; });
const holdSave = page => page.evaluate(() => { const f = window.fixture; f.holdSave = new Promise(r => { f.releaseSave = r; }); });
const release = page => page.evaluate(() => { const f = window.fixture; f.holdSave = null; f.releaseSave(); });

test('a slow list cannot undo a newer place, hide a new recipe or bring back a deleted one', async ({ page }) => {
  page.on('dialog', dialog => dialog.accept()); const card = await mount(page, [recipe({ cooking: cooking(1) }), bread()]); await expect(nowBox(card)).toContainText('Chop'); await holdList(page);
  await press(nowBox(card), 'Next step'); await expect(nowBox(card)).toContainText('Step 2 of 3'); await press(row(card, B), 'Open'); await press(row(card, B), 'Delete'); await expect(row(card, B)).toHaveCount(0);
  await fill(card, 'Added'); await press(card, 'Save recipe'); await expect(card).toContainText('Added saved.');
  await page.evaluate(async () => { window.fixture.release(); await window.fixture.slow; });
  await expect(nowBox(card)).toContainText('Step 2 of 3'); await expect(row(card, B)).toHaveCount(0); await expect(card.locator('[data-recipe]')).toHaveCount(2);
});

test('an older list cannot bring back a recipe deleted in another browser', async ({ page }) => {
  const card = await mount(page, [recipe(), bread()]); await holdList(page);
  await page.evaluate(async id => { const f = window.fixture; f.recipes = f.recipes.filter(r => r.id !== id); await f.card.load(); f.release(); await f.slow; }, B);
  await expect(row(card, B)).toHaveCount(0); await expect(row(card)).toHaveCount(1);
  // The same when this page had never seen the recipe: the older list is dropped whole.
  await page.evaluate(unseen => window.fixture.recipes.push(unseen), bread({ id: '44444444-4444-4444-8444-444444444444', title: 'Never seen' })); await holdList(page);
  await page.evaluate(async () => { const f = window.fixture; f.recipes.pop(); await f.card.load(); f.release(); await f.slow; });
  await expect(card).not.toContainText('Never seen'); await expect(card.locator('[data-recipe]')).toHaveCount(1);
});

test('a recipe read late or not at all never shows old words', async ({ page }) => {
  const card = await mount(page, [recipe()]); await page.evaluate(() => { const f = window.fixture; f.holdWhole = new Promise(r => { f.releaseWhole = r; }); });
  await press(row(card), 'Open'); await expect(row(card)).toContainText('Loading…');
  await remote(page, `r.steps[0].text = 'Slice'; r.revision++; f.holdWhole = null;`); await page.evaluate(() => window.fixture.card.load()); await page.evaluate(() => window.fixture.releaseWhole());
  await expect(row(card).locator('ol li').first()).toHaveText('Slice');                               // the late reply was for the older revision, so it is read again
  await remote(page, 'f.failWhole = true; r.revision++;'); await page.evaluate(() => window.fixture.card.load()); await expect(row(card)).toContainText('couldn’t be loaded'); await expect(row(card)).not.toContainText('Slice');
  await remote(page, 'f.failWhole = false;'); await press(row(card), 'Try again'); await expect(row(card)).toContainText('Slice');
});

test('a list that fails says so, unless something newer is shown', async ({ page }) => {
  const card = await mount(page, [recipe()]); const drop = () => page.evaluate(async () => { window.fixture.drop(new Error('PRIVATE_CORE_DETAIL')); await window.fixture.slow; });
  await holdList(page); await press(row(card), 'Start cooking'); await expect(nowBox(card)).toContainText('Step 1 of 3'); await drop(); await expect(card).not.toContainText('unavailable'); await expect(nowBox(card)).toContainText('Step 1 of 3');
  await holdList(page); await drop(); await expect(card).toContainText('Recipes are unavailable.'); await expect(card).not.toContainText('PRIVATE_CORE_DETAIL');
});

test('nothing can be typed into a recipe while it is being saved', async ({ page }) => {
  const card = await mount(page, [recipe()]), name = card.getByLabel('Recipe name'); const parts = 'form input, form textarea, form fieldset button';
  const locked = async on => { for (const part of await card.locator(parts).all()) await (on ? expect(part).toBeDisabled() : expect(part).toBeEnabled()); };
  await fill(card, 'New one', 'One', 'Two'); await holdSave(page); await press(card, 'Save recipe'); await locked(true); await expect(name).toHaveValue('New one'); await release(page); await expect(card).toContainText('New one saved.'); await locked(false); await expect(name).toHaveValue('');
  await page.evaluate(() => window.fixture.fail.push({ status: 400, message: 'Not valid.' })); await fill(card, 'Kept', 'One', 'Two'); await holdSave(page); await press(card, 'Save recipe'); await locked(true); await release(page);
  await expect.poll(() => page.evaluate(() => window.fixture.notices)).toEqual(['Not valid.']); await locked(false); await expect(name).toHaveValue('Kept'); await expect(step(card, 2)).toHaveValue('Two');
});

test('a save that finishes late leaves another draft alone', async ({ page }) => {
  const card = await mount(page, [recipe()]), name = card.getByLabel('Recipe name'); await press(row(card), 'Open'); await expect(row(card)).toContainText('2 onions');
  await fill(card, 'First'); await holdSave(page); await press(card, 'Save recipe'); await press(row(card), 'Edit'); await name.fill('Typed later'); await release(page); await expect(card).toContainText('First saved.');
  await expect(name).toHaveValue('Typed later'); await expect(card.getByRole('heading', { name: 'Edit Soup' })).toBeVisible(); expect((await sent(page, 'PUT')).length).toBe(0);
  // The card is cleared, as by disconnecting or erasing, and used again: the old reply changes nothing, not even the new save's lock.
  await holdSave(page); await press(card, 'Save recipe'); await page.evaluate(async () => { const f = window.fixture; f.releaseOld = f.releaseSave; f.holdSave = null; f.card.clear(); f.recipes = []; await f.card.load(); });
  await expect(name).toHaveValue(''); await expect(name).toBeEnabled(); await fill(card, 'After'); await holdSave(page); await press(card, 'Save recipe'); await page.evaluate(() => window.fixture.releaseOld()); await page.evaluate(() => new Promise(r => setTimeout(r)));
  await expect(name).toBeDisabled(); await expect(card.getByRole('button', { name: 'Save recipe' })).toBeDisabled(); await expect(card).not.toContainText('Typed later'); await release(page); await expect(card).toContainText('After saved.');
});

test('the safety notes can fail without hiding the recipes, and clear removes everything', async ({ page }) => {
  const card = await mount(page, [recipe({ title: 'PRIVATE_TITLE', cooking: cooking(1) })]); await expect(card).toContainText('Cook it through. Source: Agency, checked 17 December 2026'); await expect(nowBox(card)).toContainText('Chop');
  await fill(card, 'PRIVATE_DRAFT'); await holdList(page); expect(await page.evaluate(async () => { const f = window.fixture; f.card.clear(); f.release(); await f.slow; return document.getElementById('recipes').textContent; })).toBe('');
  await page.evaluate(async () => { window.fixture.recipes = []; await window.fixture.card.load(); }); await expect(card).toContainText('No recipes yet.'); await expect(card).not.toContainText('PRIVATE'); await expect(card.getByLabel('Recipe name')).toHaveValue('');
  const other = await page.context().newPage(); await other.goto('/');
  await mount(other, [recipe()]); await other.evaluate(async () => {
    const { initRecipes } = await import('/recipes.js'); document.getElementById('recipes').remove(); const node = (t, x = '', c = '') => { const e = document.createElement(t); e.textContent = x; e.className = c; return e; };
    const button = (x, a) => { const e = node('button', x); e.type = 'button'; e.addEventListener('click', a); return e; };
    await initRecipes({ node, button, notice() {}, api: async path => { if (path.endsWith('/safety')) throw new Error('PRIVATE_CORE_DETAIL'); return []; } }).load();
  });
  const second = other.locator('#recipes'); await expect(second).toContainText('The food safety notes couldn’t be loaded.'); await expect(second).toContainText('doesn’t detect allergens'); await expect(second).toContainText('No recipes yet.'); await expect(second).not.toContainText('PRIVATE_CORE_DETAIL');
});
