// Engineering Lab calculators (ADR 0055 §5). The capacity page: sliders for the owner's assumptions, each with an exact number beside
// it, and Core's full estimate with every formula written out. Core computes, validates and stores nothing; this panel only sends the
// inputs and shows what Core returns, through textContent only. The newest request wins, so a slow older answer never replaces it.
import { initExplanations } from './explanations.js';

const ALGORITHMS = ['insertion-sort', 'merge-sort', 'quick-sort', 'binary-search', 'bfs', 'dfs'];
const KINDS = { structural: 'Structural check', heuristic: 'Naming heuristic', 'from-declared-dependencies': 'From your declared dependencies' };
const SAMPLE_MODEL = 'OrderLine: order_id pk, product_id pk, product_name, qty\nCustomer: phone1, phone2, name\ndep OrderLine: product_id -> product_name';

// Parses the editor's lines into Core's DataModel. A line it can't read is refused with its number, before any request.
export function parseModel(text) {
  const entities = [], relationships = [], dependencies = [];
  const names = list => list.split(',').map(x => x.trim()).filter(x => x !== '');
  text.split('\n').forEach((raw, i) => {
    const line = raw.trim(); const where = `Line ${i + 1}`;
    if (line === '' || line.startsWith('#')) return;
    let m;
    if ((m = /^dep\s+([^:]+):(.+)->(.+)$/.exec(line))) {
      dependencies.push({ entity: m[1].trim(), determinant: names(m[2]), dependent: names(m[3]) });
    } else if ((m = /^rel\s+(\S+)\s+(one|many)-(one|many)\s+(\S+)(?:\s+via\s+(\S+))?$/.exec(line))) {
      relationships.push({ from: m[1], to: m[4], fromCardinality: m[2], toCardinality: m[3], ...(m[5] ? { via: m[5] } : {}) });
    } else if ((m = /^([^:\s]+)\s*:(.*)$/.exec(line))) {
      const attributes = names(m[2]).map(part => {
        const a = /^(\S+)(?:\s+(pk)|\s+fk\s+(\S+))?$/.exec(part);
        if (!a) throw Error(`${where}: write each column as "name", "name pk" or "name fk Target".`);
        return a[2] ? { name: a[1], key: 'primary' } : a[3] ? { name: a[1], key: 'foreign', references: a[3] } : { name: a[1] };
      });
      entities.push({ name: m[1], attributes });
    } else throw Error(`${where}: start with "Entity:", "dep" or "rel".`);
  });
  return { entities, relationships, ...(dependencies.length ? { dependencies } : {}) };
}

const CAPACITY = [
  { key: 'peakRequestsPerSecond', label: 'Peak requests per second', min: 1, max: 100000, step: 1, value: 1200 },
  { key: 'meanPayloadBytes', label: 'Mean payload bytes', min: 1, max: 1000000, step: 1, value: 2000 },
  { key: 'writeFraction', label: 'Write fraction', min: 0, max: 1, step: 0.05, value: 0.5 },
  { key: 'retentionDays', label: 'Retention days', min: 0, max: 3650, step: 1, value: 7 },
  { key: 'perWorkerRequestsPerSecond', label: 'Requests per second per worker', min: 1, max: 100000, step: 1, value: 200 },
  { key: 'headroomPercent', label: 'Headroom percent', min: 0, max: 200, step: 5, value: 25 },
  { key: 'replicationFactor', label: 'Replication factor', min: 1, max: 10, step: 1, value: 2 },
];

