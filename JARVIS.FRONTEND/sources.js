// Engineering Lab source registry: the owner's browser controls (ADR 0045). Core decides everything; this panel only shows the
// registry and sends the owner's chosen action with the revision it was looking at. Text enters the DOM through textContent only.
const OPERATIONS = ['Link', 'Excerpt', 'StoreFull', 'DeriveExercise'];

export function initSources({ api, node, button, notice }) {
  const tab = node('button', 'Lab sources'); tab.dataset.tab = 'sources'; document.querySelector('nav').append(tab);
  const panel = document.createElement('section'); panel.dataset.panel = 'sources'; panel.hidden = true; document.getElementById('workspace').append(panel);
  const card = node('div', '', 'card'); panel.append(card);
  card.append(node('h2', 'Lab sources'));
  card.append(node('p', 'Sites JARVIS may use for Engineering Lab material. Every site can only be linked until you approve it, and approval needs a recorded terms check. A page is fetched only when you ask for it below, and only while fetching is switched on for this Core.'));
  const list = node('div', '', 'list'); card.append(list, button('Refresh sources', load));
  let generation = 0, loadedEpoch = null;

  // SRC1: a change carries the data epoch of the list the owner was LOOKING AT (captured in load), never a fresh one, so a
  // click from a tab that predates an erasure is refused by Core instead of landing on re-seeded data. Returns true only when
  // the change was made and this panel is still current, so callers announce success only then.
  async function act(key, body) {
    const token = generation;
    if (loadedEpoch === null) throw Error('Refresh the sources before changing them.');
    await api(`/lab/v1/sources/${encodeURIComponent(key)}/actions`, body, 'POST', false, { 'X-Jarvis-Data-Epoch': String(loadedEpoch) });
    if (token !== generation) return false;
    await load();
    return token === generation;
  }

  // ADR 0047: fetch one page of an approved source. The shell adds owner step-up for this route; Core decides everything,
  // including refusing while fetching is switched off. The request id is kept until an answer arrives, so a retry after a
  // dropped connection returns the first outcome instead of fetching twice; a new address or a completed answer takes a new id.
  function fetchForm(source) {
    const form = document.createElement('form'); form.className = 'stack';
    form.append(node('h4', 'Fetch a page'));
    const wrap = node('label', 'Page address'); const input = document.createElement('input'); input.type = 'url'; input.required = true;
    input.value = source.root; input.maxLength = 2048; input.setAttribute('aria-label', `Page address for ${source.key}`); wrap.append(input); form.append(wrap);
    const submit = node('button', 'Fetch this page'); const result = node('p', ''); form.append(submit, result);
    let pending = null;
    form.addEventListener('submit', async event => {
      event.preventDefault(); submit.disabled = true;
      const token = generation;
      try {
        if (loadedEpoch === null) throw Error('Refresh the sources before fetching.');
        if (!pending || pending.url !== input.value) pending = { requestId: crypto.randomUUID(), url: input.value };
        const outcome = await api(`/lab/v1/sources/${encodeURIComponent(source.key)}/fetch`, pending, 'POST', false, { 'X-Jarvis-Data-Epoch': String(loadedEpoch) });
        pending = null;
        if (token !== generation) return;
        result.textContent = `${outcome.state}${outcome.reason ? `: ${outcome.reason}` : ''}`;
        notice(`${source.name}: fetch ${String(outcome.state).toLowerCase()}.`);
      } catch (error) {
        // FORM1: a conflict (409) means Core will never answer this request id (interrupted, or used for another page), so the
        // next click takes a new one. A dropped connection or a 503 keeps the id, so the retry replays instead of fetching twice.
        if (error.status === 409) pending = null;
        if (token === generation) { result.textContent = error.message; notice(error.message, true); }
      } finally { submit.disabled = false; }
    });
    return form;
  }

  function termsForm(source) {
    const form = document.createElement('form'); form.className = 'stack';
    form.append(node('h4', source.terms ? 'Record a new terms check' : 'Record a terms check'));
    const field = (label, value = '', type = 'text') => {
      const wrap = node('label', label); const input = document.createElement('input'); input.type = type; input.value = value;
      input.required = true; input.setAttribute('aria-label', `${label} for ${source.key}`); wrap.append(input); form.append(wrap); return input;
    };
    const url = field('Terms address', source.terms?.termsUrl || source.root, 'url');
    const checked = field('Checked on', new Date().toISOString().slice(0, 10), 'date');
    const reviewer = field('Reviewer', 'owner');
    const licence = field('Licence', source.terms?.licence || '');
    const evidence = field('Evidence (the notice you read)', '');
    const allowed = OPERATIONS.map(op => {
      const wrap = node('label', op); const box = document.createElement('input'); box.type = 'checkbox';
      box.checked = op === 'Link' || (source.terms?.allowed || '').split(', ').includes(op); box.disabled = op === 'Link';
      box.setAttribute('aria-label', `${op} allowed for ${source.key}`); wrap.prepend(box); form.append(wrap); return [op, box];
    });
    const privateWrap = node('label', 'Derived material stays private'); const privateBox = document.createElement('input'); privateBox.type = 'checkbox';
    privateBox.checked = source.terms?.privateUseOnly ?? true; privateWrap.prepend(privateBox); form.append(privateWrap);
    const submit = node('button', 'Save terms check'); form.append(submit);
    form.addEventListener('submit', async event => {
      event.preventDefault(); submit.disabled = true;
      try {
        const recorded = await act(source.key, { action: 'RecordTerms', baseRevision: source.revision, terms: {
          termsUrl: url.value, checkedOn: checked.value, reviewer: reviewer.value, licence: licence.value, evidence: evidence.value,
          allowed: allowed.filter(([, box]) => box.checked).map(([op]) => op).join(', '), privateUseOnly: privateBox.checked } });
        if (recorded) notice('Terms check recorded.');
      } catch (error) { notice(error.message, true); } finally { submit.disabled = false; }
    });
    return form;
  }

  function render(sources) {
    list.replaceChildren();
    for (const source of sources) {
      const row = node('div', '', 'list-item'); row.dataset.source = source.key;
      row.append(node('strong', `${source.name} · ${source.state}`), node('p', source.root));
      row.append(node('p', source.terms
        ? `Terms: ${source.terms.licence}, checked ${source.terms.checkedOn} by ${source.terms.reviewer}${source.terms.privateUseOnly ? ' · private use only' : ''}`
        : 'No terms check recorded: link only.'));
      row.append(node('p', `Allowed now: ${source.permitted || 'nothing'}${source.mayFetch ? ' · may be fetched' : ''}${source.neverFetch ? ' · never fetched' : ''}`));
      const actions = node('div', '', 'actions');
      const action = (label, name) => actions.append(button(label, async () => { if (await act(source.key, { action: name, baseRevision: source.revision })) notice(`${source.name}: ${label.toLowerCase()} done.`); }));
      if ((source.state === 'Proposed' || source.state === 'Paused') && source.terms && !source.neverFetch) action('Approve', 'Approve');
      if (source.state === 'Proposed' || source.state === 'Approved') action('Pause', 'Pause');
      if (source.state !== 'Excluded') action('Exclude', 'Exclude');
      if (source.state !== 'Proposed') action('Restore to proposed', 'RestoreToProposed');
      if (!source.neverFetch && source.state !== 'Excluded') action('Make link-only for good', 'SetNeverFetch');
      row.append(actions);
      // Only a source that may store pages gets the form: Core refuses a fetch for one cleared only to derive exercises.
      if (source.state === 'Approved' && /(StoreFull|Excerpt)/.test(source.permitted || '')) row.append(fetchForm(source));
      if (source.state !== 'Excluded') row.append(termsForm(source));
      list.append(row);
    }
  }

  async function load() {
    const token = generation;
    // The epoch is read with the list, and is the one every later change from this view carries.
    const [status, sources] = await Promise.all([api('/privacy/status'), api('/lab/v1/sources')]);
    if (token !== generation) return;
    loadedEpoch = status.epoch; render(sources);
  }

  return { load, clear() { generation++; loadedEpoch = null; list.replaceChildren(); } };
}
