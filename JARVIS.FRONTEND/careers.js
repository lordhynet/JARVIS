// Job applications (ADR 0057 §2): the owner's applications under a career goal, grouped by status, with the follow-ups that are due. Core
// owns the status rules, revisions and follow-up dates; this panel shows what Core returns and sends the revision it was showing. The link
// is shown as text and never fetched. Text enters the DOM through textContent only.
const COLUMNS = [['interested', 'Interested'], ['applied', 'Applied'], ['screening', 'Screening'], ['interviewing', 'Interviewing'], ['offer', 'Offer'],
  ['closed', 'Closed (rejected or withdrawn)']];
const PIPELINE = ['interested', 'applied', 'screening', 'interviewing', 'offer'];

export function initCareers({ api, node, button, notice }) {
  const tab = node('button', 'Job applications'); tab.dataset.tab = 'careers'; document.querySelector('nav').append(tab);
  const panel = document.createElement('section'); panel.dataset.panel = 'careers'; panel.hidden = true; document.getElementById('workspace').append(panel);
  const card = node('div', '', 'card'); panel.append(card);
  card.append(node('h2', 'Job applications'), node('p', 'Track each application under one of your career goals. JARVIS never opens the links.'));
  const due = node('div', '', 'stack'); due.dataset.followUps = '';
  const form = document.createElement('form'); form.className = 'stack';
  const field = (label, type = 'text') => { const input = document.createElement(type === 'select' ? 'select' : 'input'); if (type !== 'select') input.type = type; input.setAttribute('aria-label', label); return input; };
  const goal = field('Career goal', 'select'), company = field('Company'), role = field('Role'), link = field('Job link (https)', 'url'), followUp = field('Next follow-up', 'date');
  form.append(node('h3', 'Add an application'), goal, company, role, link, followUp, button('Add application', event => add(event)));
  const board = node('div', '', 'stack'); board.dataset.board = '';
  card.append(due, form, board);
  // generation: the connection (bumped by clear); loadSeq: the newest read, so an older overlapping read never redraws the board (CAREERB-1).
  let generation = 0, loadSeq = 0, pending = null;

  async function load() {
    const token = generation, mine = ++loadSeq;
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
      renderBoard(applications);
    } catch (error) { if (token === generation && mine === loadSeq) notice(error.message, true); }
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
    item.append(node('small', application.history.map(h => `${h.status} ${h.at.slice(0, 10)}`).join(' → ')));
    const open = !['rejected', 'withdrawn'].includes(application.status);
    if (open) {
      const at = PIPELINE.indexOf(application.status);
      for (const next of [...PIPELINE.slice(at + 1, at + 2), 'rejected', 'withdrawn'])
        item.append(button(`Move to ${next}`, () => change(`/career/applications/${application.id}/status`, { expectedRevision: application.revision, status: next }, 'POST')));
      const date = document.createElement('input'); date.type = 'date'; date.setAttribute('aria-label', `Follow-up for ${application.company}`); date.value = application.nextFollowUp || '';
      item.append(date, button('Save follow-up', () => change(`/career/applications/${application.id}`, {
        expectedRevision: application.revision, company: application.company, role: application.role, link: application.link ?? null, appliedOn: application.appliedOn ?? null,
        nextFollowUp: date.value || null, contact: application.contact ?? null, notes: application.notes ?? null, interviewRecordIds: application.interviewRecordIds ?? null,
      }, 'PUT')));
    }
    item.append(button('Delete application', () => change(`/career/applications/${application.id}?expectedRevision=${application.revision}`, undefined, 'DELETE')));
    return item;
  }

  async function change(path, body, method) {
    const token = generation;
    try { await api(path, body, method); if (token === generation) await load(); }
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

  return { load, clear() { generation++; pending = null; due.replaceChildren(); board.replaceChildren(); goal.replaceChildren(); form.reset(); } };
}
