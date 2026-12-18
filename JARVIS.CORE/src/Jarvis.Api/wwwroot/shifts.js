// ADR 0091 slice 1: the owner's work shifts in the briefing panel. Core holds the shifts and checks overlaps, the limits and the 14-day
// removal; nothing is stored in the browser, and nothing here books, sends or acts. Text enters the DOM through textContent or value only.
const DAYS = ['Sun', 'Mon', 'Tue', 'Wed', 'Thu', 'Fri', 'Sat'], MONTHS = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec'];

// Core's local times are wall-clock strings such as 2026-12-21T15:30:00; they are read as written, never through the browser's zone.
const parts = local => { const [date, time] = local.split('T'); const [y, m, d] = date.split('-').map(Number); return { date, time: time.slice(0, 5), y, m, d }; };
const dayName = local => { const p = parts(local); return `${DAYS[new Date(Date.UTC(p.y, p.m - 1, p.d)).getUTCDay()]} ${p.d} ${MONTHS[p.m - 1]}`; };
const length = minutes => `${Math.floor(minutes / 60)} h${minutes % 60 ? ` ${minutes % 60} min` : ''}`;

export function initShifts({ api, node, button, notice }) {
  const card = node('div', '', 'card'); card.id = 'shifts';
  document.querySelector('[data-panel=briefing]').append(card);
  let generation = 0, editing = null, pending = null, loads = 0, applied = 0, changes = 0, draft = 0;
  const known = new Map();
  const status = node('p', '', 'muted'); status.setAttribute('role', 'status'); status.setAttribute('aria-live', 'polite');
  const list = node('div', '', 'list');
  const form = node('form', '', 'stack');

  function field(label, type) { const input = node('input'); input.type = type; input.required = type !== 'text' || label === 'Time zone'; const wrapper = node('label', label); wrapper.append(input); return { input, wrapper }; }
  const heading = node('h3', 'New shift'), date = field('Date', 'date'), start = field('Starts', 'time'), end = field('Ends (an earlier time means the next day)', 'time'),
    place = field('Place (optional)', 'text'), zone = field('Time zone', 'text');
  place.input.maxLength = 80; zone.input.maxLength = 100;
  const save = node('button', 'Save shift', 'primary'); save.type = 'submit';
  const cancel = button('Stop editing', () => { blank(); status.textContent = ''; });
  form.append(heading, date.wrapper, start.wrapper, end.wrapper, place.wrapper, zone.wrapper, save, cancel);

  function blank() {
    draft++; editing = null; pending = null; heading.textContent = 'New shift'; cancel.hidden = true; date.input.value = start.input.value = end.input.value = place.input.value = '';
    zone.input.value = Intl.DateTimeFormat().resolvedOptions().timeZone || 'Europe/London';
  }
  function edit(shift) {
    draft++; editing = shift; pending = null; heading.textContent = `Edit the ${dayName(shift.localStart)} shift`; cancel.hidden = false;
    date.input.value = parts(shift.localStart).date; start.input.value = parts(shift.localStart).time; end.input.value = parts(shift.localEnd).time;
    place.input.value = shift.place; zone.input.value = shift.timeZone; date.input.focus();
  }
  const typed = () => ({ localStart: `${date.input.value}T${start.input.value}:00`, localEnd: `${date.input.value}T${end.input.value}:00`,
    place: place.input.value.trim() || null, timeZone: zone.input.value.trim(), source: 'typed' });

  function draw() {
    list.replaceChildren();
    if (!known.size) { list.append(node('p', 'No shifts yet.', 'muted')); return; }
    let day = '';
    for (const s of [...known.values()].sort((a, b) => a.startsAt.localeCompare(b.startsAt) || a.id.localeCompare(b.id))) {
      const name = dayName(s.localStart); if (name !== day) { day = name; list.append(node('h4', name)); }
      const item = node('div', '', 'list-item'); item.dataset.shift = s.id;
      const crosses = parts(s.localEnd).date !== parts(s.localStart).date ? ' (next day)' : '';
      item.append(node('strong', `${parts(s.localStart).time} – ${parts(s.localEnd).time}${crosses}`),
        node('p', `${length(s.minutes)}${s.place ? ` · ${s.place}` : ''}${s.timeZone === Intl.DateTimeFormat().resolvedOptions().timeZone ? '' : ` · ${s.timeZone}`}`),
        button('Edit', () => edit(known.get(s.id) ?? s)), button('Delete', () => remove(s.id)));
      list.append(item);
    }
  }

  async function read(token) {
    // A save or delete that finished while this list was on its way is newer than the list, so the list is dropped.
    const mine = ++loads, seen = changes, shifts = await api('/shifts'); if (token !== generation) return false;
    if (mine < applied || seen !== changes) return true;
    applied = mine; known.clear(); for (const s of shifts) known.set(s.id, s); return true;
  }
  async function load() {
    const token = generation;
    card.replaceChildren(node('h2', 'Work shifts'), node('p', 'Shifts you add, so JARVIS can plan around them. Past shifts go 14 days after they end. JARVIS never changes a shift on its own.', 'muted'), status, list, form);
    try { if (await read(token)) draw(); }
    catch { if (token === generation) list.replaceChildren(node('p', 'Shifts are unavailable. Open this tab again to retry.', 'muted')); }
  }

  async function remove(id) {
    const token = generation, shift = known.get(id); if (!shift || !confirm(`Delete the ${dayName(shift.localStart)} shift?`)) return;
    try {
      await api(`/shifts/${id}?expectedRevision=${shift.revision}`, undefined, 'DELETE'); if (token !== generation) return;
      changes++; known.delete(id); if (editing?.id === id) blank(); status.textContent = 'Shift deleted.';
    } catch (error) {
      if (token !== generation) return;
      status.textContent = error.status === 409 ? 'The shift has changed. Check it, then delete it again.' : error.status === 404 ? 'That shift was already deleted.' : 'The shift wasn’t deleted. Try again.';
      await read(token).catch(() => false); if (token !== generation) return;
    }
    if (token === generation) draw();
  }

  form.addEventListener('submit', async event => {
    event.preventDefault(); const token = generation, mine = draft, shift = typed(), target = editing; save.disabled = true;
    try {
      let saved;
      if (target) saved = await api(`/shifts/${target.id}`, { expectedRevision: target.revision, shift }, 'PUT');
      else {
        // The request id is kept until Core answers, so trying again after a lost reply can't add the shift twice.
        const key = JSON.stringify(shift); if (pending?.key !== key) pending = { key, id: crypto.randomUUID() };
        saved = await api('/shifts', { requestId: pending.id, shift });
      }
      if (token !== generation) return;
      // The owner may have moved on to another shift while this one was saving; what they are typing now stays.
      changes++; known.set(saved.id, saved); if (draft === mine) { blank(); status.textContent = `${dayName(saved.localStart)} shift saved.`; } draw();
    } catch (error) {
      if (token !== generation || draft !== mine) return;
      // What is typed stays. An overlap or a limit is Core's own wording; a change made elsewhere is reloaded for the owner to check.
      if (target && error.status === 409) {
        const fresh = await read(token).catch(() => false); if (token !== generation || draft !== mine) return;
        if (!fresh || !known.has(target.id)) { status.textContent = error.message; return; }
        editing = known.get(target.id); draw(); status.textContent = error.message || 'The shift was changed somewhere else. Check it above, then save again.';
      } else if (target && error.status === 404) { editing = null; heading.textContent = 'New shift'; known.delete(target.id); draw(); status.textContent = 'That shift was deleted. Your times are still here; save them to add a new one.'; }
      else if ([400, 409].includes(error.status)) status.textContent = error.message;
      else notice(error.message, true);
    } finally { if (token === generation) save.disabled = false; }
  });

  blank();
  return { load, clear() { generation++; applied = 0; known.clear(); blank(); status.textContent = ''; save.disabled = false; list.replaceChildren(); card.replaceChildren(); } };
}
