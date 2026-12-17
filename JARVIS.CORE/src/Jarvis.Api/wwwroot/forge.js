// PF-09 read-only views plus explicit PF-02 draft setup. Text uses node()/textContent only; Core redacts protected
// goal labels. No Forge data is cached in browser storage, and draft creation never activates domains.
export function initForgeToday({ api, node, button }) {
  const card = node('div', '', 'card'); card.id = 'forge-today';
  document.querySelector('[data-panel=briefing]').append(card);
  let generation = 0;
  let draftInFlight = null, draftButton = null;
  async function installDrafts(token, status) {
    if (token !== generation || draftInFlight) return;
    const request = {}; draftInFlight = request; if (draftButton) draftButton.disabled = true;
    status.textContent = 'Creating division drafts…';
    try {
      const result = await api('/forge/divisions/drafts', { includeOptional: false });
      if (token !== generation) return;
      if (!Array.isArray(result) || !result.length || !result.every(row => typeof row?.key === 'string' &&
          row.key.startsWith('forge.') && ['drafted', 'existing', 'skipped-optional'].includes(row.status)) ||
          new Set(result.map(row => row.key)).size !== result.length) throw new Error('Unconfirmed draft result');
      const count = value => result.filter(row => row.status === value).length;
      status.textContent = `Draft results: ${count('drafted')} drafted, ${count('existing')} existing, ${count('skipped-optional')} optional skipped. Existing definitions are left unchanged. Review drafts under Proactive agents. Activation is a separate owner action.`;
    } catch {
      if (token === generation) status.textContent = 'Draft creation could not be confirmed; it may have partly completed. Retry manually when Core is reachable to check and complete the remaining drafts.';
    } finally {
      if (draftInFlight === request) { draftInFlight = null; if (draftButton) draftButton.disabled = false; }
    }
  }
  function draw(today, message) {
    draftButton = null;
    card.replaceChildren(node('h2', 'Forge today'), button('Reload Forge today', load));
    if (!today) { card.append(node('p', message, 'muted')); return; }
    const token = generation, status = node('p', '', 'muted'); status.setAttribute('role', 'status'); status.setAttribute('aria-live', 'polite');
    draftButton = button('Install Forge division drafts', () => installDrafts(token, status)); draftButton.disabled = !!draftInFlight;
    card.append(draftButton, node('p', 'Creates standard division drafts; optional RELATIONSHIPS is skipped. Drafts with unmet dependencies stay blocked from activation.', 'muted'), status);
    if (today.status === 'not-started') {
      card.append(node('p', `Forge starts in ${today.startsInDays} day${today.startsInDays === 1 ? '' : 's'}. Day 1 of ${today.days}.`));
    } else if (today.status === 'graduated') {
      card.append(node('p', `Programme calendar ended (${today.days} days).`));
    } else {
      card.append(node('p', `Day ${today.day} of ${today.days}${today.phase ? ` · ${today.phase}` : ''}${today.status === 'paused' ? ' · paused' : ''}`));
    }
    card.append(node('p', `${today.dueReviews} review card${today.dueReviews === 1 ? '' : 's'} due today.`, 'muted'));
    if (!today.top.length) {
      if (today.status === 'active') card.append(node('p', 'Nothing to suggest yet. Tag a goal with a Forge division or add review cards.', 'muted'));
      return;
    }
    card.append(node('h3', today.scheduled ? 'Planned in your free time' : 'Top three suggestions'));
    if (!today.scheduled) card.append(node('p', 'These activities are suggestions in priority order.', 'muted'));
    const list = node('ol', '', 'list');
    for (const item of today.top) list.append(node('li', `${item.label} · ${item.minutes} min · ${item.why}`, 'list-item'));
    card.append(list);
  }
  // J4: counts of existing records per division; coverage stays "unknown" when there is nothing to judge.
  function drawActivity(week, target, heading = 'This week') {
    if (!week) return;
    target.append(node('h3', heading));
    const coverage = week.practiceCoverage === null || week.practiceCoverage === undefined ? 'unknown' : `${Math.round(week.practiceCoverage * 100)}%`;
    target.append(node('p', `${week.from} to ${week.to}${week.asOf ? ` · as of ${week.asOf}` : ''} · ${week.reviews} reviews · ${week.trainingAnswers} training answers · ${week.coachingAnswers} coaching answers · practice coverage ${coverage}`));
    target.append(node('p', 'Recorded practice only, not a skill score or weighted evidence coverage. Actual and planned minutes are unknown.', 'muted'));
    const unclassified = (week.unclassifiedReviews || 0) + (week.unclassifiedTrainingAnswers || 0) + (week.unclassifiedCoachingAnswers || 0);
    if (unclassified) target.append(node('p', `Unclassified provenance: ${unclassified} record${unclassified === 1 ? '' : 's'}; no division credit is inferred.`, 'muted'));
    const list = node('ul', '', 'list');
    for (const d of week.divisions) list.append(node('li', `${d.code}: ${d.practised ? 'recorded practice' : 'no recorded practice'}${d.hasActiveGoal ? ' · current active goal' : ''}`, 'list-item'));
    if (week.divisions.length) target.append(list);
  }
  function drawTomorrow(evening, target) {
    drawActivity(evening.today, target, 'Today’s recorded practice');
    // ADR 0081: one short drill on a day with no recorded practice, from the offer time. Text only; no button or new action.
    if (evening.offer) target.append(node('p', `No practice recorded today. A ${evening.offer.minutes}-minute drill: ${evening.offer.label}.`));
    const tomorrow = evening.tomorrow;
    target.append(node('h3', `Tomorrow${evening.tomorrowDate ? ` · ${evening.tomorrowDate}` : ''}`));
    if (tomorrow.status === 'paused') { target.append(node('p', 'Programme paused; no activities are suggested.')); return; }
    if (tomorrow.status === 'not-started') { target.append(node('p', `Programme has not started; ${tomorrow.startsInDays} day${tomorrow.startsInDays === 1 ? '' : 's'} until Day 1.`)); return; }
    if (tomorrow.status === 'graduated') { target.append(node('p', 'Programme calendar ended.')); return; }
    target.append(node('p', `Day ${tomorrow.day} of ${tomorrow.days} · suggestions only.`));
    if (!tomorrow.top.length) { target.append(node('p', 'No suggestions for tomorrow yet.', 'muted')); return; }
    const list = node('ol', '', 'list');
    for (const item of tomorrow.top) list.append(node('li', `${item.label} · ${item.minutes} min · ${item.why}`, 'list-item'));
    target.append(list);
  }
  // ADR 0064: the skill map, read on request (the route reads training history). Scores summarise existing assessments with
  // their provenance; null stays "not measured" or "no evidence", never zero. Readiness is a suggestion; nothing is locked.
  const percent = value => value === null || value === undefined ? 'no evidence' : `${Math.round(value * 100)}%`;
  function drawSkills(map, target) {
    if (!map || !Array.isArray(map.skills)) throw new Error('Unexpected skill map');
    target.replaceChildren(node('h3', 'Skill map'));
    target.append(node('p', 'Summaries of your existing assessed answers and review cards, labelled with where each score came from. Suggestions only; nothing is locked.', 'muted'));
    // ADR 0079: grouped by division in the order Core returns them. A coaching skill has no assisted mode and no review cards, so
    // independence and retention are "not measured"; its fluency compares timed answers with an authored practice pace guide.
    const divisions = [...new Set(map.skills.map(s => s.divisionKey))], items = new Map();
    for (const division of divisions) {
      const label = typeof division === 'string' && division.startsWith('forge.') ? division.slice('forge.'.length).toUpperCase() : 'Other';
      target.append(node('h4', label));
      const list = node('ul', '', 'list');
      for (const s of map.skills.filter(skill => skill.divisionKey === division)) {
        const coaching = s.evidenceType === 'coaching-attempts';
        const parts = [s.title];
        if (s.confidence === 'not started') parts.push('not started');
        else {
          parts.push(s.accuracy === null || s.accuracy === undefined ? 'accuracy: no assessed answer'
            : `accuracy ${s.accuracy.toFixed(1)} of 4 (${s.accuracyProvenance})`);
          parts.push(coaching ? 'independence not measured' : `independence ${percent(s.independence)}`, `confidence ${s.confidence}`);
        }
        if (coaching) parts.push('retention not measured');
        else parts.push(s.retention === null || s.retention === undefined ? 'retention: no cards' : `retention ${percent(s.retention)}${typeof s.meanStrongStreak === 'number' ? `, strong streak ${s.meanStrongStreak.toFixed(1)}` : ''}`);
        // A comparison with an authored guide, not a calibrated fluency grade (ADR 0071).
        parts.push(typeof s.fluency === 'number' && Number.isInteger(s.fluencyTurns) && s.fluencyTurns > 0
          ? `fluency ${percent(s.fluency)} of the last ${s.fluencyTurns} timed answers within the pace guide (${s.fluencyGuideVersion})`
          : 'fluency not measured');
        parts.push(s.readiness === 'ready' ? 'ready' : 'ahead of its prerequisites');
        const item = node('li', parts.join(' · '), 'list-item');
        // ADR 0082: up to three authored questions whose latest assessed answer scored below 3 of 4. Text only; no new action.
        const revisit = Array.isArray(s.revisit) ? s.revisit : [];
        if (revisit.length) {
          const sub = node('ul', '', 'list');
          for (const r of revisit) sub.append(node('li', `Revisit: ${r.title} (${Number.isInteger(r.score) ? r.score : Number(r.score).toFixed(1)} of 4, ${r.provenance})`, 'muted'));
          item.append(sub);
        }
        list.append(item); items.set(s.key, item);
      }
      target.append(list);
    }
    return items;
  }
  // ADR 0088: under each TECH skill, the explanations that help with it, the Lab exercises that practise it, what is still to put
  // right there, and the direct prerequisites that also need work. Text only. "Also needs work" never claims a cause.
  function drawConcepts(graph, items) {
    if (!graph || ![graph.skills, graph.explanations, graph.exercises].every(Array.isArray)) throw new Error('Unexpected concept graph');
    const titles = (rows, key) => new Map(rows.map(row => [row[key], row.title]));
    const skills = titles(graph.skills, 'key'), explanations = titles(graph.explanations, 'id'), exercises = titles(graph.exercises, 'key');
    const named = (keys, from) => keys.map(key => from.get(key)).filter(Boolean).join(', ');
    // Every line is worked out before any is shown, so an unexpected reply never leaves half the links on the page.
    const ready = graph.skills.map(s => [items.get(s.key), [
      ['Start here', named(s.startHere, skills), ' (also needs work)'],
      ['Explanations that help', named(s.explanations, explanations), ''],
      ['Lab practice', named(s.exercises, exercises), ''],
      ['Still to put right in the Lab', s.labMistakes.map(m => `${m.title} (${m.open.map(o => o.criterion).join(', ')})`).join(', '), '']
    ].filter(line => line[1])]).filter(([item, lines]) => item && lines.length);
    for (const [item, lines] of ready) {
      const sub = node('ul', '', 'list');
      for (const [label, text, after] of lines) sub.append(node('li', `${label}: ${text}${after}`, 'muted'));
      item.append(sub);
    }
  }
  async function loadSkills(token, target, trigger) {
    if (token !== generation) return;
    trigger.disabled = true; target.replaceChildren(node('p', 'Loading the skill map…', 'muted'));
    try {
      const map = await api('/forge/skills'); if (token !== generation) return;
      const items = drawSkills(map, target);
      // The map stays useful on its own, so a failed second read only says that its links are missing.
      try { const graph = await api('/forge/concepts'); if (token === generation) drawConcepts(graph, items); }
      catch { if (token === generation) target.append(node('p', 'Links to explanations and Lab exercises are unavailable. Show the skill map again to retry.', 'muted')); }
    }
    catch { if (token === generation) target.replaceChildren(node('p', 'Skill map is unavailable. Try again.', 'muted')); }
    finally { if (token === generation) trigger.disabled = false; }
  }
  async function load() {
    const token = ++generation;
    try {
      const today = await api('/forge/today');
      if (token !== generation) return; draw(today);
      const week = node('section'), evening = node('section'), skills = node('section');
      const skillButton = button('Show skill map', () => loadSkills(token, skills, skillButton));
      card.append(week, evening, skillButton, skills);
      const optional = async (path, target, render, failure) => {
        try { const value = await api(path); if (token === generation) render(value, target); }
        catch { if (token === generation) target.replaceChildren(node('p', failure, 'muted')); }
      };
      // Start both before awaiting either, so a cleared weekly continuation cannot start a new evening read.
      await Promise.all([
        optional('/forge/week', week, drawActivity, 'Weekly summary is unavailable. Reload to retry.'),
        optional('/forge/evening', evening, drawTomorrow, 'Evening review is unavailable. Reload to retry.')
      ]);
    } catch (error) {
      // Forge is off by default, and 404 until a programme exists: show a calm state, not an error banner.
      if (token === generation) draw(null, error?.status === 404
        ? 'Forge is off or has no programme yet.'
        : 'Forge today is unavailable. Reload to retry.');
    }
  }
  // Clear invalidates display/action closures; it does not pretend an already-dispatched Core command was undone.
  return { load, clear() { generation++; draftButton = null; card.replaceChildren(); } };
}
