const { test, expect } = require('@playwright/test');
const { randomUUID } = require('node:crypto');

// ADR 0086 slice 3: the household routines card. The first test uses the real Core; the rest use a fixture API to control the order and
// the failures.
const headers = { 'X-Jarvis-Key': 'browser-test-only-key' };
const WEEK = ['Sunday', 'Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday'];

test('the owner writes, ticks, edits and deletes a routine', async ({ page }) => {
  const name = 'Reset ' + randomUUID(); page.on('dialog', dialog => dialog.accept());
  await page.goto('/'); await page.getByLabel('API key', { exact: true }).fill('browser-test-only-key');
  await page.getByRole('button', { name: 'Connect', exact: true }).click();
  await page.getByRole('button', { name: 'Daily briefing', exact: true }).click();
  const card = page.locator('#routines'); await expect(card).toContainText('It never turns anything on or off.');
  await expect(card.getByLabel('Remind me when it is due')).not.toBeChecked(); await expect(card.getByLabel('Allow voice to read this routine')).not.toBeChecked();
  await card.getByLabel('Routine name').fill(name); await card.getByLabel('Steps, one on each line').fill('Start the laundry\n\n <b>Change</b> the bedding \n');
  await card.getByRole('button', { name: 'Save routine', exact: true }).click(); await expect(card).toContainText('choose at least one day');
  for (const day of WEEK) await card.getByLabel(day, { exact: true }).check();
  await card.getByLabel('Time', { exact: true }).fill('07:30'); await card.getByRole('button', { name: 'Save routine', exact: true }).click();
  const row = card.locator('[data-routine]').filter({ has: page.getByText(name, { exact: true }) });
  await expect(row).toContainText('Due today · Every day at 07:30'); await expect(row).toContainText('0 of 2 done today');
  await expect(card.getByLabel('Routine name')).toHaveValue('');
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBeTruthy();

  // Ticks are saved by Core and keep the keyboard on the step.
  const first = row.getByLabel('Start the laundry'), second = row.getByLabel('<b>Change</b> the bedding');
  await first.check(); await expect(row).toContainText('1 of 2 done today'); await expect(first).toBeFocused();
  await second.check(); await expect(row).toContainText('Done today'); await second.uncheck(); await expect(row).toContainText('1 of 2 done today');

  // A change made elsewhere moves the revision. A tick still goes through, and keeps the other change.
  const saved = (await (await page.request.get('/api/household/routines', { headers })).json()).find(r => r.title === name);
  expect((await page.request.post(`/api/household/routines/${saved.id}/ticks`, { headers, data: { expectedRevision: saved.revision, step: 2, done: true, date: saved.today } })).ok()).toBeTruthy();
  await first.uncheck(); await expect(row).toContainText('1 of 2 done today'); await expect(second).toBeChecked();

  // An edit starts from what is stored, the voice consent included, and can take the consent back.
  const current = (await (await page.request.get('/api/household/routines', { headers })).json()).find(r => r.id === saved.id);
  const { title, steps, days, time, timeZone, reminder, enabled } = current;
  expect((await page.request.put(`/api/household/routines/${saved.id}`, { headers, data: { expectedRevision: current.revision, routine: { title, steps, days, time, timeZone, reminder, enabled, voiceAllowed: true } } })).ok()).toBeTruthy();
  await page.getByRole('button', { name: 'Conversations', exact: true }).click(); await page.getByRole('button', { name: 'Daily briefing', exact: true }).click();
  await row.getByRole('button', { name: 'Edit', exact: true }).click(); await expect(card.getByLabel('Steps, one on each line')).toHaveValue('Start the laundry\n<b>Change</b> the bedding');
  await expect(card.getByLabel('Allow voice to read this routine')).toBeChecked(); await expect(row).toContainText('Voice can read it');
  await card.getByLabel('Remind me when it is due').check(); await card.getByRole('button', { name: 'Save routine', exact: true }).click();
  await expect(row).toContainText('Reminder on'); await expect(second).toBeChecked();                  // the steps are the same, so the ticks stay
  expect((await (await page.request.get('/api/household/routines', { headers })).json()).find(r => r.id === saved.id)).toMatchObject({ voiceAllowed: true, reminder: true });
  await row.getByRole('button', { name: 'Edit', exact: true }).click(); await card.getByLabel('Allow voice to read this routine').uncheck(); await card.getByRole('button', { name: 'Save routine', exact: true }).click();
  await expect(row).not.toContainText('Voice can read it');
  expect((await (await page.request.get('/api/household/routines', { headers })).json()).find(r => r.id === saved.id)).toMatchObject({ voiceAllowed: false, reminder: true });

  await row.getByRole('button', { name: 'Delete', exact: true }).click(); await expect(row).toHaveCount(0); await expect(card).toContainText('Routine deleted.');
  await page.evaluate(() => document.getElementById('disconnect').click()); await expect(card).toHaveText('');
});

