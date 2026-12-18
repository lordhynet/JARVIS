// ADR 0089 slice 2: the owner's recipes in the briefing panel, and the place in the one being cooked. Core holds both; nothing is stored in
// the browser. Nothing here can act on a device, and a timer starts only from its button. Text enters the DOM through textContent or value only.
const WORDS = ['title', 'makes', 'ingredients', 'steps', 'voiceAllowed'];                             // what the owner writes
const same = (a, b) => JSON.stringify(a) === JSON.stringify(b);
const span = minutes => minutes === 1 ? '1 minute' : `${minutes} minutes`;

export function initRecipes({ api, node, button, notice, timerSet = () => {} }) {
  const card = node('div', '', 'card'); card.id = 'recipes';
  document.querySelector('[data-panel=briefing]').append(card);
  let generation = 0, editing = null, pending = null, draft = {}, clean = '', loads = 0, applied = 0, draws = 0, opened = null, busy = false, timing = false, timer = null, safety = null;
  const known = new Map(), full = new Map(), deleted = new Set(), reading = new Set(), failed = new Set();   // by id: the newest summary and the newest whole recipe Core has sent
  const status = node('p', '', 'muted'); status.setAttribute('role', 'status'); status.setAttribute('aria-live', 'polite'); status.tabIndex = -1;
  const notes = node('section'), now = node('section'), list = node('div', '', 'list'), form = node('form', '', 'stack'); now.dataset.now = ''; notes.dataset.safety = '';

  function field(label, type = 'text') {
    if (type === 'checkbox') { const input = node('input'), words = node('span', ` ${label}`), wrapper = node('label'); input.type = type; wrapper.append(input, words); return { input, words, wrapper }; }
    const input = node(type === 'textarea' ? 'textarea' : 'input'); if (type !== 'textarea') input.type = type;
    const words = node('span', label), wrapper = node('label'); wrapper.append(words, input); return { input, words, wrapper };
  }
  const heading = node('h3', 'New recipe'), title = field('Recipe name'), makes = field('How much it makes'), ingredients = field('Ingredients, one on each line', 'textarea'),
    voice = field('Allow voice to read this recipe (its words go to the voice provider)', 'checkbox');
  title.input.maxLength = makes.input.maxLength = 80; ingredients.input.rows = 5; for (const f of [title, makes, ingredients]) f.input.required = true;
  let lines = []; const stepBox = node('fieldset'), stepList = node('div', '', 'stack'), add = button('Add a step', () => line().words.input.focus());
  stepBox.append(node('legend', 'Steps'), node('p', 'Press Enter for the next step. Pasting several lines makes several steps.', 'muted'), stepList, add);
  const save = node('button', 'Save recipe', 'primary'); save.type = 'submit';
  const cancel = button('Stop editing', () => { if (leave()) { blank(); status.textContent = ''; } });
  form.append(heading, title.wrapper, makes.wrapper, ingredients.wrapper, stepBox, node('p', 'Changing the steps of a recipe you are cooking ends the cooking.', 'muted'), voice.wrapper, save, cancel);

  // One step: its words and an optional waiting time. A line break starts another step, so a whole method can be pasted at once.
  function line(text = '', wait = '', after = lines.at(-1)) {
    const words = field('', 'textarea'), minutes = field('', 'number'), box = node('div', '', 'stack'), made = { box, words, minutes };
    words.input.rows = 2; words.input.value = text; Object.assign(minutes.input, { min: 1, max: 1440, step: 1, value: wait });
    made.drop = button('', () => { lines = lines.filter(l => l !== made); box.remove(); if (!lines.length) line(); number(); lines[0].words.input.focus(); });
    words.input.addEventListener('input', () => {
      if (!/[\r\n]/.test(words.input.value)) return;
      const ended = /[\r\n]\s*$/.test(words.input.value), parts = words.input.value.split(/[\r\n]+/).map(p => p.trim()).filter(Boolean);
      words.input.value = parts.shift() ?? ''; if (ended && !parts.length && words.input.value) parts.push('');
      let last = made; for (const part of parts) last = line(part, '', last); last.words.input.focus();
    });
    box.append(words.wrapper, minutes.wrapper, made.drop);
    const at = after ? lines.indexOf(after) + 1 : 0; lines.splice(at, 0, made); if (after) after.box.after(box); else stepList.prepend(box);
    number(); return made;
  }
  function number() {
    lines.forEach((l, i) => { l.words.words.textContent = `Step ${i + 1}`; l.minutes.words.textContent = `Step ${i + 1} waiting time in minutes (optional)`; l.drop.textContent = `Remove step ${i + 1}`; });
  }

  // While a save is on its way its draft is locked, so nothing typed can be lost. Opening another draft unlocks the form, and the save
  // then leaves that draft alone.
  function lock(on) { for (const part of [...form.querySelectorAll('input, textarea'), add, ...lines.map(l => l.drop)]) part.disabled = on; }
  function open(recipe) {
    editing = recipe; pending = null; draft = {}; title.input.value = recipe?.title ?? ''; makes.input.value = recipe?.makes ?? ''; ingredients.input.value = recipe?.ingredients.join('\n') ?? ''; voice.input.checked = recipe?.voiceAllowed ?? false;
    lines = []; stepList.replaceChildren(); for (const s of recipe?.steps ?? [{ text: '' }]) line(s.text, s.waitMinutes ?? '');
    heading.textContent = recipe ? `Edit ${recipe.title}` : 'New recipe'; cancel.hidden = !recipe; lock(false); clean = raw();
  }
  const blank = () => open(null);
  const raw = () => JSON.stringify([voice.input.checked, ...[title, makes, ingredients, ...lines.flatMap(l => [l.words, l.minutes])].map(f => f.input.value)]);
  // A recipe is a lot to type, so leaving an unsaved one is asked first. One that is being saved is already on its way.
  const leave = () => title.input.disabled || raw() === clean || confirm('Leave what you typed in the recipe form? It isn’t saved.');
  function edit(recipe) { if (!leave()) return; open(recipe); title.input.focus(); }
  const tidy = text => text.replace(/\t/g, ' ').trim();
  const typed = () => ({ title: title.input.value.trim(), makes: makes.input.value.trim(), ingredients: ingredients.input.value.split('\n').map(tidy).filter(Boolean),
    steps: lines.map(l => ({ text: tidy(l.words.input.value), ...(l.minutes.input.value ? { waitMinutes: Number(l.minutes.input.value) } : {}) })).filter(s => s.text || s.waitMinutes),
    voiceAllowed: voice.input.checked });

  // A reply can arrive after a newer one, so the highest revision wins and a deleted recipe stays gone.
  function learn(summary) { const had = known.get(summary.id); if (!deleted.has(summary.id) && (!had || summary.revision >= had.revision)) known.set(summary.id, summary); }
  function learnWhole(recipe) {
    const had = full.get(recipe.id); if (deleted.has(recipe.id)) return; if (!had || recipe.revision >= had.revision) full.set(recipe.id, recipe);
    learn({ ...recipe, steps: recipe.steps.length });
  }
  function forget(id) { deleted.add(id); known.delete(id); full.delete(id); if (opened === id) opened = null; }
  const whole = id => full.get(id)?.revision === known.get(id)?.revision ? full.get(id) : null;
  const cooked = () => [...known.values()].filter(r => r.cooking).sort((a, b) => b.cooking.startedAt.localeCompare(a.cooking.startedAt))[0];

  // Draws what is known, then reads any recipe whose words are needed and not here yet.
  function show() {
    draw(); const token = generation;
    for (const id of new Set([opened, cooked()?.id])) {
      if (!id || !known.has(id) || whole(id) || reading.has(id) || failed.has(id)) continue;
      reading.add(id);
      api(`/household/recipes/${id}`).then(r => { if (token === generation) learnWhole(r); }, error => { if (token === generation) { if (error.status === 404) forget(id); else failed.add(id); } })
        .then(() => { if (token === generation) { reading.delete(id); show(); } });
    }
  }
  function act(key, text, action, off = false) {                                                      // stays focusable while off, so the keyboard keeps its place
    const b = button(text, () => { if (b.getAttribute('aria-disabled') !== 'true') action(); }); b.dataset.act = key; if (off) b.setAttribute('aria-disabled', 'true'); return b;
  }
  function draw() {
    draws++; const held = card.contains(document.activeElement) ? document.activeElement.dataset.act : null;
    drawNow(); list.replaceChildren();
    if (!known.size) list.append(node('p', 'No recipes yet.', 'muted'));
    for (const r of [...known.values()].sort((a, b) => a.title.localeCompare(b.title) || a.id.localeCompare(b.id))) list.append(row(r));
    if (held) ([...card.querySelectorAll('[data-act]')].find(b => b.dataset.act === held) ?? now.querySelector('h3') ?? status).focus();
  }
  function missing(id, what) {
    const box = node('div'); box.append(node('p', failed.has(id) ? `${what} couldn’t be loaded.` : 'Loading…', 'muted'));
    if (failed.has(id)) box.append(act(`retry:${id}`, 'Try again', () => { failed.delete(id); show(); })); return box;
  }
  function drawNow() {
    now.replaceChildren(); const r = cooked(); if (!r) return;
    const recipe = whole(r.id), { step } = r.cooking, title = node('h3', `Cooking now: ${r.title}`), moves = node('div', '', 'row'); title.tabIndex = -1; title.dataset.act = 'now';
    now.append(title, node('p', `Step ${step} of ${r.steps}`)); if (!recipe) { now.append(missing(r.id, 'This step')); }
    else {
      const { text, waitMinutes } = recipe.steps[step - 1], words = node('p', text); words.dataset.stepText = ''; now.append(words);
      if (waitMinutes) now.append(node('p', `Waiting time: ${span(waitMinutes)}`), act('timer', `Set a timer for ${span(waitMinutes)}`, () => startTimer(r.cooking, waitMinutes), timing));
      if (step > 1) moves.append(act('back', 'Back', () => move(r, step - 1), busy));
      if (step < r.steps) moves.append(act('next', 'Next step', () => move(r, step + 1), busy));
    }
    moves.append(act('finish', 'Finish cooking', () => cook(r, 'finish', {}, () => `Finished cooking ${r.title}.`), busy));
    now.append(moves, node('p', `Your place is kept until ${new Date(r.cooking.endsAt).toLocaleString([], { weekday: 'short', hour: '2-digit', minute: '2-digit' })} unless you move again.`, 'muted'));
  }
  function row(r) {
    const item = node('div', '', 'list-item'), buttons = node('div', '', 'row'); item.dataset.recipe = r.id;
    item.append(node('strong', r.title), node('p', `${r.makes} · ${r.steps === 1 ? '1 step' : `${r.steps} steps`}${r.cooking ? ' · Cooking now' : ''}${r.voiceAllowed ? ' · Voice can read it' : ''}`));
    const shut = act(`open:${r.id}`, opened === r.id ? 'Close' : 'Open', () => { opened = opened === r.id ? null : r.id; failed.delete(r.id); show(); }); shut.setAttribute('aria-expanded', String(opened === r.id)); buttons.append(shut);
    if (!r.cooking) buttons.append(act(`start:${r.id}`, 'Start cooking', () => cook(r, 'start', {}, () => `Cooking ${r.title}. You are at step 1.`), busy));
    if (opened === r.id) {
      const recipe = whole(r.id); if (!recipe) item.append(missing(r.id, 'This recipe'));
      else {
        const things = node('ul'), steps = node('ol'); for (const i of recipe.ingredients) things.append(node('li', i));
        recipe.steps.forEach((s, i) => {
          const li = node('li', s.text + (s.waitMinutes ? ` (waiting time: ${span(s.waitMinutes)})` : '')); steps.append(li); if (!r.cooking) return;
          if (r.cooking.step === i + 1) { li.setAttribute('aria-current', 'step'); li.append(' — you are here'); }
          else { const go = node('div'); go.append(act(`go:${i + 1}`, `Go to step ${i + 1}`, () => move(r, i + 1), busy)); li.append(go); }
        });
        item.append(node('h4', 'Ingredients'), things, node('h4', 'Steps'), steps); buttons.append(act(`edit:${r.id}`, 'Edit', () => edit(recipe)));
      }
      buttons.append(act(`delete:${r.id}`, 'Delete', () => remove(r)));
    }
    item.append(buttons); return item;
  }

  async function read(token) {
    const mine = ++loads, had = [...known.keys()], recipes = await api('/household/recipes'); if (token !== generation) return false;
    if (mine < applied) return true;                                                                  // a newer list is already shown
    applied = mine; const ids = new Set(recipes.map(r => r.id));
    for (const id of had) if (!ids.has(id)) forget(id);                                               // known before, gone now: deleted. One added since isn't in `had`
    recipes.forEach(learn); return true;
  }
  async function load() {
    const token = generation; failed.clear();
    card.replaceChildren(node('h2', 'Recipes'), node('p', 'Recipes you write. JARVIS keeps your place while you cook. It never turns anything on or off, and a timer starts only when you press its button.', 'muted'), status, now, notes, list, form);
    loadNotes(token); const shown = draws;
    try { if (await read(token)) show(); }
    catch { if (token === generation && (!applied || shown === draws)) { now.replaceChildren(); list.replaceChildren(node('p', 'Recipes are unavailable. Open this tab again to retry.', 'muted')); } }
  }

  // The lines are fixed text in Core, so voice and this page can't come to say different things.
  async function loadNotes(token) {
    if (!notes.childElementCount) notes.append(node('h3', 'Food safety'), node('p', 'JARVIS can’t tell whether food is cooked or safe, and it doesn’t detect allergens. Check every label yourself.'), node('div'));
    const box = notes.lastElementChild;
    try { safety ??= await api('/household/recipes/safety'); }
    catch { if (token === generation) box.replaceChildren(node('p', 'The food safety notes couldn’t be loaded. Open this tab again to retry.', 'muted')); return; }
    if (token !== generation) return;
    const items = node('ul');
    for (const s of safety) {
      const li = node('li', `${s.text} `), source = node('a', s.source); source.href = s.url; source.target = '_blank'; source.rel = 'noopener noreferrer';
      const from = node('small', 'Source: ', 'muted'); from.append(source, `, checked ${new Date(`${s.checkedOn}T00:00:00`).toLocaleDateString('en-GB', { day: 'numeric', month: 'long', year: 'numeric' })}`); li.append(from); items.append(li);
    }
    box.replaceChildren(items);
  }

  // Every change names the revision that was on screen, and is never sent again at a newer one: a late press must not move a place that
  // has moved since. A refusal shows where the recipe is now.
  async function cook(r, path, body, done) {
    const token = generation; if (busy) return; busy = true; show();
    try {
      const updated = await api(`/household/recipes/${r.id}/cooking/${path}`, { expectedRevision: r.revision, ...body }); if (token !== generation) return;
      learnWhole(updated); status.textContent = done(updated);
      if ([...known.values()].some(x => x.id !== r.id && x.cooking)) { try { await read(token); } catch { /* the next load corrects it */ } }
    } catch (error) {
      if (token !== generation) return;
      if (![404, 409].includes(error.status)) status.textContent = 'JARVIS didn’t confirm that. Try again.';
      else {
        let fresh = true; try { await read(token); } catch { fresh = false; } if (token !== generation) return;
        const other = [...known.values()].find(x => x.id !== r.id && x.cooking);
        status.textContent = !fresh ? 'The recipe has changed. Open this tab again to see it.' : !known.has(r.id) ? 'That recipe was deleted.'
          : path === 'start' && other ? `“${other.title}” is still open. Finish it first.` : 'The recipe has changed since this page showed it. This is how it is now.';
      }
    } finally { if (token === generation) { busy = false; show(); } }
  }
  const move = (r, step) => cook(r, 'step', { step }, () => `You are at step ${step} of ${r.steps}.`);

  // An ordinary timer, always with the same label: voice can read timers out, and the recipe's words need their own consent.
  async function startTimer(cooking, minutes) {
    const token = generation; if (timing) return; timing = true; draw();
    const key = `${cooking.id}/${cooking.step}/${minutes}`; if (timer?.key !== key) timer = { key, id: crypto.randomUUID() };   // kept until Core answers, so a lost reply can't set two
    try {
      const set = await api('/timers', { requestId: timer.id, seconds: minutes * 60, label: 'Cooking timer' }); if (token !== generation) return;
      timer = null; status.textContent = set.status === 'running' ? `Cooking timer set for ${span(minutes)}.` : 'That cooking timer has already ended.'; timerSet();
    } catch (error) { if (token === generation) status.textContent = error.status === 409 ? 'At most 20 timers can run at once.' : 'JARVIS didn’t confirm the timer. Try again.'; }
    finally { if (token === generation) { timing = false; draw(); } }
  }

  async function remove(r) {
    const token = generation; if (!confirm(`Delete “${r.title}”? It can't be brought back.`)) return;
    try {
      await api(`/household/recipes/${r.id}?expectedRevision=${r.revision}`, undefined, 'DELETE'); if (token !== generation) return;
      forget(r.id); status.textContent = 'Recipe deleted.'; gone(r.id);
    } catch (error) {
      if (token !== generation) return;
      if ([404, 409].includes(error.status)) { try { await read(token); } catch { /* the message below still holds */ } if (token !== generation) return; }
      if (error.status === 404) { forget(r.id); gone(r.id); }
      status.textContent = error.status === 409 && known.has(r.id) ? 'The recipe has changed. Check it, then delete it again.' : [404, 409].includes(error.status) ? 'That recipe was already deleted.' : 'The recipe wasn’t deleted. Try again.';
    }
    show();
  }
  // The recipe being edited was deleted. Anything typed stays, as a new recipe.
  function gone(id) { if (editing?.id !== id) return; if (raw() === clean) blank(); else { editing = null; heading.textContent = 'New recipe'; } }

  // Moving to another step raises the revision without touching the words, so then the edit is sent once more. It isn't when that would
  // end a cooking the owner started after opening the edit.
  async function update(token, target, recipe) {
    const put = r => api(`/household/recipes/${target.id}`, { expectedRevision: r.revision, recipe }, 'PUT');
    try { return await put(target); }
    catch (error) {
      if (token !== generation || error.status !== 409) throw error;
      const latest = await api(`/household/recipes/${target.id}`); if (token !== generation) throw error;
      learnWhole(latest);
      if (latest.revision === target.revision || !WORDS.every(k => same(latest[k], target[k])) || (!same(recipe.steps, latest.steps) && latest.cooking?.id !== target.cooking?.id)) throw error;
      return await put(latest);
    }
  }

  form.addEventListener('submit', async event => {
    event.preventDefault(); const token = generation, recipe = typed(), target = editing;
    if (!recipe.ingredients.length || !recipe.steps.length) { status.textContent = 'Add at least one ingredient and one step.'; return; }
    const mine = draft, focused = document.activeElement; save.disabled = true; lock(true);
    try {
      let saved;
      if (target) saved = await update(token, target, recipe);
      else {
        // The request id is kept until Core answers, so trying again after a lost reply can't add the recipe twice.
        const key = JSON.stringify(recipe); if (pending?.key !== key) pending = { key, id: crypto.randomUUID() };
        saved = await api('/household/recipes', { requestId: pending.id, recipe });
      }
      if (token !== generation) return;
      learnWhole(saved); if (draft === mine) blank(); status.textContent = `${saved.title} saved.`; show();
    } catch (error) {
      if (token !== generation) return;
      if (target && error.status === 409) {
        if (draft === mine && full.has(target.id)) editing = full.get(target.id);                     // what is typed stays; saving again is a decision
        opened = target.id; status.textContent = 'The recipe has changed since you opened it. Your text is still here. Check the recipe above, then save again to replace it.'; show();
      } else if (target && error.status === 404) {
        forget(target.id); if (draft === mine) { editing = null; heading.textContent = 'New recipe'; } status.textContent = 'That recipe was deleted. Your text is still here; save it to make a new one.'; show();
      } else {
        notice(error.message, true);
        if (!target && error.status === 409) {                                                        // it may have been saved and changed since: show the list, and let the next save be a new one
          if (draft === mine) pending = null; try { if (await read(token)) show(); } catch { /* the notice stands */ }
        }
      }
    } finally {
      if (token === generation) { save.disabled = false; if (draft === mine) lock(false); if (document.activeElement === document.body) focused?.focus(); }
    }
  });

  blank();
  return { load, clear() {
    generation++; applied = 0; opened = timer = null; busy = timing = false; known.clear(); full.clear(); deleted.clear(); reading.clear(); failed.clear(); blank();
    status.textContent = ''; save.disabled = false; now.replaceChildren(); list.replaceChildren(); card.replaceChildren();
  } };
}
