// Remembered interviews (ADR 0056): the owner's private interview page. A list of interviews; for one, its questions with typed answers,
// the deterministic comparison (labelled text heuristics, a pre-mark, suggested stories and claims), the owner's weak mark and confirmed
// links. Core owns every rule and revision; each write sends the record revision shown and the data epoch loaded with the page, and a new
// interview or question keeps its id until Core answers. Nothing here uses a model. Text enters the DOM through textContent only.
const STAGES = ['screen', 'technical', 'system-design', 'behavioural', 'final', 'other'];
const linkKey = l => `${l.kind}|${l.storyId}|${l.claimHash ?? ''}`;
const choiceOf = l => ({ kind: l.kind, storyId: l.storyId, ...(l.claimHash ? { claimHash: l.claimHash } : {}) });

export function initInterviews({ api, node, button, notice, openPractice }) {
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
  // generation: the connection's view (bumped by clear and load); openSeq: the newest open, so an older open never overwrites a newer one (INTP-2).
  let generation = 0, openSeq = 0, epoch = null, pendingCreate = null, pendingQuestion = null, pendingDebrief = null, current = null;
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
      if (token !== generation) return;                                                    // a clear since: leave its state alone
      pendingCreate = null; company.value = ''; role.value = ''; current = record.id; await load();
    } catch (error) { if (token === generation) notice(error.message, true); }
  }

  async function open(id) {
    const token = generation, mine = ++openSeq;
    try {
      const [view, comparison] = await Promise.all([api(`/interviews/${id}`), api(`/interviews/${id}/comparison`)]);
      if (token !== generation || mine !== openSeq) return;
      current = id; render(view, comparison);
    } catch (error) { if (token === generation && mine === openSeq) notice(error.message, true); }
  }

  function render(view, comparison) {
    const record = view.record; const revision = record.revision;
    detail.replaceChildren(node('h3', `${record.company} · ${record.role}`), node('small', `${record.date} · ${record.stage} · revision ${revision}`));
    // ADR 0056 §2: debrief this interview by voice, in its own private conversation. The request id is kept until Core answers, so a retry
    // returns the same debrief; the voice then joins that conversation, as recorded practice does.
    const consentBox = document.createElement('input'); consentBox.type = 'checkbox';
    consentBox.setAttribute('aria-label', 'I consent to normal cloud voice processing for this private interview debrief.');
    const consent = node('label', ' I consent to normal cloud voice processing for this private interview debrief.'); consent.prepend(consentBox);
    detail.append(consent, button('Debrief by voice', async () => {
      const token = generation;
      try {
        if (!consentBox.checked) throw Error('Confirm normal cloud voice consent first.');
        const key = `${record.id}:${revision}`; if (pendingDebrief?.key !== key) pendingDebrief = { key, id: crypto.randomUUID() };
        const sent = pendingDebrief;
        const started = await write(`/interviews/${record.id}/debrief`, { requestId: sent.id, expectedRecordRevision: revision, confirmCloudVoice: true }, 'POST');
        if (token !== generation) return;
        if (pendingDebrief === sent) pendingDebrief = null;
        await openPractice(started.sessionId);
      } catch (error) { if (token === generation) notice(error.message, true); }
    }), node('p', 'Starting prepares a private conversation only: JARVIS asks for each question you remember, then your answer, until you say "That’s all". Normal voice still needs its usual budget and cloud consent. Nothing is read back to you.', 'muted'));
    for (const question of view.questions) {
      const compared = comparison.questions.find(q => q.questionId === question.id);
      const box = node('div', '', 'list-item'); box.dataset.question = question.id;
      box.append(node('strong', question.text));
      if (question.answerText) box.append(node('p', question.answerText));
      if (compared?.preMark?.suggestWeak) { const premark = node('small', `Pre-mark (an observation): ${compared.preMark.reasons.join(', ')}`); premark.dataset.premark = ''; box.append(premark); }
      for (const observation of compared?.textHeuristics?.observations ?? []) box.append(node('small', `Text heuristic: ${observation.detail}`));
      const mark = node('small', question.weak ? `Marked ${question.weak}` : 'Not marked'); mark.dataset.weak = question.weak || ''; box.append(mark);
      for (const value of ['weak', 'generic']) if (question.weak !== value)
        box.append(button(`Mark ${value}`, () => change(record.id, `/interviews/${record.id}/questions/${question.id}/mark`, { expectedRecordRevision: revision, weak: value })));
      if (question.weak) box.append(button('Clear mark', () => change(record.id, `/interviews/${record.id}/questions/${question.id}/mark`, { expectedRecordRevision: revision, weak: null })));
      // ADR 0056 §4: a private drill card for this version of a weak question. Core binds it to the version shown; editing the question
      // retires it, and the new version can be made into a card again.
      if (question.drill) { const made = node('small', 'Drill card made (private)'); made.dataset.drill = String(question.version); box.append(made); }
      else if (question.weak) box.append(button('Make drill card', () => change(record.id, `/interviews/${record.id}/questions/${question.id}/drill`,
        { expectedRecordRevision: revision, expectedQuestionVersion: question.version }, 'POST')));
      // INTP-1: links are sent de-duplicated by (kind, story, claim); confirming one that exists replaces it (rebinding it to the story's
      // current version), and each link can be removed.
      const existing = (question.links ?? []).map(choiceOf);
      const sendLinks = links => change(record.id, `/interviews/${record.id}/questions/${question.id}/links`, { expectedRecordRevision: revision, links });
      const views = new Map((compared?.links ?? []).map(l => [linkKey(l.link), l]));
      for (const link of compared?.links ?? []) {
        const shown = node('small', `Linked ${link.link.kind}${link.current ? '' : ' (the story has changed since)'}`); shown.dataset.link = link.current ? 'current' : 'stale';
        box.append(shown, button('Unlink', () => sendLinks(existing.filter(l => linkKey(l) !== linkKey(link.link)))));
      }
      for (const suggestion of compared?.suggestions ?? []) {
        const choice = choiceOf(suggestion); const linked = views.get(linkKey(choice));
        if (linked?.current) continue;                                                     // already linked and current: nothing to do
        const row = node('p', `Suggested ${suggestion.kind}: ${suggestion.title} (shares ${suggestion.sharedWords.join(', ')})`); row.dataset.suggestion = suggestion.kind;
        row.append(button(linked ? 'Re-confirm link' : 'Link this', () => sendLinks([...existing.filter(l => linkKey(l) !== linkKey(choice)), choice])));
        box.append(row);
      }
      detail.append(box);
    }
    const text = input('Question', 'textarea'), answer = input('Your answer (typed)', 'textarea');
    // A new question keeps its id until Core answers, so a retry after a lost answer finds it instead of adding it twice.
    detail.append(node('h4', 'Add a question'), text, answer, button('Add question', async () => {
      const body = { expectedRecordRevision: revision, text: text.value, answerText: answer.value || null };
      const key = record.id + JSON.stringify(body); if (pendingQuestion?.key !== key) pendingQuestion = { key, id: crypto.randomUUID() };
      const sent = pendingQuestion;
      if (await change(record.id, `/interviews/${record.id}/questions/${sent.id}`, body) && pendingQuestion === sent) pendingQuestion = null;
    }));
  }

  // Every change names the record revision shown; it reopens only the interview it was for, on the same connection. A refused (stale)
  // write shows Core's message and reloads. Returns whether Core accepted it.
  async function change(recordId, path, body, method = 'PUT') {
    const token = generation;
    try {
      await write(path, body, method);
      if (token === generation && current === recordId) await open(recordId);
      return token === generation;
    } catch (error) { if (token === generation) { notice(error.message, true); await load(); } return false; }
  }

  return {
    load,
    clear() {
      generation++; openSeq++; epoch = null; pendingCreate = null; pendingQuestion = null; pendingDebrief = null; current = null;
      list.replaceChildren(); detail.replaceChildren(); company.value = ''; role.value = ''; date.value = ''; stage.value = STAGES[0];   // INTP-3
    },
  };
}