// A small stand-in for Core: revisions, 409s, held replies and a log of what was sent.
async function mount(page, routines) {
  await page.goto('/');
  await page.evaluate(async routines => {
    const { initRoutines } = await import('/routines.js');
    document.body.replaceChildren(); const panel = document.createElement('section'); panel.dataset.panel = 'briefing'; document.body.append(panel);
    const node = (tag, text = '', css = '') => { const e = document.createElement(tag); e.textContent = text; e.className = css; return e; };
    const button = (text, action) => { const e = node('button', text); e.type = 'button'; e.addEventListener('click', action); return e; };
    const f = window.fixture = { routines, sent: [], notices: [], fail: [], hold: null };
    const refuse = (status, message = 'PRIVATE_CORE_DETAIL') => { const e = new Error(message); if (status) e.status = status; throw e; };
    const api = async (path, body, method) => {
      const verb = method || (body === undefined ? 'GET' : 'POST'); f.sent.push({ path, body: structuredClone(body), verb });
      if (verb === 'GET') { const snapshot = structuredClone(f.routines); if (f.hold) await f.hold; return snapshot; }
      if (f.holdSave) await f.holdSave;
      const failure = f.fail.shift(); if (failure) { failure.before?.(f); if (!failure.after) refuse(failure.status, failure.message); }
      if (path === '/household/routines') {
        let made = f.routines.find(r => r.requestId === body.requestId);
        if (!made) { made = { ...body.routine, id: crypto.randomUUID(), requestId: body.requestId, today: '2026-12-17', dueToday: true, tickedToday: [], doneToday: false, revision: 1 }; f.routines.push(made); }
        if (failure) refuse(failure.status, failure.message);
        return structuredClone(made);
      }
      const id = path.split('/')[3].split('?')[0], r = f.routines.find(x => x.id === id); if (!r) refuse(404);
      if (Number(body?.expectedRevision ?? new URLSearchParams(path.split('?')[1]).get('expectedRevision')) !== r.revision) refuse(409);
      if (verb === 'DELETE') { f.routines.splice(f.routines.indexOf(r), 1); return {}; }
      if (path.endsWith('/ticks')) {
        if (body.date !== r.today) refuse(409);
        r.tickedToday = [...r.tickedToday.filter(s => s !== body.step), ...(body.done ? [body.step] : [])].sort(); r.doneToday = r.tickedToday.length === r.steps.length;
      } else Object.assign(r, body.routine);
      r.revision++; return structuredClone(r);
    };
    f.card = initRoutines({ api, node, button, notice: text => f.notices.push(text) }); await f.card.load();
  }, routines);
  return page.locator('#routines');
}
const routine = (over = {}) => ({ id: '22222222-2222-4222-8222-222222222222', title: 'Sunday reset', steps: ['Laundry', 'Bedding'], days: ['Sunday', 'Thursday'], time: '18:00:00', timeZone: 'Europe/London',
  reminder: false, enabled: true, voiceAllowed: false, today: '2026-12-17', dueToday: true, tickedToday: [], doneToday: false, revision: 3, ...over });
const sent = (page, verb) => page.evaluate(v => window.fixture.sent.filter(s => s.verb === v), verb);

test('a tick is repeated only when just the revision has moved', async ({ page }) => {
  const card = await mount(page, [routine()]);
  await page.evaluate(() => { window.fixture.routines[0].revision = 4; });                            // a reminder was added
  await card.getByLabel('Laundry').check(); await expect(card).toContainText('1 of 2 done today');
  expect((await sent(page, 'POST')).map(s => s.body.expectedRevision)).toEqual([3, 4]);
  // The steps changed: the same step number may now be another job, so nothing is ticked.
  await page.evaluate(() => { const r = window.fixture.routines[0]; r.steps = ['Bins', 'Laundry']; r.tickedToday = []; r.revision++; });
  await card.getByLabel('Bedding').click(); await expect(card).toContainText('Check it and tick again.');
  await expect(card.getByLabel('Bins')).not.toBeChecked(); await expect(card.getByLabel('Laundry')).not.toBeChecked(); expect((await sent(page, 'POST')).length).toBe(3);
  // The day changed while the page was open.
  await page.evaluate(() => { const r = window.fixture.routines[0]; r.today = '2026-12-18'; r.revision++; });
  await card.getByLabel('Bins').click(); await expect(card).toContainText('the day has changed'); await expect(card.getByLabel('Bins')).not.toBeChecked();
  await card.getByLabel('Bins').check(); await expect(card).toContainText('1 of 2 done today');
  expect((await sent(page, 'POST')).at(-1).body.date).toBe('2026-12-18');
  await expect(card).not.toContainText('PRIVATE_CORE_DETAIL');
});

