// Engineering Lab recall (ADR 0053 §6): today's recall queue, the topic evidence, the plan with its history, and replanning with pin
// and skip controls. Core orders the topics and sizes the queue; this panel only shows what Core returns and sends the owner's replan
// with the revision it was looking at and the data epoch. Text enters the DOM through textContent only.
const MINUTES = [15, 30, 60, 90, 120];

export function initRecall({ api, node, button, notice }) {
  const tab = node('button', 'Lab recall'); tab.dataset.tab = 'recall'; document.querySelector('nav').append(tab);
  const panel = document.createElement('section'); panel.dataset.panel = 'recall'; panel.hidden = true; document.getElementById('workspace').append(panel);
  const card = node('div', '', 'card'); panel.append(card);
  card.append(node('h2', 'Lab recall'));
  card.append(node('p', 'Recall practice for your Lab cards, ordered by the evidence. Grades come from your own reviews; nothing here is scored by AI.'));
  const minutes = document.createElement('select'); minutes.setAttribute('aria-label', 'Minutes');
  for (const m of MINUTES) { const option = document.createElement('option'); option.value = String(m); option.textContent = `${m} minutes`; minutes.append(option); }
  minutes.value = '30';
  const queue = node('div', '', 'stack'); queue.dataset.recallQueue = '';
  const evidence = node('div', '', 'stack'); evidence.dataset.recallEvidence = '';
  const plan = node('div', '', 'stack'); plan.dataset.recallPlan = '';
  card.append(minutes, button("Today's recall", () => showQueue()), queue, evidence, plan, button('Refresh recall', load));
  let generation = 0, loadedEpoch = null, pendingReplan = null;

  const retention = (recalled, reviews) => reviews === 0 ? 'none yet' : `${recalled} of ${reviews}`;

  async function showQueue() {
    const token = generation;
    try {
      const view = await api(`/lab/v1/recall?minutes=${encodeURIComponent(minutes.value)}`);
      if (token !== generation) return;
      queue.replaceChildren(node('h3', `Today's recall (${view.minutes} minutes)`),
        node('p', view.planSaved ? 'Ordered by your saved plan.' : 'Ordered by the evidence (no saved plan yet).'));
      if (!view.cards.length) queue.append(node('p', 'Nothing is due in the plan for now.'));
      for (const item of view.cards) {
        const row = node('div', '', 'list-item'); row.dataset.recallCard = item.id;
        row.append(node('strong', item.domain), node('p', item.prompt));
        if (item.labProvenance) row.append(node('p', `${item.labProvenance.sourceName} · ${item.labProvenance.licence}${item.labProvenance.privateUseOnly ? ' · private use only' : ''}`));
        queue.append(row);
      }
    } catch (error) { if (token === generation) notice(error.message, true); }
  }

  function renderEvidence(items) {
    evidence.replaceChildren(node('h3', 'Topic evidence'));
    if (!items.length) { evidence.append(node('p', 'No Lab cards yet.')); return; }
    for (const topic of items) {
      const row = node('div', '', 'list-item'); row.dataset.recallTopic = topic.topic;
      row.append(node('strong', `${topic.topic} · ${topic.cards} cards`));
      row.append(node('p', topic.tooFewToSay ? 'Too few reviews to say.'
        : `Recent: ${retention(topic.recentRecalled, topic.recentReviews)} recalled · after a delay: ${retention(topic.delayedRecalled, topic.delayedReviews)} · struggling: ${topic.struggling}`));
      if (topic.lastReviewedAt) row.append(node('p', `Last reviewed ${new Date(topic.lastReviewedAt).toLocaleString()}`));
      evidence.append(row);
    }
  }

  function renderPlan(view) {
    plan.replaceChildren(node('h3', 'Plan'), node('p', `Order: ${view.order.join(', ') || 'no topics yet'}`),
      node('p', view.saved ? `Saved revision ${view.latest.revision}` : 'No plan saved yet: the order follows the evidence.'));
    // Replan: pin topics to the top (in the order ticked) or skip them. A request id is kept until Core answers, so a retry after a
    // dropped connection replays instead of adding a second revision; a conflict (409) means the plan moved on.
    const form = node('div', '', 'stack'); form.dataset.replan = '';
    const pins = [], skips = new Set();
    for (const topic of view.evidence.map(e => e.topic)) {
      const row = node('div', '', 'actions'); row.dataset.replanTopic = topic;
      const pin = document.createElement('input'); pin.type = 'checkbox'; pin.setAttribute('aria-label', `Pin ${topic}`);
      const skip = document.createElement('input'); skip.type = 'checkbox'; skip.setAttribute('aria-label', `Skip ${topic}`);
      pin.addEventListener('change', () => { const i = pins.indexOf(topic); if (pin.checked && i < 0) pins.push(topic); if (!pin.checked && i >= 0) pins.splice(i, 1); });
      skip.addEventListener('change', () => { if (skip.checked) skips.add(topic); else skips.delete(topic); });
      row.append(node('span', topic), pin, node('span', 'pin'), skip, node('span', 'skip'));
      form.append(row);
    }
    form.append(button('Replan', async () => {
      const token = generation;
      try {
        if (loadedEpoch === null) throw Error('Refresh recall before replanning.');
        const body = { baseRevision: view.latest?.revision ?? 0, pins: [...pins], skips: [...skips] };
        const key = JSON.stringify(body);
        if (!pendingReplan || pendingReplan.key !== key) pendingReplan = { key, requestId: crypto.randomUUID() };
        const saved = await api('/lab/v1/recall/plan', { requestId: pendingReplan.requestId, ...body }, 'POST', false, { 'X-Jarvis-Data-Epoch': String(loadedEpoch) });
        pendingReplan = null;
        if (token === generation) { notice(`Plan saved as revision ${saved.revision}.`); await load(); }
      } catch (error) {
        if (error.status === 409 || error.status === 400) pendingReplan = null;
        if (token === generation) notice(error.message, true);
      }
    }));
    plan.append(form, node('h4', 'History'));
    if (!view.history.length) plan.append(node('p', 'No revisions yet.'));
    for (const revision of view.history) {
      const row = node('p', `Revision ${revision.revision} · ${new Date(revision.at).toLocaleString()} · ${revision.order.join(', ')}`
        + `${revision.pins.length ? ` · pinned ${revision.pins.join(', ')}` : ''}${revision.skips.length ? ` · skipped ${revision.skips.join(', ')}` : ''}`);
      row.dataset.planRevision = String(revision.revision); plan.append(row);
    }
  }

  async function load() {
    const token = ++generation;
    try {
      const [status, view] = await Promise.all([api('/privacy/status'), api('/lab/v1/recall/plan')]);
      if (token !== generation) return;
      loadedEpoch = status.epoch;
      renderEvidence(view.evidence); renderPlan(view);
    } catch (error) { if (token === generation) notice(error.message, true); }
  }

  return { load, clear() { generation++; loadedEpoch = null; pendingReplan = null; queue.replaceChildren(); evidence.replaceChildren(); plan.replaceChildren(); } };
}
