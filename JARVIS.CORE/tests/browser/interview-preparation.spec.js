const { test, expect } = require('@playwright/test');
const { randomUUID } = require('crypto');

// ADR 0090 slice 2: the interview date on an application, and the block that shows the nearest interview and the stories to strengthen.
const headers = { 'X-Jarvis-Key': 'browser-test-only-key' };
const VIEW = '**/api/career/interview-preparation';

async function application(page) {
  const now = new Date();
  const goal = await page.request.post('/api/goals', { headers, data: { requestId: randomUUID(), expectedRevision: null, title: 'Career ' + randomUUID().slice(0, 8),
    brief: 'Find a backend role', workflow: 'career-plan', allowCloudProcessing: true,
    nextReviewAt: new Date(now.getTime() + 86400000).toISOString(), deadline: new Date(now.getTime() + 30 * 86400000).toISOString(), status: 'Paused' } });
  expect(goal.ok(), await goal.text()).toBeTruthy();
  const company = 'Interview Co ' + randomUUID().slice(0, 8);
  const made = await page.request.post('/api/career/applications', { headers, data: { requestId: randomUUID(), goalId: (await goal.json()).id, company, role: 'Engineer', status: 'applied' } });
  expect(made.ok(), await made.text()).toBeTruthy();
  return { company, id: (await made.json()).id };
}

async function open(page) {
  await page.goto('/'); await page.getByLabel('API key', { exact: true }).fill(headers['X-Jarvis-Key']);
  await page.getByRole('button', { name: 'Connect', exact: true }).click();
  await page.getByRole('button', { name: 'Job applications', exact: true }).click();
  const panel = page.locator('[data-panel=careers]');
  return { panel, block: panel.locator('[data-interview-preparation]') };
}

test('the owner sets, keeps and clears an interview date', async ({ page }) => {
  const { company, id } = await application(page);
  const sent = [];
  page.on('request', r => { if (r.url().endsWith(`/applications/${id}/interview-date`)) sent.push(r.postDataJSON()); });
  const { panel, block } = await open(page);
  const card = panel.locator(`[data-application="${id}"]`);
  await expect(card).toBeVisible();

  await card.getByRole('button', { name: 'Save interview date', exact: true }).click();                     // nothing chosen: nothing sent
  await expect(page.locator('#notice')).toContainText('Choose an interview date first.');
  expect(sent).toEqual([]);

  const date = new Date(Date.now() + 2 * 86400000).toISOString().slice(0, 10);
  await card.getByLabel(`Interview date for ${company}`, { exact: true }).fill(date);
  await card.getByRole('button', { name: 'Save interview date', exact: true }).click();
  await expect(card).toContainText(`Interview ${date}`);
  await expect(block).toContainText(`${company} · Engineer`);

  await card.getByLabel(`Follow-up for ${company}`, { exact: true }).fill(date);                            // an ordinary edit keeps it
  await card.getByRole('button', { name: 'Save follow-up', exact: true }).click();
  await expect(card).toContainText(`Next follow-up ${date}`); await expect(card).toContainText(`Interview ${date}`);

  await card.getByRole('button', { name: 'Move to withdrawn', exact: true }).click();                       // closed: not used, can only be cleared
  await expect(panel.locator('[data-column="closed"]').locator(`[data-application="${id}"]`)).toHaveCount(1);
  await expect(block).not.toContainText(company);
  await expect(card.getByRole('button', { name: 'Save interview date', exact: true })).toHaveCount(0);
  await card.getByRole('button', { name: 'Clear interview date', exact: true }).click();
  await expect(card).not.toContainText(`Interview ${date}`);
  await expect(card.getByRole('button', { name: 'Clear interview date', exact: true })).toHaveCount(0);
  expect(sent).toEqual([{ expectedRevision: 1, interviewOn: date }, { expectedRevision: 4, interviewOn: null }]);
});