export function initLabs({ api, node, button, notice, practise = () => {} }) {
  const tab = node('button', 'Lab calculators'); tab.dataset.tab = 'labs'; document.querySelector('nav').append(tab);
  const panel = document.createElement('section'); panel.dataset.panel = 'labs'; panel.hidden = true; document.getElementById('workspace').append(panel);
  // ADR 0061: worked explanations, first in the Lab tab.
  const explanations = initExplanations({ api, node, button, practise }); panel.append(explanations.card);
  const card = node('div', '', 'card'); panel.append(card);
  card.append(node('h2', 'Capacity'));
  card.append(node('p', 'Move the sliders or type an exact value. Every figure shows its formula. Nothing is saved, and no AI is used.'));
  const inputs = node('div', '', 'stack');
  const result = node('div', '', 'stack'); result.dataset.capacityResult = '';
  const fields = {}, sliders = {};
  for (const spec of CAPACITY) {
    const row = node('div', '', 'list-item');
    const slider = document.createElement('input'); slider.type = 'range'; slider.setAttribute('aria-label', `${spec.label} slider`);
    const exact = document.createElement('input'); exact.type = 'number'; exact.setAttribute('aria-label', spec.label);
    for (const field of [slider, exact]) { field.min = String(spec.min); field.step = String(spec.step); field.value = String(spec.value); }
    slider.max = String(spec.max);                                     // the slider covers the usual range; the number box takes any value Core accepts
    slider.addEventListener('input', () => { exact.value = slider.value; schedule(); });
    exact.addEventListener('input', () => { if (exact.value !== '') slider.value = exact.value; schedule(); });
    row.append(node('strong', spec.label), slider, exact);
    inputs.append(row); fields[spec.key] = exact; sliders[spec.key] = slider;
  }
  card.append(inputs, button('Estimate', () => estimate()), result);
  let generation = 0, sequence = 0, timer = null;

  // The algorithm step player (ADR 0055 §5): Core traces its own fixed implementation of the chosen algorithm on the owner's input;
  // the player steps through that trace (step, back, play, reset) with the running counts. Nothing the owner types is executed here.
  const algo = node('div', '', 'card'); panel.append(algo);
  algo.append(node('h2', 'Algorithms'), node('p', 'Trace a sort, a binary search or a graph walk, then step through it. Nothing is saved.'));
  const algorithm = document.createElement('select'); algorithm.setAttribute('aria-label', 'Algorithm');
  for (const name of ALGORITHMS) { const option = document.createElement('option'); option.value = name; option.textContent = name; algorithm.append(option); }
  const text = label => { const input = document.createElement('input'); input.type = 'text'; input.setAttribute('aria-label', label); return input; };
  const values = text('Values'), target = text('Target'), nodes = text('Nodes'), edges = text('Edges'), start = text('Start node');
  restoreAlgorithmDefaults();
  const player = node('div', '', 'stack'); player.dataset.algorithmPlayer = '';
  const showFields = () => {
    const graph = algorithm.value === 'bfs' || algorithm.value === 'dfs';
    values.hidden = graph; target.hidden = algorithm.value !== 'binary-search'; nodes.hidden = edges.hidden = start.hidden = !graph;
  };
  algorithm.addEventListener('change', showFields); showFields();
  algo.append(algorithm, values, target, nodes, edges, start, button('Trace', () => trace()), player);
  let steps = [], position = 0, playing = null, traced = null;

  function numbers(input, label) {
    const parts = input.value.split(',').map(x => x.trim()).filter(x => x !== '');
    if (!parts.every(x => /^-?\d+$/.test(x))) throw Error(`${label}: use whole numbers separated by commas.`);
    return parts.map(Number);
  }
  function whole(input, label) { if (!/^-?\d+$/.test(input.value.trim())) throw Error(`${label}: use a whole number.`); return Number(input.value.trim()); }

  async function trace() {
    // E228-1: stopping redraws the player, so no Pause stays on screen while the new trace loads.
    const token = generation; stop(true);
    try {
      const graph = algorithm.value === 'bfs' || algorithm.value === 'dfs';
      const body = graph
        ? { algorithm: algorithm.value, nodes: whole(nodes, 'Nodes'), start: whole(start, 'Start node'), edges: edges.value.split(',').map(x => x.trim()).filter(x => x !== '').map(pair => {
            const m = /^(\d+)\s*-\s*(\d+)$/.exec(pair); if (!m) throw Error('Edges: write each as from-to, for example 0-1.'); return { from: Number(m[1]), to: Number(m[2]) }; }) }
        : { algorithm: algorithm.value, values: numbers(values, 'Values'), ...(algorithm.value === 'binary-search' ? { target: whole(target, 'Target') } : {}) };
      const view = await api('/lab/v1/labs/algorithm', body, 'POST');
      if (token !== generation) return;
      stop(); traced = view; steps = view.steps; position = 0; render();                        // a new trace always starts paused
    } catch (error) { if (token === generation) { traced = null; steps = []; player.replaceChildren(); notice(error.message, true); } }
  }

  function render() {
    if (!traced) { player.replaceChildren(); return; }
    const step = steps[position];
    const list = items => `[${items.join(', ')}]`;
    const current = node('div', '', 'list-item'); current.dataset.step = String(position);
    current.append(node('strong', `Step ${position + 1} of ${steps.length}: ${step.operation}`),
      node('p', `Involved: ${list(step.involved)}`), node('p', `State: ${list(step.state)}`),
      node('p', `Comparisons ${step.comparisons} · swaps ${step.swaps}`));
    if (step.note) current.append(node('p', step.note));
    const controls = node('div', '', 'actions');
    const back = button('Back', () => { stop(); if (position > 0) { position--; render(); } });
    const forward = button('Step', () => { stop(); if (position < steps.length - 1) { position++; render(); } });
    // The action matches the label it was drawn with: Pause only ever stops, Play only ever starts.
    const play = playing ? button('Pause', () => stop(true)) : button('Play', () => run());
    const reset = button('Reset', () => { stop(); position = 0; render(); });
    back.disabled = position === 0; forward.disabled = position === steps.length - 1;
    controls.append(back, forward, play, reset);
    player.replaceChildren(node('h3', `${traced.algorithm} on ${list(traced.input)}`), current, controls,
      node('p', `Result ${list(traced.result)} · ${traced.comparisons} comparisons · ${traced.swaps} swaps · ${traced.version}`));
  }
  function run() {
    if (playing || !traced) return;                                                        // never two timers
    if (position >= steps.length - 1) position = 0;
    playing = setInterval(() => { if (position < steps.length - 1) { position++; render(); } else stop(true); }, 600); render();
  }
  function stop(redraw = false) { if (playing) { clearInterval(playing); playing = null; if (redraw) render(); } }

  function schedule() { clearTimeout(timer); timer = setTimeout(() => estimate(), 250); }

  async function estimate() {
    clearTimeout(timer);
    const token = generation, mine = ++sequence;
    // E227-1: a blank box is a missing assumption, never a zero (an explicit 0 is a real value). Nothing is sent until all seven are
    // given, and any older answer still on its way is dropped by the sequence above.
    const missing = CAPACITY.filter(spec => fields[spec.key].value.trim() === '');
    if (missing.length) {
      const hint = node('p', `Fill in ${missing.map(spec => spec.label.toLowerCase()).join(', ')} to see the estimate.`); hint.dataset.capacityMissing = '';
      result.replaceChildren(hint); return;
    }
    const body = Object.fromEntries(CAPACITY.map(spec => [spec.key, Number(fields[spec.key].value)]));
    try {
      const view = await api('/lab/v1/labs/capacity', body, 'POST');
      if (token !== generation || mine !== sequence) return;
      result.replaceChildren(node('h3', 'Estimate'));
      for (const figure of view.figures) {
        const row = node('div', '', 'list-item'); row.dataset.figure = figure.name;
        row.append(node('strong', `${figure.name}: ${format(figure.value)} ${figure.unit}`), node('p', figure.formula),
          node('p', figure.grading === 'Exact' ? 'Graded exactly' : 'Graded within 5 per cent'));
        result.append(row);
      }
      result.append(node('p', view.caveat), node('p', `Calculator ${view.version}`));
    } catch (error) {
      if (token === generation && mine === sequence) { result.replaceChildren(); notice(error.message, true); }
    }
  }

  // The data-model editor (ADR 0055 §5): the owner writes the model in a few plain lines, Core checks it, and each finding is shown
  // with what kind of check produced it. The page only parses the lines into Core's model; it never judges the model itself.
  const model = node('div', '', 'card'); panel.append(model);
  model.append(node('h2', 'Data model'), node('p', 'One line per entity, "Entity: column, column pk, column fk Target". Declare dependencies as ' +
    '"dep Entity: a, b -> c" and relationships as "rel From one-many To" (add "via Link" for many-many). Nothing is saved.'));
  const source = document.createElement('textarea'); source.setAttribute('aria-label', 'Model'); source.rows = 8; source.value = SAMPLE_MODEL;
  const findings = node('div', '', 'stack'); findings.dataset.modelFindings = '';
  model.append(source, button('Check model', () => check()), findings);

  async function check() {
    const token = generation;
    try {
      const body = parseModel(source.value);
      const report = await api('/lab/v1/labs/data-model', body, 'POST');
      if (token !== generation) return;
      findings.replaceChildren(node('h3', report.findings.length ? `${report.findings.length} findings` : 'No findings'));
      for (const finding of report.findings) {
        const row = node('div', '', 'list-item'); row.dataset.finding = finding.rule;
        row.append(node('strong', `${finding.entity}: ${finding.rule}`), node('p', finding.detail), node('p', KINDS[finding.kind] ?? finding.kind));
        findings.append(row);
      }
      if (report.notice) findings.append(node('p', report.notice));
      findings.append(node('p', `Checker ${report.version}`));
    } catch (error) { if (token === generation) { findings.replaceChildren(); notice(error.message, true); } }
  }

  // Lab exercises as exams (ADR 0055 §2–§3, using ADR 0052's exam drill): the catalogue shows each task and its fixed inputs, never a
  // solution. Starting one opens an exam drill in Core; the owner answers with a typed prediction that Core grades, or reveals the worked
  // solution first (marking the answer assisted), or skips. The worked solution appears only once Core shows it for the step.
  const exams = node('div', '', 'card'); panel.append(exams);
  exams.append(node('h2', 'Lab exercises'), node('p', 'Start an exercise as an exam: predict the answer, then see how Core grades it. Grades are diagnostic and never change your cards.'));
  const catalogue = node('div', '', 'stack'); catalogue.dataset.labCatalogue = '';
  const mistakes = node('div', '', 'stack'); mistakes.dataset.labMistakes = '';                       // ADR 0087: criteria still to put right
  const examView = node('div', '', 'stack'); examView.dataset.labExam = '';
  exams.append(button('Load exercises', () => loadExercises()), mistakes, catalogue, examView);
  // LEXAM-1: every exam action records the connection (generation) and the exam it acts on, and after each answer from Core does nothing
  // more if either has changed; examSeq makes the newest Start exam win. LEXAM-2: an answer's or a reveal's request id is kept until the
  // drill has been read back and shown, so a retry after a lost read replays instead of sending a new request.
  let examSession = null, exam = null, pendingSubmit = null, pendingReveal = null, examSeq = 0, listSeq = 0;

  async function loadExercises() {
    const token = generation, mine = ++listSeq;                                                     // the newest load wins
    try {
      // The exercises show whatever happens to the mistakes read. A Core without that route (404) has no list; any other failure is
      // 'unavailable', so it never looks like an empty list.
      const [list, open] = await Promise.all([api('/lab/v1/labs/exercises'),
        api('/lab/v1/labs/mistakes').catch(error => error.status === 404 ? null : 'unavailable')]);
      if (token !== generation || mine !== listSeq) return;
      renderMistakes(open, list); catalogue.replaceChildren();
      for (const exercise of list) {
        const row = node('div', '', 'list-item'); row.dataset.exercise = exercise.key;
        row.append(node('strong', exercise.title), node('p', exercise.task));
        if (exercise.withheld) row.append(node('p', 'This exercise is an open exam. Finish or reveal it first.'));
        row.append(button('Start exam', () => startExam(exercise)));
        catalogue.append(row);
      }
    } catch (error) { if (token === generation && mine === listSeq) notice(error.message, true); }   // an older load's failure says nothing
  }

  function renderMistakes(open, exercises) {
    mistakes.replaceChildren();
    if (open === 'unavailable') {
      mistakes.append(node('h3', 'To put right'), node('p', "This list couldn't be loaded, so there may be criteria it isn't showing. The exercises below still work."),
        button('Load this list again', () => loadExercises()));
      return;
    }
    if (!open?.length) return;
    mistakes.append(node('h3', 'To put right'), node('p', 'Criteria you missed and have not yet met without help.'));
    for (const entry of open) {
      const row = node('div', '', 'list-item'); row.dataset.mistake = entry.key; row.append(node('strong', entry.title));
      for (const m of entry.open) row.append(node('p', `${m.criterion}: missed ${m.timesMissed === 1 ? 'once' : `${m.timesMissed} times`}, last on ${new Date(m.lastMissedAt).toLocaleDateString('en-GB')}`));
      const exercise = exercises.find(e => e.key === entry.key && e.version === entry.exerciseVersion);
      if (exercise) row.append(button('Try again', () => startExam(exercise)));
      mistakes.append(row);
    }
  }

  async function startExam(exercise) {
    const token = generation, mine = ++examSeq; const stale = () => token !== generation || mine !== examSeq;
    try {
      let session = examSession;
      if (!session) {
        session = (await api('/sessions', { activity: 'General', title: 'Lab exam', deviceId: null }, 'POST')).id;
        if (token !== generation) return;                                                  // a clear since: never keep the old session
        examSession = session;
        if (stale()) return;
      }
      const view = await api('/training/drills', { requestId: crypto.randomUUID(), sessionId: session, mode: 'RapidDrill', questionId: exercise.id, exam: true }, 'POST');
      if (stale()) return;
      exam = { exercise, view }; pendingSubmit = null; pendingReveal = null; renderExam(null); await loadExercises();
    } catch (error) { if (!stale()) notice(error.message, true); }
  }

  function predictionFields(exercise) {
    const box = node('div', '', 'stack'); const read = [];
    const input = (label, type = 'text') => { const field = document.createElement(type === 'textarea' ? 'textarea' : 'input'); if (type !== 'textarea') field.type = type; field.setAttribute('aria-label', label); box.append(node('strong', label), field); return field; };
    if (exercise.kind === 'capacity') {
      const figures = exercise.criteria.map(c => [c, input(c, 'number')]);
      read.push(p => {
        const values = {};
        for (const [c, f] of figures) if (f.value !== '') { const n = Number(f.value); if (!Number.isFinite(n)) throw Error(`${c}: use a finite number.`); values[c] = n; }   // LEXAM-L1
        p.figures = values;
      });
    } else if (exercise.kind === 'algorithm') {
      for (const c of exercise.criteria) {
        const f = input(c);
        read.push(p => {
          if (f.value.trim() === '') return;
          if (c === 'Result') { const parts = f.value.split(',').map(x => x.trim()); if (!parts.every(x => /^-?\d+$/.test(x))) throw Error('Result: use whole numbers separated by commas.'); p.result = parts.map(Number); }
          else { if (!/^\d+$/.test(f.value.trim())) throw Error(`${c}: use a whole number.`); p[c.toLowerCase()] = Number(f.value.trim()); }
        });
      }
    } else {
      const f = input('Findings (one rule@entity per line)', 'textarea');
      read.push(p => { p.findings = f.value.split('\n').map(x => x.trim()).filter(x => x !== ''); });
    }
    return { box, read: () => { const p = {}; for (const r of read) r(p); return p; } };
  }

  function renderExam(attempt) {
    if (!exam) { examView.replaceChildren(); return; }
    const { exercise, view } = exam; const step = view.drill.steps[0];
    examView.replaceChildren(node('h3', `Exam: ${exercise.title}`), node('p', step.prompt));
    if (attempt?.lab) {
      const graded = node('div', '', 'stack'); graded.dataset.labGrade = String(attempt.lab.met);
      graded.append(node('strong', `${attempt.lab.met} of ${attempt.lab.criteria.length} criteria met${attempt.assisted ? ' (assisted)' : ''}`));
      for (const c of attempt.lab.criteria) graded.append(node('p', `${c.met ? 'Met' : 'Not met'}: ${c.criterion}`));
      examView.append(graded);
    } else if (attempt?.skipped) examView.append(node('p', 'Skipped.'));
    if (step.withheld) examView.append(node('p', 'The worked solution is hidden until you answer, reveal or skip.'));
    else if (step.reference) { const solution = node('p', step.reference); solution.dataset.labSolution = ''; examView.append(solution); }
    if (view.drill.status !== 'Active') return;
    const form = predictionFields(exercise);
    examView.append(form.box, button('Submit prediction', () => submit(form.read)));
    if (step.withheld) examView.append(button('Reveal (marks this attempt assisted)', () => reveal()));          // LEXAM-2: once only
    examView.append(button('Skip', () => submit(null)));
  }

  async function submit(read) {
    const token = generation, shown = exam; const { exercise, view } = shown; const stale = () => token !== generation || exam !== shown;
    try {
      const prediction = read ? read() : null;
      const body = { sessionId: examSession, questionId: exercise.id, questionVersion: exercise.version, mode: 'RapidDrill', text: null,
        skipped: prediction === null, drillId: view.drill.id, stepIndex: 0, ...(prediction ? { prediction } : {}) };
      // The request id is kept until the graded drill is shown, so a retry after a lost answer or a failed read replays instead of grading twice.
      const key = JSON.stringify(body); if (pendingSubmit?.key !== key) pendingSubmit = { key, id: crypto.randomUUID() };
      const sent = pendingSubmit;
      const attempt = await api('/training/attempts', { requestId: sent.id, ...body }, 'POST');
      if (stale()) return;
      const current = await api(`/training/drills/${view.drill.id}`);
      if (stale()) return;
      if (pendingSubmit === sent) pendingSubmit = null;
      exam = { exercise, view: current }; renderExam(attempt); await loadExercises();                         // the catalogue notice clears
    } catch (error) { if (!stale()) notice(error.message, true); }
  }

  async function reveal() {
    if (!confirm('Reveal the worked solution? Your answer will be marked assisted.')) return;
    const token = generation, shown = exam; const { exercise, view } = shown; const stale = () => token !== generation || exam !== shown;
    try {
      const key = `${view.drill.id}:${view.drill.revision}`; if (pendingReveal?.key !== key) pendingReveal = { key, id: crypto.randomUUID() };
      const sent = pendingReveal;
      await api(`/training/drills/${view.drill.id}/steps/0/reveal`, { requestId: sent.id, expectedRevision: view.drill.revision }, 'POST');
      if (stale()) return;
      const current = await api(`/training/drills/${view.drill.id}`);
      if (stale()) return;
      if (pendingReveal === sent) pendingReveal = null;
      exam = { exercise, view: current }; renderExam(null); await loadExercises();
    } catch (error) { if (!stale()) notice(error.message, true); }
  }

  const format = value => Number.isInteger(value) ? value.toLocaleString('en-GB') : value.toLocaleString('en-GB', { maximumFractionDigits: 2 });

  return {
    async load() {
      // After an erase the shell blanks every panel field (after clear() ran), so a fully blank form means "start again": the public
      // defaults come back rather than missing values.
      if (CAPACITY.every(spec => fields[spec.key].value === '')) restoreDefaults();
      if ([values, target, nodes, edges, start].every(field => field.value === '')) restoreAlgorithmDefaults();
      if (source.value === '') source.value = SAMPLE_MODEL;                                   // the model text too
      // BEX-M1: start both reads together, so each takes its own generation before any await. A clear() during the estimate can't
      // start an explanations read afterwards, and the explanations card doesn't wait on the estimate.
      await Promise.all([estimate(), explanations.load()]);
    },
    clear() {
      explanations.clear();
      generation++; clearTimeout(timer); result.replaceChildren(); findings.replaceChildren(); stop(); traced = null; steps = []; position = 0; player.replaceChildren();
      examSession = null; exam = null; pendingSubmit = null; pendingReveal = null; examSeq++; mistakes.replaceChildren(); catalogue.replaceChildren(); examView.replaceChildren();
      restoreDefaults(); restoreAlgorithmDefaults(); source.value = SAMPLE_MODEL;
    },
  };

  function restoreDefaults() {
    for (const spec of CAPACITY) { fields[spec.key].value = String(spec.value); sliders[spec.key].value = String(spec.value); }
  }
  function restoreAlgorithmDefaults() {
    values.value = '3, 1, 2'; target.value = '9'; nodes.value = '4'; edges.value = '0-1, 1-2, 2-3'; start.value = '0';
  }
}
