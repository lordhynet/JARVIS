// ADR 0086 slice 3: the owner's household routines in the briefing panel. Core holds the routines, decides which day it is and what is
// ticked; nothing is stored in the browser, and nothing here can act on a device. Text enters the DOM through textContent or value only.
const WEEK = ['Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday', 'Sunday'];
const WORDS = ['title', 'steps', 'days', 'time', 'timeZone', 'reminder', 'enabled', 'voiceAllowed'];   // what the owner writes

export function initRoutines({ api, node, button, notice }) {
  const card = node('div', '', 'card'); card.id = 'routines';
  document.querySelector('[data-panel=briefing]').append(card);
  let generation = 0, editing = null, pending = null, draft = {}, loads = 0, applied = 0, draws = 0;
  const known = new Map(), deleted = new Set();                                                       // by id: the newest revision Core has sent
  const status = node('p', '', 'muted'); status.setAttribute('role', 'status'); status.setAttribute('aria-live', 'polite');
  const list = node('div', '', 'list');
  const form = node('form', '', 'stack');

  function field(label, type = 'text') {
    const input = node(type === 'textarea' ? 'textarea' : 'input'); if (type !== 'textarea') input.type = type;
    const wrapper = node('label', type === 'checkbox' ? '' : label); wrapper.append(input); if (type === 'checkbox') wrapper.append(` ${label}`);
    return { input, wrapper };
  }
  const heading = node('h3', 'New routine'), title = field('Routine name'), steps = field('Steps, one on each line', 'textarea'),
    time = field('Time', 'time'), zone = field('Time zone'), reminder = field('Remind me when it is due', 'checkbox'), voice = field('Allow voice to read this routine (its words go to the voice provider)', 'checkbox'), enabled = field('Use this routine', 'checkbox');
  title.input.maxLength = 80; title.input.required = true; steps.input.rows = 4; steps.input.required = true; time.input.required = true; zone.input.required = true;
  const days = WEEK.map(day => ({ day, ...field(day, 'checkbox') }));
  const dayBox = node('fieldset'); dayBox.append(node('legend', 'Days'), ...days.map(d => d.wrapper));
  const save = node('button', 'Save routine', 'primary'); save.type = 'submit';
  const cancel = button('Stop editing', () => { blank(); status.textContent = ''; });
  form.append(heading, title.wrapper, steps.wrapper, dayBox, time.wrapper, zone.wrapper, reminder.wrapper, voice.wrapper, enabled.wrapper, save, cancel);

  // While a save is on its way its draft is locked, so nothing typed can be lost. Opening another draft unlocks the form, and the save
  // then leaves that draft alone.
  function lock(on) { for (const input of form.querySelectorAll('input, textarea')) input.disabled = on; }
  function open(routine) { editing = routine; pending = null; draft = {}; lock(false); }
  function blank() {
    open(null); heading.textContent = 'New routine'; cancel.hidden = true; title.input.value = steps.input.value = ''; time.input.value = '18:00';
    zone.input.value = Intl.DateTimeFormat().resolvedOptions().timeZone || 'Europe/London'; reminder.input.checked = voice.input.checked = false; enabled.input.checked = true;
    for (const d of days) d.input.checked = false;
  }
  function edit(routine) {
    open(routine); heading.textContent = `Edit ${routine.title}`; cancel.hidden = false; title.input.value = routine.title; steps.input.value = routine.steps.join('\n');
    time.input.value = routine.time.slice(0, 5); zone.input.value = routine.timeZone; reminder.input.checked = routine.reminder; voice.input.checked = routine.voiceAllowed; enabled.input.checked = routine.enabled;
    for (const d of days) d.input.checked = routine.days.includes(d.day);
    title.input.focus();
  }
  const typed = () => ({ title: title.input.value.trim(), steps: steps.input.value.split('\n').map(s => s.trim()).filter(Boolean), days: days.filter(d => d.input.checked).map(d => d.day),
    time: `${time.input.value}:00`, timeZone: zone.input.value.trim(), reminder: reminder.input.checked, enabled: enabled.input.checked, voiceAllowed: voice.input.checked });
  const sameWords = (a, b) => WORDS.every(k => JSON.stringify(a[k]) === JSON.stringify(b[k]));

  const when = r => `${r.days.length === 7 ? 'Every day' : WEEK.filter(d => r.days.includes(d)).join(', ')} at ${r.time.slice(0, 5)}${r.timeZone === Intl.DateTimeFormat().resolvedOptions().timeZone ? '' : ` (${r.timeZone})`}`;
  // A reply can arrive after a newer one, so the highest revision wins and a deleted routine stays gone.
  function learn(routine) { const had = known.get(routine.id); if (!deleted.has(routine.id) && (!had || routine.revision >= had.revision)) known.set(routine.id, routine); }

  function draw() {
    draws++;
    list.replaceChildren();
    if (!known.size) { list.append(node('p', 'No routines yet.', 'muted')); return; }
    for (const r of [...known.values()].sort((a, b) => Number(b.dueToday) - Number(a.dueToday) || a.time.localeCompare(b.time) || a.title.localeCompare(b.title))) list.append(row(r));
  }
  function row(r) {
    const item = node('div', '', 'list-item'); item.dataset.routine = r.id;
    const state = !r.enabled ? 'Not in use' : r.doneToday ? 'Done today' : r.dueToday ? 'Due today' : 'Not due today';
    const ticks = node('fieldset'); ticks.append(node('legend', `${r.tickedToday.length} of ${r.steps.length} done today`));
    r.steps.forEach((text, i) => {
      const step = field(text, 'checkbox'); step.input.checked = r.tickedToday.includes(i + 1); step.input.dataset.step = i + 1;
      step.input.addEventListener('change', () => tick(r.id, i + 1, step.input.checked, ticks)); ticks.append(step.wrapper);
    });
    item.append(node('strong', r.title), node('p', `${state} · ${when(r)}${r.reminder ? ' · Reminder on' : ''}${r.voiceAllowed ? ' · Voice can read it' : ''}`), ticks,
      button('Edit', () => edit(known.get(r.id) ?? r)), button('Delete', () => remove(r.id)));
    return item;
  }

  async function read(token) {
    const mine = ++loads, had = [...known.keys()], routines = await api('/household/routines'); if (token !== generation) return false;
    if (mine < applied) return true;                                                                  // a newer list is already shown
    applied = mine; const ids = new Set(routines.map(r => r.id));
    for (const id of had) if (!ids.has(id)) { deleted.add(id); known.delete(id); }                    // known before, gone now: deleted. One added since isn't in `had`
    routines.forEach(learn); return true;
  }
  async function load() {
    const token = generation;
    card.replaceChildren(node('h2', 'Household routines'), node('p', 'Checklists you write, with today’s ticks. JARVIS can remind you that a routine is due. It never turns anything on or off.', 'muted'), status, list, form);
    const shown = draws;
    try { if (await read(token)) draw(); }
    catch { if (token === generation && (!applied || shown === draws)) list.replaceChildren(node('p', 'Routines are unavailable. Open this tab again to retry.', 'muted')); }
  }

  // A reminder or a tick elsewhere moves the revision without changing the owner's words. Then the same change is sent once more at the
  // new revision. If the words changed, the owner decides.
  async function change(token, id, before, send, unchanged) {
    try { return await send(before); }
    catch (error) {
      if (token !== generation || ![404, 409].includes(error.status)) throw error;
      if (!await read(token)) throw error;
      const now = known.get(id); if (error.status === 404 || !now || now.revision === before.revision || !unchanged(now)) { draw(); throw error; }
      return await send(now);
    }
  }

  async function tick(id, step, done, box) {
    const token = generation, before = known.get(id); box.disabled = true;
    try {
      const updated = await change(token, id, before, r => api(`/household/routines/${id}/ticks`, { expectedRevision: r.revision, step, done, date: before.today }),
        now => now.today === before.today && JSON.stringify(now.steps) === JSON.stringify(before.steps));
      if (token !== generation) return;
      learn(updated); status.textContent = updated.doneToday ? `${updated.title}: every step is done today.` : '';
    } catch (error) {
      if (token !== generation) return;
      status.textContent = error.status === 409 || error.status === 404 ? 'The routine or the day has changed. Check it and tick again.' : 'The tick wasn’t saved. Try again.';
    }
    draw(); list.querySelector(`[data-routine="${id}"] [data-step="${step}"]`)?.focus();
  }

  async function remove(id) {
    const token = generation, routine = known.get(id); if (!routine || !confirm(`Delete “${routine.title}”? It can't be brought back.`)) return;
    try {
      await change(token, id, routine, r => api(`/household/routines/${id}?expectedRevision=${r.revision}`, undefined, 'DELETE'), now => sameWords(now, routine));
      if (token !== generation) return;
      deleted.add(id); known.delete(id); if (editing?.id === id) blank(); status.textContent = 'Routine deleted.';
    } catch (error) {
      if (token !== generation) return;
      status.textContent = error.status === 409 ? 'The routine has changed. Check it, then delete it again.' : error.status === 404 ? 'That routine was already deleted.' : 'The routine wasn’t deleted. Try again.';
    }
    draw();
  }

  form.addEventListener('submit', async event => {
    event.preventDefault(); const token = generation, routine = typed(), target = editing;
    if (!routine.steps.length || !routine.days.length) { status.textContent = 'Add at least one step and choose at least one day.'; return; }
    const mine = draft, focused = document.activeElement; save.disabled = true; lock(true);
    try {
      let saved;
      if (target) saved = await change(token, target.id, target, r => api(`/household/routines/${target.id}`, { expectedRevision: r.revision, routine }, 'PUT'), now => sameWords(now, target));
      else {
        // The request id is kept until Core answers, so trying again after a lost reply can't add the routine twice.
        const key = JSON.stringify(routine); if (pending?.key !== key) pending = { key, id: crypto.randomUUID() };
        saved = await api('/household/routines', { requestId: pending.id, routine });
      }
      if (token !== generation) return;
      learn(saved); if (draft === mine) blank(); status.textContent = `${saved.title} saved.`; draw();
    } catch (error) {
      if (token !== generation) return;
      if (target && error.status === 409 && known.has(target.id)) {
        if (draft === mine) editing = known.get(target.id);                                           // what is typed stays; saving again is a decision
        status.textContent = 'The routine was changed somewhere else. Your text is still here. Check the routine above, then save again to replace it.';
      } else if (target && error.status === 404) { if (draft === mine) { editing = null; heading.textContent = 'New routine'; } status.textContent = 'That routine was deleted. Your text is still here; save it to make a new one.'; }
      else notice(error.message, true);
    } finally {
      if (token === generation) { save.disabled = false; if (draft === mine) lock(false); if (document.activeElement === document.body) focused?.focus(); }
    }
  });

  blank();
  return { load, clear() { generation++; applied = 0; known.clear(); deleted.clear(); blank(); status.textContent = ''; save.disabled = false; list.replaceChildren(); card.replaceChildren(); } };
}
