// ADR 0091 slice 2: the training week in the briefing panel. Core works out the plan from the owner's shifts and preferences on every
// read; nothing is planned, stored or booked in the browser. Text enters the DOM through textContent or value only.
const DAYS = ['Sun', 'Mon', 'Tue', 'Wed', 'Thu', 'Fri', 'Sat'], MONTHS = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec'];

// Core's dates and local times are wall-clock strings; they are read as written, never through the browser's zone.
const dayName = date => { const [y, m, d] = date.split('-').map(Number); return `${DAYS[new Date(Date.UTC(y, m - 1, d)).getUTCDay()]} ${d} ${MONTHS[m - 1]}`; };
const clock = local => local.split('T')[1].slice(0, 5);

// The owner's numbers the page edits; the rest of the preferences (activities, exercises) are kept as Core sent them.
const NUMBERS = [
  ['sessionsPerDay', 'Main sessions a day', 0, 3, 1],
  ['minSleepMinutes', 'Least sleep (hours)', 4, 12, 60],
  ['minGapMinutes', 'Gap between sessions (hours)', 1, 12, 60],
  ['restDaysPerWeek', 'Rest days a week', 0, 6, 1],
  ['travelToWorkMinutes', 'Travel to work (minutes)', 0, 180, 1],
  ['travelToGymMinutes', 'Travel to the gym (minutes)', 0, 180, 1],
  ['shiftBufferMinutes', 'Buffer before a shift (minutes)', 0, 120, 1],
  ['maxSetsPerDay', 'Short home sets a day', 0, 6, 1],
];

export function initTraining({ api, node, button, notice }) {
  const card = node('div', '', 'card'); card.id = 'training';
  document.querySelector('[data-panel=briefing]').append(card);
  // Review E409-1: generation ends a signed-in view; reads counts every read so only the newest is shown; changes counts saves, so a
  // read that started before a save never brings older preferences back; draft counts edits, so a late reply never overwrites typing.
  let generation = 0, view = null, reads = 0, changes = 0, draft = 0;
  const status = node('p', '', 'muted'); status.setAttribute('role', 'status'); status.setAttribute('aria-live', 'polite');
  const week = node('div', '', 'list');
  const form = node('form', '', 'stack');

  const inputs = new Map();
  for (const [key, label, min, max, scale] of NUMBERS) {
    // Review E409-2: hours may hold half hours (6.5 h of sleep), so scaled fields take any step; Core checks the range.
    const input = node('input'); input.type = 'number'; input.min = String(min); input.max = String(max); input.step = scale === 1 ? '1' : 'any'; input.required = true;
    const wrapper = node('label', label); wrapper.append(input); inputs.set(key, { input, wrapper }); form.append(wrapper);
  }
  const wake = node('input'); wake.type = 'time'; wake.required = true; const wakeLabel = node('label', 'Wake at'); wakeLabel.append(wake);
  const slot = node('input'); slot.type = 'datetime-local'; const slotLabel = node('label', 'Court or partner free at (optional)'); slotLabel.append(slot);
  const save = node('button', 'Save training preferences', 'primary'); save.type = 'submit';
  form.prepend(node('h3', 'Training preferences'), wakeLabel); form.append(slotLabel, save);
  form.addEventListener('input', () => { draft++; });

  function fill() {
    const p = view.preferences;
    wake.value = p.wakeAt.slice(0, 5); slot.value = '';
    for (const [key, , , , scale] of NUMBERS) inputs.get(key).input.value = String(p[key] / scale);
  }

  function draw(plan) {
    week.replaceChildren();
    for (const day of plan.days) {
      week.append(node('h4', `${dayName(day.date)}${day.rest ? ' · rest' : ''}`));
      if (day.note) week.append(node('p', day.note, 'muted'));
      const shown = day.items;
      if (!shown.length) week.append(node('p', `Up at ${clock(day.wake)}. Nothing planned.`, 'muted'));
      for (const item of shown) {
        const row = node('div', '', 'list-item'); row.dataset.kind = item.kind;
        const title = item.kind === 'shift' ? 'Shift' : `${item.activity}${item.status === 'done' ? ' (done)' : ''}`;
        row.append(node('strong', `${clock(item.localStart)} · ${title} · ${item.minutes} min`), node('p', item.reason));
        if (item.detail) row.append(node('p', item.detail, 'muted'));
        week.append(row);
      }
    }
  }

  async function load() {
    const token = generation, id = ++reads, saves = changes, typed = draft;
    const current = () => token === generation && id === reads && saves === changes;
    card.replaceChildren(node('h2', 'Training week'), node('p', 'Worked out from your shifts and the preferences below. JARVIS never books a court or moves a shift.', 'muted'), status, week, form);
    try {
      const [preferences, plan] = await Promise.all([api('/workouts/preferences'), api('/workouts/plan')]);
      if (!current()) return;
      view = preferences; if (draft === typed) fill(); draw(plan);
    } catch { if (current()) week.replaceChildren(node('p', 'The training week is unavailable. Open this tab again to retry.', 'muted')); }
  }

  form.addEventListener('submit', async event => {
    event.preventDefault(); if (!view) return;
    const token = generation, base = view, mine = draft; save.disabled = true;
    const preferences = { ...base.preferences, wakeAt: `${wake.value}:00` };
    for (const [key, , , , scale] of NUMBERS) preferences[key] = Math.round(Number(inputs.get(key).input.value) * scale);
    const partner = base.preferences.activities.find(a => a.needsArrangement);
    if (slot.value && partner) preferences.arrangedSlots = [...base.preferences.arrangedSlots, { activity: partner.name, localStart: `${slot.value.slice(0, 16)}:00` }];
    try {
      const saved = await api('/workouts/preferences', { expectedRevision: base.revision, preferences }, 'PUT');
      if (token !== generation) return;
      // The saved revision is always kept, so the next save is current; newer typing stays on screen.
      changes++; view = saved; if (draft === mine) { fill(); status.textContent = 'Training preferences saved.'; }
      const id = ++reads, saves = changes;
      const plan = await api('/workouts/plan'); if (token === generation && id === reads && saves === changes) draw(plan);
    } catch (error) {
      if (token !== generation || draft !== mine) return;
      // What is typed stays. A change made elsewhere is reported for the owner to reload; Core's own wording explains a refused value.
      if (error.status === 409) status.textContent = 'The preferences changed somewhere else. Open this tab again to see them.';
      else if (error.status === 400) status.textContent = error.message;
      else notice(error.message, true);
    } finally { if (token === generation) save.disabled = false; }
  });

  return { load, clear() { generation++; view = null; status.textContent = ''; save.disabled = false; week.replaceChildren(); card.replaceChildren(); } };
}
