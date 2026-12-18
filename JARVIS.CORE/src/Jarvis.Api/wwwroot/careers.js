// Job applications (ADR 0057 §2): the owner's applications under a career goal, grouped by status, with the follow-ups that are due. Core
// owns the status rules, revisions and follow-up dates; this panel shows what Core returns and sends the revision it was showing. The link
// is shown as text and never fetched. Text enters the DOM through textContent only.
// ADR 0090: the nearest interview and the stories to strengthen before it, at the top. Core chooses both; a story opens in the Story Bank.
const COLUMNS = [['interested', 'Interested'], ['applied', 'Applied'], ['screening', 'Screening'], ['interviewing', 'Interviewing'], ['offer', 'Offer'],
  ['closed', 'Closed (rejected or withdrawn)']];
const PIPELINE = ['interested', 'applied', 'screening', 'interviewing', 'offer'];

export function initCareers({ api, node, button, notice, openStory }) {
  const tab = node('button', 'Job applications'); tab.dataset.tab = 'careers'; document.querySelector('nav').append(tab);
  const panel = document.createElement('section'); panel.dataset.panel = 'careers'; panel.hidden = true; document.getElementById('workspace').append(panel);
  const card = node('div', '', 'card'); panel.append(card);
  card.append(node('h2', 'Job applications'), node('p', 'Track each application under one of your career goals. JARVIS never opens the links.'));
  const preparation = node('div', '', 'stack'); preparation.dataset.interviewPreparation = '';
  const due = node('div', '', 'stack'); due.dataset.followUps = '';
  const form = document.createElement('form'); form.className = 'stack';
  const field = (label, type = 'text') => { const input = document.createElement(type === 'select' ? 'select' : 'input'); if (type !== 'select') input.type = type; input.setAttribute('aria-label', label); return input; };
  const goal = field('Career goal', 'select'), company = field('Company'), role = field('Role'), link = field('Job link (https)', 'url'), followUp = field('Next follow-up', 'date');
  form.append(node('h3', 'Add an application'), goal, company, role, link, followUp, button('Add application', event => add(event)));
  const board = node('div', '', 'stack'); board.dataset.board = '';
  card.append(preparation, due, form, board);
  // generation: the connection (bumped by clear); loadSeq: the newest read, so an older overlapping read never redraws the board (CAREERB-1).
  let generation = 0, loadSeq = 0, pending = null;
  // E396-1: a date the owner has typed and not saved, by application and field. Redrawing the board keeps it, and an answer to an
  // earlier save removes it only if it is still the value that was sent. It is never sent without the owner pressing Save.
  // A draft is dropped only by the answer to the save of that very edit, or by a board read that began after the edit, with no change to
  // that application still unanswered, and that shows the same date. An equal date proves nothing by itself: an older save's answer must
  // not take a newer edit of the same date, and the date a row showed when it was typed may be about to change.
  const dateDrafts = new Map(); let unanswered = new Map(), drawing = 0, edits = 0;
  function dateInput(application, name, label, saved) {
    const key = `${application.id}:${name}`, input = document.createElement('input'); input.type = 'date'; input.setAttribute('aria-label', label);
    const kept = dateDrafts.get(key);
    if (kept && kept.value === (saved ?? '') && !unanswered.get(application.id) && kept.read < drawing) dateDrafts.delete(key);
    input.value = dateDrafts.get(key)?.value ?? saved ?? '';
    const mark = () => { if (dateDrafts.has(key)) input.dataset.unsaved = ''; else delete input.dataset.unsaved; }; mark();
    const edited = () => {
      if (dateDrafts.has(key) || input.value !== (saved ?? '') || unanswered.get(application.id)) dateDrafts.set(key, { value: input.value, read: loadSeq, edit: ++edits });
      mark();
    };
    input.addEventListener('input', edited); input.addEventListener('change', edited);
    return input;
  }
  // Called when Save is pressed: remembers which edit is being sent. With no draft there is nothing for the answer to drop.
  const settle = (application, name) => {
    const key = `${application.id}:${name}`, edit = dateDrafts.get(key)?.edit;
    return () => { if (edit !== undefined && dateDrafts.get(key)?.edit === edit) dateDrafts.delete(key); };
  };

  async function load() {
    const token = generation, mine = ++loadSeq;
    const prepared = loadPreparation(() => token === generation && mine === loadSeq);
    try {
      const [goals, applications, followUps] = await Promise.all([api('/goals'), api('/career/applications'),
        api(`/career/follow-ups?timeZone=${encodeURIComponent(Intl.DateTimeFormat().resolvedOptions().timeZone || 'Europe/London')}`)]);
      if (token !== generation || mine !== loadSeq) return;
      const chosen = goal.value; goal.replaceChildren();
      const careerGoals = goals.filter(g => g.workflow === 'career-plan');
      for (const g of careerGoals) { const option = document.createElement('option'); option.value = g.id; option.textContent = g.title; goal.append(option); }
      if (careerGoals.some(g => g.id === chosen)) goal.value = chosen;
      form.hidden = careerGoals.length === 0;
      due.replaceChildren(node('h3', followUps.length ? `Follow-ups due (${followUps.length})` : 'No follow-ups due'));
      if (!careerGoals.length) due.append(node('p', 'Add a goal with the career-plan workflow under Goals & automation first.'));
      for (const item of followUps) {
        const row = node('p', `${item.application.company} · ${item.application.role} · ${item.daysOverdue === 0 ? 'due today' : `${item.daysOverdue} days overdue`}`);
        row.dataset.due = item.application.id; due.append(row);
      }
      for (const key of [...dateDrafts.keys()]) if (!applications.some(a => key.startsWith(a.id + ':') && !['rejected', 'withdrawn'].includes(a.status))) dateDrafts.delete(key);
      drawing = mine; renderBoard(applications);
    } catch (error) { if (token === generation && mine === loadSeq) notice(error.message, true); }
    await prepared;
  }

  // Read beside the board, so a failure here never hides the applications, and is never shown as "no interview".
  async function loadPreparation(current) {
    let view = null;
    try { view = await api('/career/interview-preparation'); } catch { /* shown as unavailable below */ }
    if (current()) renderPreparation(view);
  }

  function renderPreparation(view) {
    preparation.replaceChildren(node('h3', 'Interview preparation'));
    if (!view) { preparation.append(node('p', 'Interview preparation is unavailable right now.')); return; }
    if (view.interview) {
      const { company, role, interviewOn, daysLeft } = view.interview;
      preparation.append(node('p', `${company} · ${role} · ${daysLeft === 0 ? 'today' : daysLeft === 1 ? 'tomorrow' : `in ${daysLeft} days`} (${interviewOn})`));
      if (view.moreInterviews) preparation.append(node('p', `${view.moreInterviews} more in the next ${view.windowDays} days.`));
    }
    preparation.append(node('p', view.message));
    for (const story of view.stories) {
      const row = node('div', '', 'list-item'); row.dataset.strengthen = story.storyId;
      row.append(node('strong', `${story.title} · ${story.score}% · ${story.level}`));
      if (story.followUp) row.append(node('p', story.followUp));
      const open = button('Open in Story Bank', () => openStory(story.storyId)); open.setAttribute('aria-label', `Open ${story.title} in Story Bank`);
      row.append(open); preparation.append(row);
    }
    if (view.moreStories) preparation.append(node('p', `${view.moreStories} more to strengthen in the Story Bank.`));
    if (view.stories.length) preparation.append(node('small', view.scoreMeaning));
  }

  function renderBoard(applications) {
    board.replaceChildren();
    for (const [key, title] of COLUMNS) {
      const column = node('div', '', 'list'); column.dataset.column = key;
      const items = applications.filter(a => key === 'closed' ? a.status === 'rejected' || a.status === 'withdrawn' : a.status === key);
      column.append(node('h3', `${title} (${items.length})`));
      for (const application of items) column.append(applicationCard(application));
      board.append(column);
    }
  }

  function applicationCard(application) {
    const item = node('div', '', 'list-item'); item.dataset.application = application.id;
    item.append(node('strong', `${application.company} · ${application.role}`));
    if (application.link) item.append(node('p', application.link));
    if (application.nextFollowUp) item.append(node('p', `Next follow-up ${application.nextFollowUp}`));
    if (application.interviewOn) item.append(node('p', `Interview ${application.interviewOn}`));
    item.append(node('small', application.history.map(h => `${h.status} ${h.at.slice(0, 10)}`).join(' → ')));
    const open = !['rejected', 'withdrawn'].includes(application.status);
    if (open) {
      const at = PIPELINE.indexOf(application.status);
      for (const next of [...PIPELINE.slice(at + 1, at + 2), 'rejected', 'withdrawn'])
        item.append(button(`Move to ${next}`, () => change(application, `/career/applications/${application.id}/status`, { expectedRevision: application.revision, status: next }, 'POST')));
      const date = dateInput(application, 'followUp', `Follow-up for ${application.company}`, application.nextFollowUp);
      item.append(date, button('Save follow-up', () => change(application, `/career/applications/${application.id}`, {
        expectedRevision: application.revision, company: application.company, role: application.role, link: application.link ?? null, appliedOn: application.appliedOn ?? null,
        nextFollowUp: date.value || null, contact: application.contact ?? null, notes: application.notes ?? null, interviewRecordIds: application.interviewRecordIds ?? null,
      }, 'PUT', settle(application, 'followUp'))));
      const interview = dateInput(application, 'interview', `Interview date for ${application.company}`, application.interviewOn);
      item.append(interview, button('Save interview date', () => interview.value ? setInterview(application, interview.value) : notice('Choose an interview date first.', true)));
    }
    if (application.interviewOn) item.append(button('Clear interview date', () => { dateDrafts.delete(`${application.id}:interview`); return setInterview(application, null); }));
    item.append(button('Delete application', () => change(application, `/career/applications/${application.id}?expectedRevision=${application.revision}`, undefined, 'DELETE')));
    return item;
  }

  const setInterview = (application, interviewOn) =>
    change(application, `/career/applications/${application.id}/interview-date`, { expectedRevision: application.revision, interviewOn }, 'POST', settle(application, 'interview'));

  // saved runs only for an answer on this connection, before the board is read again.
  async function change(application, path, body, method, saved) {
    const token = generation, waiting = unanswered;
    waiting.set(application.id, (waiting.get(application.id) || 0) + 1);
    try {
      try { await api(path, body, method); } finally { waiting.set(application.id, waiting.get(application.id) - 1); }
      if (token === generation) { saved?.(); await load(); }
    }
    catch (error) { if (token === generation) notice(error.message, true); }
  }

  // A new application keeps its request id until Core answers, so a retry after a lost answer replays instead of adding it twice.
  async function add(event) {
    event?.preventDefault?.();
    const token = generation;
    try {
      const body = { goalId: goal.value, company: company.value, role: role.value, link: link.value || null, nextFollowUp: followUp.value || null };
      const key = JSON.stringify(body); if (pending?.key !== key) pending = { key, id: crypto.randomUUID() };
      const sent = pending;
      await api('/career/applications', { requestId: sent.id, ...body }, 'POST');
      if (token !== generation) return;                                    // a clear since: leave the new connection's pending id alone
      if (pending === sent) pending = null;
      form.reset(); await load();
    } catch (error) { if (token === generation) notice(error.message, true); }
  }

  return { load, clear() { generation++; pending = null; dateDrafts.clear(); unanswered = new Map(); preparation.replaceChildren(); due.replaceChildren(); board.replaceChildren(); goal.replaceChildren(); form.reset(); } };
}