test('stories to strengthen are shown as text and open in the Story Bank', async ({ page }) => {
  const title = '<img src=x onerror=alert(1)> ' + randomUUID().slice(0, 8), gone = randomUUID();
  const saved = await page.request.post('/api/stories', { headers, data: { requestId: randomUUID(), content: { title, companyProject: 'Acme', serviceFeature: 'Ledger' } } });
  expect(saved.ok(), await saved.text()).toBeTruthy();
  const story = await saved.json();
  await page.route(VIEW, route => route.fulfill({ json: { windowDays: 7, moreInterviews: 1, moreStories: 4, message: '6 stories to strengthen before the interview.',
    scoreMeaning: 'The score shows how complete the written story is.',
    interview: { applicationId: randomUUID(), company: '<b>Bold Co</b>', role: '<i>Engineer</i>', interviewOn: '2027-01-02', daysLeft: 1 },
    stories: [{ storyId: story.id, title, score: 6, level: 'draft', followUp: '<u>What was the situation?</u>' },
      { storyId: gone, title: 'Deleted since', score: 50, level: 'usable', followUp: null }] } }));
  const { panel, block } = await open(page);
  await expect(block).toContainText('<b>Bold Co</b> · <i>Engineer</i> · tomorrow (2027-01-02)');
  await expect(block).toContainText('1 more in the next 7 days.'); await expect(block).toContainText('4 more to strengthen');
  await expect(block).toContainText('<u>What was the situation?</u>'); await expect(block).toContainText('how complete the written story is');
  await expect(block.locator('img, b, i, u')).toHaveCount(0);

  await block.locator(`[data-strengthen="${story.id}"]`).getByRole('button').click();
  const stories = page.locator('[data-panel=stories]');
  await expect(stories).toBeVisible(); await expect(stories.getByLabel('Title', { exact: true })).toHaveValue(title);
  await expect(stories.getByRole('button', { name: 'Save changes · v1', exact: true })).toBeVisible();

  // A story deleted since the block was read: said so, and the editor keeps what it had.
  await page.getByRole('button', { name: 'Job applications', exact: true }).click(); await expect(panel).toBeVisible();
  await block.locator(`[data-strengthen="${gone}"]`).getByRole('button').click();
  await expect(page.locator('#notice')).toContainText('no longer in your Story Bank');
  await expect(stories.getByLabel('Title', { exact: true })).toHaveValue(title);
});

test('a failed read says unavailable, never that there is no interview', async ({ page }) => {
  const { id } = await application(page);
  await page.route(VIEW, route => route.fulfill({ status: 500, json: { error: 'Broken' } }));
  const { panel, block } = await open(page);
  await expect(block).toContainText('unavailable'); await expect(block).not.toContainText('No interview');
  await expect(panel.locator(`[data-application="${id}"]`)).toBeVisible();                                  // the board still loads
});

// E396-1 and E396-2: an answer that arrives late must not replace what the owner did after asking.
// Dates well outside the seven-day window, so what these tests leave behind never becomes another test's nearest interview.
const day = n => new Date(Date.now() + (n + 30) * 86400000).toISOString().slice(0, 10);

// Holds the next matching request after arm(): before Core sees it, or after Core has answered but before the page hears.
async function holder(page, matches, afterCore = false) {
  let armed = false, held = false, release, gate;
  await page.route(url => url.pathname.startsWith('/api/'), async route => {
    if (!armed || !matches(route.request())) return route.fallback();
    armed = false;
    if (afterCore) { const response = await route.fetch(); held = true; await gate; return route.fulfill({ response }); }
    held = true; await gate; return route.fallback();
  });
  return { arm() { held = false; gate = new Promise(r => { release = r; }); armed = true; }, held: () => held, release: () => release() };
}
const path = request => new URL(request.url()).pathname;