test('an edit keeps what was typed when the routine changed somewhere else', async ({ page }) => {
  const card = await mount(page, [routine()]); const save = card.getByRole('button', { name: 'Save routine', exact: true });
  await card.getByRole('button', { name: 'Edit', exact: true }).click(); await card.getByLabel('Routine name').fill('My new name');
  await page.evaluate(() => { window.fixture.routines[0].tickedToday = [1]; window.fixture.routines[0].revision++; });   // only a tick: it goes through
  await save.click(); await expect(card).toContainText('My new name saved.'); await expect(card.getByLabel('Laundry')).toBeChecked();

  await card.getByRole('button', { name: 'Edit', exact: true }).click(); await card.getByLabel('Routine name').fill('Typed here');
  await page.evaluate(() => { window.fixture.routines[0].title = 'Changed there'; window.fixture.routines[0].revision++; });
  await save.click(); await expect(card).toContainText('Your text is still here.'); await expect(card.locator('[data-routine]')).toContainText('Changed there');
  await expect(card.getByLabel('Routine name')).toHaveValue('Typed here');
  await save.click(); await expect(card).toContainText('Typed here saved.'); expect(await page.evaluate(() => window.fixture.routines.map(r => r.title))).toEqual(['Typed here']);

  // Deleted somewhere else: the text can still be saved, as a new routine.
  await card.getByRole('button', { name: 'Edit', exact: true }).click(); await page.evaluate(() => window.fixture.routines.splice(0)); await save.click();
  await expect(card).toContainText('That routine was deleted.'); await expect(card.getByRole('heading', { name: 'New routine' })).toBeVisible();
  await save.click(); await expect(card.locator('[data-routine]')).toHaveCount(1); expect((await sent(page, 'POST')).length).toBe(1);
});

test('a lost reply to a new routine does not add it twice', async ({ page }) => {
  const card = await mount(page, []); const save = card.getByRole('button', { name: 'Save routine', exact: true });
  await card.getByLabel('Routine name').fill('Once'); await card.getByLabel('Steps, one on each line').fill('Only step'); await card.getByLabel('Monday', { exact: true }).check();
  await page.evaluate(() => window.fixture.fail.push({ after: true, message: 'Connection lost.' }));      // saved, but the reply never came
  await save.click(); await expect.poll(() => page.evaluate(() => window.fixture.notices)).toEqual(['Connection lost.']); await expect(card.getByLabel('Routine name')).toHaveValue('Once');
  await save.click(); await expect(card.locator('[data-routine]')).toHaveCount(1);
  const posts = await sent(page, 'POST'); expect(posts.length).toBe(2); expect(posts[1].body.requestId).toBe(posts[0].body.requestId);
  expect(posts[0].body.routine).toMatchObject({ time: '18:00:00', days: ['Monday'], reminder: false, enabled: true, voiceAllowed: false });
  expect(await page.evaluate(() => window.fixture.routines.length)).toBe(1);
});

test('a slow load cannot undo a newer tick, hide a new routine or bring back a deleted one', async ({ page }) => {
  page.on('dialog', dialog => dialog.accept());
  const other = routine({ id: '33333333-3333-4333-8333-333333333333', title: 'Bins', steps: ['Put out'] });
  const card = await mount(page, [routine(), other]);
  await page.evaluate(() => { const f = window.fixture; f.hold = new Promise(r => { f.release = r; }); f.slow = f.card.load(); });
  await card.getByLabel('Laundry').check(); await expect(card).toContainText('1 of 2 done today');
  await card.locator(`[data-routine="${other.id}"]`).getByRole('button', { name: 'Delete' }).click(); await expect(card.locator(`[data-routine="${other.id}"]`)).toHaveCount(0);
  await card.getByLabel('Routine name').fill('Added'); await card.getByLabel('Steps, one on each line').fill('A step'); await card.getByLabel('Friday', { exact: true }).check();
  await card.getByRole('button', { name: 'Save routine', exact: true }).click(); await expect(card).toContainText('Added saved.');
  await page.evaluate(async () => { window.fixture.release(); await window.fixture.slow; });
  await expect(card.getByLabel('Laundry')).toBeChecked(); await expect(card.locator(`[data-routine="${other.id}"]`)).toHaveCount(0);
  await expect(card.locator('[data-routine]')).toHaveCount(2); await expect(card).toContainText('Added');
});

