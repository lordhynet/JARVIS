// Remembered interviews (ADR 0056): the owner's private interview page. A list of interviews; for one, its questions with typed answers,
// the deterministic comparison (labelled text heuristics, a pre-mark, suggested stories and claims), the owner's weak mark and confirmed
// links. Core owns every rule and revision; each write sends the record revision shown and the data epoch loaded with the page, and a new
// interview keeps its request id until Core answers. Nothing here uses a model. Text enters the DOM through textContent only.
const STAGES = ['screen', 'technical', 'system-design', 'behavioural', 'final', 'other'];

export function initInterviews({ api, node, button, notice }) {
  const tab = node('button', 'Interviews'); tab.dataset.tab = 'interviews'; document.querySelector('nav').append(tab);
  const panel = document.createElement('section'); panel.dataset.panel = 'interviews'; panel.hidden = true; document.getElementById('workspace').append(panel);
  const card = node('div', '', 'card'); panel.append(card);
  card.append(node('h2', 'Remembered interviews'), node('p', 'Private: only you see these. Comparisons are text heuristics and word-overlap suggestions, not a judgement of correctness.'));
  const input = (label, type = 'text') => { const value = document.createElement(type === 'select' ? 'select' : type === 'textarea' ? 'textarea' : 'input'); if (!['select', 'textarea'].includes(type)) value.type = type; value.setAttribute('aria-label', label); return value; };
  const company = input('Company'), role = input('Role'), date = input('Interview date', 'date'), stage = input('Stage', 'select');
  for (const value of STAGES) { const option = document.createElement('option'); option.value = value; option.textContent = value; stage.append(option); }
  const list = node('div', '', 'list'); list.dataset.interviews = '';
  const detail = node('div', '', 'stack'); detail.dataset.interview = '';
  card.append(node('h3', 'Add an interview'), company, role, date, stage, button('Add interview', () => create()), list, detail);
  let generation = 0, epoch = null, pendingCreate = null, pendingQuestion = null, current = null;
  const write = (path, body, method) => api(path, body, method, false, { 'X-Jarvis-Data-Epoch': String(epoch) });

  async function load() {
    const token = ++generation;
    try {
      const [status, records] = await Promise.all([api('/privacy/status'), api('/interviews')]);
      if (token !== generation) return;
      epoch = status.epoch;
      list.replaceChildren(node('h3', records.length ? 'Your interviews' : 'No interviews yet'));
      for (const record of records) {
        const row = node('div', '', 'list-item'); row.dataset.record = record.id;
        row.append(node('strong', `${record.company} · ${record.role}`), node('small', `${record.date} · ${record.stage} · ${record.outcome}`), button('Open', () => open(record.id)));
        list.append(row);
      }
      if (current) await open(current);
    } catch (error) { if (token === generation) notice(error.message, true); }
  }

  async function create() {
    const token = generation;
    try {
      if (epoch === null) throw Error('Open the Interviews tab again before adding an interview.');
      const body = { company: company.value, role: role.value, date: date.value, stage: stage.value };
      const key = JSON.stringify(body); if (pendingCreate?.key !== key) pendingCreate = { key, id: crypto.randomUUID() };
      const record = await write('/interviews', { requestId: pendingCreate.id, ...body }, 'POST');
      pendingCreate = null; if (token !== generation) return;
      company.value = ''; role.value = ''; current = record.id; await load();
    } catch (error) { if (token === generation) notice(error.message, true); }
  }

  async function open(id) {
    const token = generation;
    const [view, comparison] = await Promise.all([api(`/interviews/${id}`), api(`/interviews/${id}/comparison`)]);
    if (token !== generation) return;
    current = id; render(view, comparison);
  }

  function render(view, comparison) {
    const record = view.record; const revision = record.revision;
    detail.replaceChildren(node('h3', `${record.company} · ${record.role}`), node('small', `${record.date} · ${record.stage} · revision ${revision}`));
    for (const question of view.questions) {
      const compared = comparison.questions.find(q => q.questionId === question.id);
      const box = node('div', '', 'list-item'); box.dataset.question = question.id;
      box.append(node('strong', question.text));
      if (question.answerText) box.append(node('p', question.answerText));
      if (compared?.preMark?.suggestWeak) { const premark = node('small', `Pre-mark (an observation): ${compared.preMark.reasons.join(', ')}`); premark.dataset.premark = ''; box.append(premark); }
      for (const observation of compared?.textHeuristics?.observations ?? []) box.append(node('small', `Text heuristic: ${observation.detail}`));
      const mark = node('small', question.weak ? `Marked ${question.weak}` : 'Not marked'); mark.dataset.weak = question.weak || ''; box.append(mark);
      for (const value of ['weak', 'generic']) if (question.weak !== value)
        box.append(button(`Mark ${value}`, () => change(`/interviews/${record.id}/questions/${question.id}/mark`, { expectedRecordRevision: revision, weak: value })));
      if (question.weak) box.append(button('Clear mark', () => change(`/interviews/${record.id}/questions/${question.id}/mark`, { expectedRecordRevision: revision, weak: null })));
      for (const link of compared?.links ?? []) { const shown = node('small', `Linked ${link.link.kind}${link.current ? '' : ' (the story has changed since)'}`); shown.dataset.link = link.current ? 'current' : 'stale'; box.append(shown); }
      for (const suggestion of compared?.suggestions ?? []) {
        const row = node('p', `Suggested ${suggestion.kind}: ${suggestion.title} (shares ${suggestion.sharedWords.join(', ')})`); row.dataset.suggestion = suggestion.kind;
        const choice = { kind: suggestion.kind, storyId: suggestion.storyId, ...(suggestion.claimHash ? { claimHash: suggestion.claimHash } : {}) };
        const links = [...(question.links ?? []).map(l => ({ kind: l.kind, storyId: l.storyId, ...(l.claimHash ? { claimHash: l.claimHash } : {}) })), choice];
        row.append(button('Link this', () => change(`/interviews/${record.id}/questions/${question.id}/links`, { expectedRecordRevision: revision, links })));
        box.append(row);
      }
      detail.append(box);
    }
    const text = input('Question', 'textarea'), answer = input('Your answer (typed)', 'textarea');
    // A new question keeps its id until Core answers, so a retry after a lost answer finds it instead of adding it twice.
    detail.append(node('h4', 'Add a question'), text, answer, button('Add question', async () => {
      const body = { expectedRecordRevision: revision, text: text.value, answerText: answer.value || null };
      const key = record.id + JSON.stringify(body); if (pendingQuestion?.key !== key) pendingQuestion = { key, id: crypto.randomUUID() };
      if (await change(`/interviews/${record.id}/questions/${pendingQuestion.id}`, body)) pendingQuestion = null;
    }));
  }

  // Every change names the record revision shown; a stale page is refused by Core and reloaded.
  async function change(path, body) {
    const token = generation;
    try { await write(path, body, 'PUT'); if (token === generation) await open(current); return true; }
    catch (error) { if (token === generation) { notice(error.message, true); await load(); } return false; }
  }

  return { load, clear() { generation++; epoch = null; pendingCreate = null; pendingQuestion = null; current = null; list.replaceChildren(); detail.replaceChildren(); company.value = ''; role.value = ''; } };
}