test('a date typed while an earlier save is still answering stays as an unsaved draft', async ({ page }) => {
  const { company, id } = await application(page), other = await application(page);
  const sent = [];
  page.on('request', r => { if (r.url().endsWith(`/applications/${id}/interview-date`)) sent.push(r.postDataJSON()); });
  const save = await holder(page, r => r.method() === 'POST' && path(r).endsWith(`/applications/${id}/interview-date`), true);
  const { panel } = await open(page);
  const card = panel.locator(`[data-application="${id}"]`), input = card.getByLabel(`Interview date for ${company}`, { exact: true });
  const otherInput = panel.locator(`[data-application="${other.id}"]`).getByLabel(`Interview date for ${other.company}`, { exact: true });
  await expect(card).toBeVisible();
  await otherInput.fill(day(5));                                                                           // another row, typed and not saved

  await input.fill(day(2)); save.arm();
  await card.getByRole('button', { name: 'Save interview date', exact: true }).click();
  await expect.poll(save.held).toBe(true);
  await input.fill(day(3));                                                                                // newer than what was sent
  save.release();
  await expect(card).toContainText(`Interview ${day(2)}`);                                                 // the first save landed and the board was redrawn
  await expect(input).toHaveValue(day(3)); await expect(input).toHaveAttribute('data-unsaved', '');
  await expect(otherInput).toHaveValue(day(5));
  expect(sent).toEqual([{ expectedRevision: 1, interviewOn: day(2) }]);                                    // the draft was not sent by itself

  await card.getByRole('button', { name: 'Save interview date', exact: true }).click();                    // saved against the current revision
  await expect(card).toContainText(`Interview ${day(3)}`);
  await expect(input).not.toHaveAttribute('data-unsaved', '');
  expect(sent[1]).toEqual({ expectedRevision: 2, interviewOn: day(3) });
  await expect(otherInput).toHaveValue(day(5));
});

test('a date typed while the board is being read again is kept, and the follow-up date too', async ({ page }) => {
  const { company, id } = await application(page);
  const read = await holder(page, r => r.method() === 'GET' && path(r) === '/api/career/applications', true);
  const { panel } = await open(page);
  const card = panel.locator(`[data-application="${id}"]`);
  const interview = card.getByLabel(`Interview date for ${company}`, { exact: true }), followUp = card.getByLabel(`Follow-up for ${company}`, { exact: true });
  await expect(card).toBeVisible();

  await interview.fill(day(2)); read.arm();
  await card.getByRole('button', { name: 'Save interview date', exact: true }).click();
  await expect.poll(read.held).toBe(true);                                                                 // saved; the new board is on its way
  await interview.fill(day(4)); await followUp.fill(day(1));
  read.release();
  await expect(card).toContainText(`Interview ${day(2)}`);
  await expect(interview).toHaveValue(day(4)); await expect(followUp).toHaveValue(day(1));

  await followUp.fill(day(6)); read.arm();                                                                 // the same for a follow-up save
  await card.getByRole('button', { name: 'Save follow-up', exact: true }).click();
  await expect.poll(read.held).toBe(true);
  await followUp.fill(day(7));
  read.release();
  await expect(card).toContainText(`Next follow-up ${day(6)}`);
  await expect(followUp).toHaveValue(day(7)); await expect(interview).toHaveValue(day(4));
});