test('an older list cannot bring back a routine deleted in another browser', async ({ page }) => {
  const other = routine({ id: '33333333-3333-4333-8333-333333333333', title: 'Bins', steps: ['Put out'] });
  const card = await mount(page, [routine(), other]); const bins = card.locator(`[data-routine="${other.id}"]`);
  // Holds a list that still has both routines, deletes one remotely, and shows a newer list.
  await page.evaluate(async id => {
    const f = window.fixture; f.hold = new Promise(r => { f.release = r; }); f.slow = f.card.load(); f.hold = null;
    f.routines = f.routines.filter(r => r.id !== id); await f.card.load();
  }, other.id);
  await expect(bins).toHaveCount(0); await page.evaluate(async () => { window.fixture.release(); await window.fixture.slow; });
  await expect(bins).toHaveCount(0); await expect(card.locator('[data-routine]')).toHaveCount(1);
  // The same when this page had never seen the routine: the older list is dropped whole.
  await page.evaluate(async unseen => {
    const f = window.fixture; f.routines.push(unseen); f.hold = new Promise(r => { f.release = r; }); f.slow = f.card.load(); f.hold = null;
    f.routines.pop(); await f.card.load(); f.release(); await f.slow;
  }, { ...other, id: '44444444-4444-4444-8444-444444444444', title: 'Never seen' });
  await expect(card).not.toContainText('Never seen'); await expect(card.locator('[data-routine]')).toHaveCount(1);
  // Core can also read the second request first. Its list still has the routine, but the first one has already shown that it's gone.
  await page.evaluate(async () => {
    const f = window.fixture, hold = () => { let go; f.hold = new Promise(r => { go = r; }); return go; }, before = f.routines;
    const first = hold(); f.routines = []; const a = f.card.load(); const second = hold(); f.routines = before; const b = f.card.load();
    first(); await a; second(); await b;
  });
  await expect(card).toContainText('No routines yet.');
});

test('an older load that fails does not hide a newer list or a newer tick', async ({ page }) => {
  const card = await mount(page, [routine()]);
  const failing = () => page.evaluate(() => { const f = window.fixture; f.hold = new Promise((_, no) => { f.drop = no; }); f.slow = f.card.load(); f.hold = null; });
  const drop = () => page.evaluate(async () => { window.fixture.drop(new Error('PRIVATE_CORE_DETAIL')); await window.fixture.slow; });
  await failing(); await page.evaluate(() => window.fixture.card.load()); await drop();
  await expect(card.getByLabel('Laundry')).toBeVisible(); await expect(card).not.toContainText('unavailable');
  await failing(); await card.getByLabel('Laundry').check(); await expect(card).toContainText('1 of 2 done today'); await drop();
  await expect(card.getByLabel('Laundry')).toBeChecked(); await expect(card).not.toContainText('unavailable');
  await failing(); await drop(); await expect(card).toContainText('Routines are unavailable.');          // nothing newer: say so
});

// Submits the form and holds Core's reply until release().
const saveHeld = async (page, card) => {
  await page.evaluate(() => { const f = window.fixture; f.holdSave = new Promise(r => { f.releaseSave = r; }); });
  await card.getByRole('button', { name: 'Save routine', exact: true }).click(); await expect(card.getByRole('button', { name: 'Save routine', exact: true })).toBeDisabled();
};
const release = page => page.evaluate(() => { const f = window.fixture; f.holdSave = null; f.releaseSave(); });
const fill = async (card, name) => { await card.getByLabel('Routine name').fill(name); await card.getByLabel('Steps, one on each line').fill('A step'); await card.getByLabel('Monday', { exact: true }).check(); };
const locked = async (card, on) => { for (const input of await card.locator('form input, form textarea').all()) await (on ? expect(input).toBeDisabled() : expect(input).toBeEnabled()); };

