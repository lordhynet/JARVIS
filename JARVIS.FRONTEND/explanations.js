// Worked explanations in the browser (ADR 0061). The same authored public lessons the phone plays (ADR 0058), read from Core's
// explanation route: step through the scenes with captions, prediction stops, a transcript and the analogy's limit. All text goes
// through textContent. No narration (browser speech may use a network voice) and no video export. Nothing is saved, no learning
// state changes, and no AI is used. After the last scene, Practise next opens a linked question in Technical practice (ADR 0060),
// by the same path as a ?question= link, so a question in an open exam is still refused there.
const DOMAINS = { ApiSecurity: 'API security', CSharpDotNet: 'C# and .NET', ProductionDevOps: 'Production and DevOps', PaymentsFintech: 'Payments and fintech' };

export function domainLabel(domain) {
  return DOMAINS[domain] || String(domain).replace(/([a-z])([A-Z])/g, '$1 $2').toLowerCase().replace(/^./, c => c.toUpperCase());
}

export function initExplanations({ api, node, button, practise }) {
  const card = node('div', '', 'card'); card.dataset.explanations = '';
  card.append(node('h2', 'Worked explanations'),
    node('p', 'An everyday example first, then the technical flow and where the comparison stops. Captions and a transcript only: no narration, nothing saved, no AI.'));
  const picker = document.createElement('select'); picker.setAttribute('aria-label', 'Explanation');
  const view = node('div', '', 'stack'); view.dataset.explanationView = '';
  card.append(picker, view);
  let lessons = [], lesson = null, index = 0, transcript = false, epoch = 0;

  picker.addEventListener('change', () => { lesson = lessons.find(x => x.id === picker.value) || null; index = 0; transcript = false; render(); });

  // ADR61-L1: a scene's from/to only highlight when they name one of its nodes.
  const inRange = (value, nodes) => Number.isInteger(value) && value >= 0 && value < nodes.length;

  function render() {
    view.replaceChildren(); if (!lesson || !Array.isArray(lesson.scenes) || !lesson.scenes.length) return;
    const scenes = lesson.scenes; index = Math.min(Math.max(index, 0), scenes.length - 1);
    const scene = scenes[index]; const nodes = Array.isArray(scene.nodes) ? scene.nodes : [];
    const step = node('h3', `Step ${index + 1} of ${scenes.length}: ${scene.heading}`); step.dataset.step = String(index + 1);
    const route = node('div', '', 'list-item'); route.dataset.route = '';
    nodes.forEach((label, i) => {
      const part = node('span', label); if (i === scene.from && inRange(scene.from, nodes)) part.dataset.from = ''; if (i === scene.to && inRange(scene.to, nodes)) part.dataset.to = '';
      route.append(part); if (i < nodes.length - 1) route.append(node('span', ' · '));
    });
    if (inRange(scene.from, nodes) && inRange(scene.to, nodes)) route.append(node('p', `${nodes[scene.from]} → ${nodes[scene.to]}`));
    view.append(step, route, node('p', scene.caption));
    if (scene.predict) { const predict = node('p', `Predict: ${scene.predict} (the next step answers it)`); predict.dataset.predict = ''; view.append(predict); }
    const controls = node('div', '', 'row');
    const back = button('Back', () => { index--; render(); }); back.disabled = index === 0;
    const next = button('Next', () => { index++; render(); }); next.disabled = index === scenes.length - 1;
    controls.append(back, next, button('Restart', () => { index = 0; render(); }),
      button(transcript ? 'Hide transcript' : 'Show transcript', () => { transcript = !transcript; render(); }));
    view.append(controls);
    if (transcript) {
      const list = node('div', '', 'stack'); list.dataset.transcript = '';
      scenes.forEach(s => list.append(node('p', `${s.heading}: ${s.narration}`))); view.append(list);
    }
    view.append(node('p', `Where the analogy stops: ${lesson.analogyLimit}`),
      node('p', `Worked example · illustration, not a measured simulation · version ${lesson.version}`));
    const links = Array.isArray(lesson.practice) ? lesson.practice : [];
    if (index === scenes.length - 1 && links.length) {
      const practice = node('div', '', 'stack'); practice.dataset.practiseNext = '';
      practice.append(node('h3', 'Practise next'));
      links.forEach(link => practice.append(button(`${link.title} · ${domainLabel(link.domain)}`, () => practise(link.questionId))));
      view.append(practice);
    }
  }

  return {
    card,
    async load() {
      const mine = ++epoch;
      let loaded;
      try { loaded = await api('/lab/v1/explanations'); }
      catch { if (mine === epoch) view.replaceChildren(node('p', 'Worked explanations could not be loaded.')); return; }
      if (mine !== epoch) return;                                        // ADR61-L1: a load overtaken by a newer one or a clear applies nothing
      // BEX-M2: read the choice after the reply, so a lesson the owner picked while this read was in flight is kept.
      const kept = lesson?.id ?? picker.value;
      lessons = Array.isArray(loaded) ? loaded : [];
      picker.replaceChildren(); lessons.forEach(x => { const option = document.createElement('option'); option.value = x.id; option.textContent = x.title; picker.append(option); });
      if (lessons.some(x => x.id === kept)) picker.value = kept;
      const chosen = lessons.find(x => x.id === picker.value) || null;
      if (chosen?.id !== lesson?.id || chosen?.version !== lesson?.version) { index = 0; transcript = false; }
      lesson = chosen; render();
    },
    clear() { epoch++; lessons = []; lesson = null; index = 0; transcript = false; picker.replaceChildren(); view.replaceChildren(); },
  };
}