test('a refused save keeps the draft, a deleted application does not come back, and disconnecting forgets drafts', async ({ page }) => {
  const { company, id } = await application(page), gone = await application(page);
  const { panel } = await open(page);
  const tab = page.getByRole('button', { name: 'Job applications', exact: true });
  const card = panel.locator(`[data-application="${id}"]`), input = card.getByLabel(`Interview date for ${company}`, { exact: true });
  const goneCard = panel.locator(`[data-application="${gone.id}"]`);
  await expect(card).toBeVisible(); await expect(goneCard).toBeVisible();

  // Changed somewhere else since this board was drawn: Core refuses the old revision, and the typed date stays.
  expect((await page.request.post(`/api/career/applications/${id}/status`, { headers, data: { expectedRevision: 1, status: 'screening' } })).ok()).toBeTruthy();
  await input.fill(day(2));
  await card.getByRole('button', { name: 'Save interview date', exact: true }).click();
  await expect(page.locator('#notice')).not.toBeEmpty();
  await expect(input).toHaveValue(day(2)); await expect(card).not.toContainText(`Interview ${day(2)}`);

  // Deleted somewhere else with a draft typed on it: the next read removes the row and its draft.
  await goneCard.getByLabel(`Interview date for ${gone.company}`, { exact: true }).fill(day(3));
  expect((await page.request.delete(`/api/career/applications/${gone.id}?expectedRevision=1`, { headers })).ok()).toBeTruthy();
  await tab.click();
  await expect(goneCard).toHaveCount(0);
  await expect(input).toHaveValue(day(2));                                                                 // the other draft survives that read
  await card.getByRole('button', { name: 'Save interview date', exact: true }).click();                    // and now saves against the current revision
  await expect(card).toContainText(`Interview ${day(2)}`);

  // A draft belongs to the connection it was typed on.
  await input.fill(day(4));
  await page.getByRole('button', { name: 'Connections', exact: true }).click(); await page.getByRole('button', { name: 'Disconnect this tab', exact: true }).click();
  await page.getByLabel('API key', { exact: true }).fill(headers['X-Jarvis-Key']); await page.getByRole('button', { name: 'Connect', exact: true }).click();
  await tab.click();
  await expect(card).toContainText(`Interview ${day(2)}`); await expect(input).toHaveValue(day(2));
});

// E396-1 R2: typing the date the board still shows, while a save of another date is unanswered, is a newer wish and not "no change".
for (const field of ['interview', 'follow-up'])
  for (const refresh of [false, true])
    test(`going back to the shown ${field} date while a save is unanswered stays a draft${refresh ? ', through a refresh' : ''}`, async ({ page }) => {
      const { company, id } = await application(page);
      const interview = field === 'interview', saveName = interview ? 'Save interview date' : 'Save follow-up', shown = interview ? 'Interview' : 'Next follow-up';
      const isSave = r => interview ? r.method() === 'POST' && path(r).endsWith(`/applications/${id}/interview-date`) : r.method() === 'PUT' && path(r).endsWith(`/applications/${id}`);
      const sent = [];
      page.on('request', r => { if (isSave(r)) sent.push(r.postDataJSON()); });
      const save = await holder(page, isSave, !refresh);                                                   // with a refresh: held before Core has it
      const { panel } = await open(page);
      const tab = page.getByRole('button', { name: 'Job applications', exact: true });
      const card = panel.locator(`[data-application="${id}"]`), input = card.getByLabel(`${interview ? 'Interview date' : 'Follow-up'} for ${company}`, { exact: true });
      const a = day(2), b = day(3), value = body => interview ? body.interviewOn : body.nextFollowUp;
      await expect(card).toBeVisible();
      await input.fill(a); await card.getByRole('button', { name: saveName, exact: true }).click();
      await expect(card).toContainText(`${shown} ${a}`); await expect(input).not.toHaveAttribute('data-unsaved', '');

      await input.fill(b); save.arm();
      await card.getByRole('button', { name: saveName, exact: true }).click();
      await expect.poll(save.held).toBe(true);
      await input.fill(a);                                                                                 // back to what the row shows
      if (refresh) {                                                                                       // Core still says A: that read must not retire the draft
        const read = page.waitForResponse(r => new URL(r.url()).pathname === '/api/career/applications' && r.request().method() === 'GET');
        await tab.click(); await read; await page.waitForTimeout(200);
        await expect(card).toContainText(`${shown} ${a}`); await expect(input).toHaveAttribute('data-unsaved', '');
      }
      save.release();
      await expect(card).toContainText(`${shown} ${b}`);                                                   // B was saved
      await expect(input).toHaveValue(a); await expect(input).toHaveAttribute('data-unsaved', '');         // and A is still the owner's draft
      expect(sent.map(value)).toEqual([a, b]);

      await card.getByRole('button', { name: saveName, exact: true }).click();                             // an explicit save, at the current revision
      await expect(card).toContainText(`${shown} ${a}`); await expect(input).not.toHaveAttribute('data-unsaved', '');
      expect(sent.map(value)).toEqual([a, b, a]); expect(sent[2].expectedRevision).toBe(3);
    });