test('nothing can be typed into a routine while it is being saved', async ({ page }) => {
  const card = await mount(page, [routine()]); const name = card.getByLabel('Routine name');
  await fill(card, 'New one'); await saveHeld(page, card); await locked(card, true); await expect(name).toHaveValue('New one');
  await release(page); await expect(card).toContainText('New one saved.'); await locked(card, false); await expect(name).toHaveValue('');

  const row = card.locator('[data-routine="22222222-2222-4222-8222-222222222222"]');
  await row.getByRole('button', { name: 'Edit' }).click(); await name.fill('Edited'); await saveHeld(page, card); await locked(card, true);
  await release(page); await expect(card).toContainText('Edited saved.'); await locked(card, false); await expect(name).toHaveValue('');

  // A refused save unlocks the same text.
  await page.evaluate(() => window.fixture.fail.push({ status: 400, message: 'Not valid.' })); await fill(card, 'Kept'); await saveHeld(page, card); await release(page);
  await expect.poll(() => page.evaluate(() => window.fixture.notices)).toEqual(['Not valid.']); await locked(card, false); await expect(name).toHaveValue('Kept');
});

test('a save that finishes late leaves another draft alone', async ({ page }) => {
  const other = routine({ id: '33333333-3333-4333-8333-333333333333', title: 'Bins', steps: ['Put out'] });
  const card = await mount(page, [routine(), other]); const name = card.getByLabel('Routine name'); const puts = async () => (await sent(page, 'PUT')).length;
  const edit = id => card.locator(`[data-routine="${id}"]`).getByRole('button', { name: 'Edit' }).click();
  // Another routine is opened while a new one is being saved.
  await fill(card, 'First'); await saveHeld(page, card); await edit(other.id); await locked(card, false); await name.fill('Bins, typed later');
  await release(page); await expect(card).toContainText('First saved.'); await expect(name).toHaveValue('Bins, typed later'); await expect(card.getByRole('heading', { name: 'Edit Bins' })).toBeVisible();
  expect(await puts()).toBe(0);
  // Editing is stopped while the edit is being saved, and a new routine is started.
  await saveHeld(page, card); await card.getByRole('button', { name: 'Stop editing' }).click(); await locked(card, false); await name.fill('Started later');
  await release(page); await expect(card).toContainText('Bins, typed later saved.'); await expect(name).toHaveValue('Started later'); await expect(card.getByRole('heading', { name: 'New routine' })).toBeVisible();
  expect(await puts()).toBe(1); expect((await sent(page, 'POST')).length).toBe(1);
  // The card is cleared, as by disconnecting or erasing, and used again: the old reply changes nothing, not even the new save's lock.
  await fill(card, 'PRIVATE_OLD'); await saveHeld(page, card);
  await page.evaluate(async () => { const f = window.fixture; f.releaseOld = f.releaseSave; f.holdSave = null; f.card.clear(); f.routines = []; await f.card.load(); });
  await locked(card, false); await expect(name).toHaveValue(''); await fill(card, 'After'); await saveHeld(page, card);
  await page.evaluate(() => window.fixture.releaseOld()); await page.evaluate(() => new Promise(r => setTimeout(r)));
  await locked(card, true); await expect(card.getByRole('button', { name: 'Save routine', exact: true })).toBeDisabled(); await expect(card).not.toContainText('PRIVATE_OLD');
  await release(page); await expect(card).toContainText('After saved.'); await locked(card, false);
});

test('clear removes everything, even from a load still running', async ({ page }) => {
  const card = await mount(page, [routine({ title: 'PRIVATE_TITLE' })]);
  await card.getByLabel('Routine name').fill('PRIVATE_DRAFT'); await expect(card).toContainText('PRIVATE_TITLE');
  const after = await page.evaluate(async () => {
    const f = window.fixture; f.hold = new Promise(r => { f.release = r; }); const late = f.card.load(); f.card.clear(); const text = document.getElementById('routines').textContent;
    f.release(); await late; const still = document.getElementById('routines').textContent; f.hold = null; f.routines = []; await f.card.load();
    return { text, still, next: document.getElementById('routines').textContent, draft: document.querySelector('#routines input').value };
  });
  expect(after.text).toBe(''); expect(after.still).toBe(''); expect(after.next).toContain('No routines yet.'); expect(after.next).not.toContain('PRIVATE'); expect(after.draft).toBe('');
});
