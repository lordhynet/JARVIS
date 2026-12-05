// Engineering Lab calculators (ADR 0055 §5). The capacity page: sliders for the owner's assumptions, each with an exact number beside
// it, and Core's full estimate with every formula written out. Core computes, validates and stores nothing; this panel only sends the
// inputs and shows what Core returns, through textContent only. The newest request wins, so a slow older answer never replaces it.
const CAPACITY = [
  { key: 'peakRequestsPerSecond', label: 'Peak requests per second', min: 1, max: 100000, step: 1, value: 1200 },
  { key: 'meanPayloadBytes', label: 'Mean payload bytes', min: 1, max: 1000000, step: 1, value: 2000 },
  { key: 'writeFraction', label: 'Write fraction', min: 0, max: 1, step: 0.05, value: 0.5 },
  { key: 'retentionDays', label: 'Retention days', min: 0, max: 3650, step: 1, value: 7 },
  { key: 'perWorkerRequestsPerSecond', label: 'Requests per second per worker', min: 1, max: 100000, step: 1, value: 200 },
  { key: 'headroomPercent', label: 'Headroom percent', min: 0, max: 200, step: 5, value: 25 },
  { key: 'replicationFactor', label: 'Replication factor', min: 1, max: 10, step: 1, value: 2 },
];

export function initLabs({ api, node, button, notice }) {
  const tab = node('button', 'Lab calculators'); tab.dataset.tab = 'labs'; document.querySelector('nav').append(tab);
  const panel = document.createElement('section'); panel.dataset.panel = 'labs'; panel.hidden = true; document.getElementById('workspace').append(panel);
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

  const format = value => Number.isInteger(value) ? value.toLocaleString('en-GB') : value.toLocaleString('en-GB', { maximumFractionDigits: 2 });

  return {
    async load() {
      // After an erase the shell blanks every panel field (after clear() ran), so a fully blank form means "start again": the public
      // defaults come back rather than seven missing values.
      if (CAPACITY.every(spec => fields[spec.key].value === '')) restoreDefaults();
      await estimate();
    },
    clear() { generation++; clearTimeout(timer); result.replaceChildren(); restoreDefaults(); },
  };

  function restoreDefaults() {
    for (const spec of CAPACITY) { fields[spec.key].value = String(spec.value); sliders[spec.key].value = String(spec.value); }
  }
}