// E396-1 R3: two saves overlap across a refresh. The first save's answer must not take a newer draft that happens to hold the same date.
for (const field of ['interview', 'follow-up'])
  test(`an older ${field} save's answer never takes a newer draft of the same date`, async ({ page }) => {
    const { company, id } = await application(page);
    const interview = field === 'interview', saveName = interview ? 'Save interview date' : 'Save follow-up', shown = interview ? 'Interview' : 'Next follow-up';
    const isSave = r => interview ? r.method() === 'POST' && path(r).endsWith(`/applications/${id}/interview-date`) : r.method() === 'PUT' && path(r).endsWith(`/applications/${id}`);
    const sent = [];
    page.on('request', r => { if (isSave(r)) sent.push(r.postDataJSON()); });
    const first = await holder(page, isSave, true), second = await holder(page, isSave, true);            // each held after Core has stored it
    const { panel } = await open(page);
    const tab = page.getByRole('button', { name: 'Job applications', exact: true });
    const card = panel.locator(`[data-application="${id}"]`), input = card.getByLabel(`${interview ? 'Interview date' : 'Follow-up'} for ${company}`, { exact: true });
    const save = card.getByRole('button', { name: saveName, exact: true });
    const a = day(2), b = day(3), value = body => interview ? body.interviewOn : body.nextFollowUp;
    await expect(card).toBeVisible();
    await input.fill(a); await save.click(); await expect(card).toContainText(`${shown} ${a}`);           // saved A, revision 2

    await input.fill(b); first.arm(); await save.click(); await expect.poll(first.held).toBe(true);        // Core has B at revision 3; no answer yet
    await tab.click(); await expect(card).toContainText(`${shown} ${b}`);                                  // a refresh redraws the row and its Save button
    await input.fill(a); second.arm(); await save.click(); await expect.poll(second.held).toBe(true);      // Core has A at revision 4; no answer yet
    await input.fill(b);                                                                                   // the newest wish, not saved

    first.release();
    await expect(card).toContainText(`${shown} ${a}`);                                                     // the first answer arrived and the board was read again
    await expect(input).toHaveValue(b); await expect(input).toHaveAttribute('data-unsaved', '');
    second.release(); await page.waitForTimeout(400);
    await expect(card).toContainText(`${shown} ${a}`);
    await expect(input).toHaveValue(b); await expect(input).toHaveAttribute('data-unsaved', '');
    expect(sent.map(s => [s.expectedRevision, value(s)])).toEqual([[1, a], [2, b], [3, a]]);               // nothing was sent by itself

    await save.click();
    await expect(card).toContainText(`${shown} ${b}`); await expect(input).not.toHaveAttribute('data-unsaved', '');
    expect([sent[3].expectedRevision, value(sent[3])]).toEqual([4, b]);
  });

test('with nothing unanswered, a field typed back to the saved date is not a draft after the next read', async ({ page }) => {
  const { company, id } = await application(page);
  const { panel } = await open(page);
  const card = panel.locator(`[data-application="${id}"]`), input = card.getByLabel(`Interview date for ${company}`, { exact: true });
  await expect(card).toBeVisible();
  await input.fill(day(2)); await expect(input).toHaveAttribute('data-unsaved', '');
  await input.fill('');
  await page.getByRole('button', { name: 'Job applications', exact: true }).click();
  await expect(input).not.toHaveAttribute('data-unsaved', ''); await expect(input).toHaveValue('');
});

async function twoStories(page) {
  const make = async () => {
    const title = 'Story ' + randomUUID().slice(0, 8);
    const saved = await page.request.post('/api/stories', { headers, data: { requestId: randomUUID(), content: { title, companyProject: 'Acme', serviceFeature: 'Ledger' } } });
    expect(saved.ok(), await saved.text()).toBeTruthy();
    return { title, id: (await saved.json()).id };
  };
  const asked = await make(), second = await make();
  await page.route(VIEW, route => route.fulfill({ json: { windowDays: 7, moreInterviews: 0, moreStories: 0, message: '1 story to strengthen before the interview.',
    scoreMeaning: 'The score shows how complete the written story is.',
    interview: { applicationId: randomUUID(), company: 'Late Co', role: 'Engineer', interviewOn: '2027-01-02', daysLeft: 1 },
    stories: [{ storyId: asked.id, title: asked.title, score: 6, level: 'draft', followUp: null }] } }));
  return { asked, second };
}

for (const slow of ['/api/stories', '/api/stories/readiness'])
  test(`a story opened from the block never replaces a newer draft when ${slow} answers late`, async ({ page }) => {
    const { asked } = await twoStories(page);
    const read = await holder(page, r => r.method() === 'GET' && path(r) === slow, true);
    const writes = [];
    page.on('request', r => { if (/\/api\/stories(\/|$)/.test(path(r)) && r.method() !== 'GET') writes.push([r.method(), path(r)]); });
    const { block } = await open(page);
    const stories = page.locator('[data-panel=stories]'), title = stories.getByLabel('Title', { exact: true });

    read.arm();
    await block.locator(`[data-strengthen="${asked.id}"]`).getByRole('button').click();
    await expect(stories).toBeVisible(); await expect.poll(read.held).toBe(true);
    await stories.getByRole('button', { name: 'New story / clear editor', exact: true }).click();
    const mine = 'Typed while waiting ' + randomUUID().slice(0, 8);
    await title.fill(mine);
    read.release();
    await expect(stories.locator('.list h3').filter({ hasText: asked.title })).toHaveCount(1);             // the late list did arrive
    await expect(title).toHaveValue(mine);
    await expect(stories.getByRole('button', { name: 'Save real story', exact: true })).toBeVisible();

    await stories.getByLabel('Company / project', { exact: true }).fill('Acme');
    await stories.getByLabel('Exact service / feature', { exact: true }).fill('Ledger');
    await stories.getByRole('button', { name: 'Save real story', exact: true }).click();
    await expect(page.locator('#notice')).toContainText('Real story saved.');
    expect(writes).toEqual([['POST', '/api/stories']]);                                                    // a new story, never an update of the one asked for
    const kept = await (await page.request.get(`/api/stories`, { headers })).json();
    expect(kept.find(s => s.id === asked.id).content.title).toBe(asked.title);
  });

test('typing alone, or choosing another story, also wins over a story asked for earlier', async ({ page }) => {
  const { asked, second } = await twoStories(page);
  const read = await holder(page, r => r.method() === 'GET' && path(r) === '/api/stories/readiness', true);
  const { block } = await open(page);
  const tab = page.getByRole('button', { name: 'Job applications', exact: true });
  const stories = page.locator('[data-panel=stories]'), title = stories.getByLabel('Title', { exact: true });
  const ask = async () => { read.arm(); await block.locator(`[data-strengthen="${asked.id}"]`).getByRole('button').click(); await expect(stories).toBeVisible(); await expect.poll(read.held).toBe(true); };

  await block.locator(`[data-strengthen="${asked.id}"]`).getByRole('button').click();                      // the shortcut itself still works
  await expect(title).toHaveValue(asked.title);

  await tab.click(); await ask();
  await stories.locator('.list-item').filter({ hasText: second.title }).getByRole('button', { name: 'Edit story', exact: true }).click();
  read.release();
  await expect(stories.locator('.list h3').filter({ hasText: asked.title })).toHaveCount(1); await page.waitForTimeout(300);
  await expect(title).toHaveValue(second.title);

  await tab.click(); await ask();                                                                          // typing, without clearing first
  const typed = 'Changed by hand ' + randomUUID().slice(0, 8);
  await title.fill(typed);
  read.release(); await page.waitForTimeout(300);
  await expect(title).toHaveValue(typed);
  await expect(stories.getByRole('button', { name: 'Save changes · v1', exact: true })).toBeVisible();     // still the story chosen here
});
