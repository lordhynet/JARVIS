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

  // ADR 0046: the PIN that will let the owner approve sources from the phone. It is set and managed here only; the shell adds
  // owner step-up for every change, and each change carries the epoch this panel loaded. The PIN is sent once to set it and is
  // never read back: Core returns only whether one is set, whether it is on, and the wrong-guess count.
  const pinCard = node('div', '', 'card'); pinCard.dataset.pin = ''; panel.append(pinCard);
  pinCard.append(node('h2', 'Phone approvals PIN'));
  pinCard.append(node('p', 'A separate PIN for approving Lab sources from your phone, so the owner key never goes on the phone. Phone approvals are not built yet; setting a PIN now changes nothing on the phone.'));
  const pinState = node('p', ''); pinState.dataset.pinState = ''; const pinActions = node('div', '', 'actions');
  const pinForm = document.createElement('form'); pinForm.className = 'stack';
  const pinWrap = node('label', 'New PIN (6 to 12 digits)'); const pinInput = document.createElement('input');
  pinInput.type = 'password'; pinInput.inputMode = 'numeric'; pinInput.autocomplete = 'new-password'; pinInput.required = true;
  pinInput.minLength = 6; pinInput.maxLength = 12; pinInput.pattern = '[0-9]{6,12}'; pinInput.setAttribute('aria-label', 'New Lab sources PIN');
  pinWrap.append(pinInput); const pinSubmit = node('button', 'Set PIN'); pinForm.append(pinWrap, pinSubmit);
  pinCard.append(pinState, pinActions, pinForm);

  async function changePin(path, body, method, done) {
    const token = generation;
    try {
      if (loadedEpoch === null) throw Error('Refresh the sources before changing the PIN.');
      const status = await api(`/lab/v1/source-pin${path}`, body, method, false, { 'X-Jarvis-Data-Epoch': String(loadedEpoch) });
      if (token !== generation) return;
      renderPin(status); notice(done);
    } catch (error) { if (token === generation) notice(error.message, true); }
  }
  pinForm.addEventListener('submit', async event => {
    event.preventDefault(); pinSubmit.disabled = true;
    const value = pinInput.value; pinInput.value = '';                          // the PIN leaves the page as soon as it is sent
    try { await changePin('', { pin: value }, 'POST', 'Lab sources PIN set.'); } finally { pinSubmit.disabled = false; }
  });

  function renderPin(status) {
    const locked = status.gate === 'Locked' && status.lockedUntil ? ` Locked until ${new Date(status.lockedUntil).toLocaleTimeString()}.` : '';
    pinState.textContent = !status.set ? 'No PIN is set.'
      : `A PIN is set. Phone approvals are ${status.enabled ? 'on' : 'off'}. Wrong guesses: ${status.failures}.${locked}`;
    // Setting a new PIN always turns phone approvals on, so the button says so when they are off.
    pinSubmit.textContent = !status.set ? 'Set PIN' : status.enabled ? 'Replace PIN' : 'Replace PIN and turn phone approvals on';
    pinActions.replaceChildren();
    if (!status.set) return;
    if (status.enabled) pinActions.append(button('Turn phone approvals off', () => changePin('/disable', {}, 'POST', 'Phone approvals turned off.')));
    else pinActions.append(button('Turn phone approvals on', () => changePin('/reenable', {}, 'POST', 'Phone approvals turned on.')));
    pinActions.append(button('Remove PIN', () => changePin('', undefined, 'DELETE', 'Lab sources PIN removed.')));
  }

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
      const token = generation;   // a failure is reported only while this view is still current
      try {
        const recorded = await act(source.key, { action: 'RecordTerms', baseRevision: source.revision, terms: {
          termsUrl: url.value, checkedOn: checked.value, reviewer: reviewer.value, licence: licence.value, evidence: evidence.value,
          allowed: allowed.filter(([, box]) => box.checked).map(([op]) => op).join(', '), privateUseOnly: privateBox.checked } });
        if (recorded) notice('Terms check recorded.');
      } catch (error) { if (token === generation) notice(error.message, true); } finally { submit.disabled = false; }
    });
    return form;
  }

  // ADR 0047: what has been fetched and stored for a source. Core returns where, when, under which terms and the status of each
  // page, never the page text. Read-only, so it needs no step-up and no epoch.
  async function showVersions(source, box) {
    const token = generation;
    try {
      const view = await api(`/lab/v1/sources/${encodeURIComponent(source.key)}/versions`);
      if (token !== generation) return;
      box.replaceChildren(node('h4', `Stored pages (${view.total})`));
      if (!view.newest.length) box.append(node('p', 'Nothing has been fetched for this site yet.'));
      for (const page of view.newest) {
        const kept = page.status === 'Stored' ? ` · ${page.storedMode === 'Excerpt' ? 'excerpt' : 'full text'}, ${page.textBytes} bytes` : '';
        const reason = page.quarantineReason ? ` · ${page.quarantineReason}` : '';
        box.append(node('p', `${new Date(page.retrievedAt).toLocaleString()} · ${page.title || 'Untitled'} · ${page.status}${kept}${reason} · ${page.licence}`), node('p', page.url));
        // ADR 0048: a stored page of a source cleared to derive exercises can be turned into a lesson.
        if (page.status === 'Stored' && source.state === 'Approved' && /DeriveExercise/.test(source.permitted || '')) box.append(lessonButton(source, page));
      }
      if (view.total > view.newest.length) box.append(node('p', `Showing the newest ${view.newest.length} of ${view.total}.`));
    } catch (error) { if (token === generation) notice(error.message, true); }
  }

  // ADR 0048: ask for one cited lesson and one original question from a stored page. It spends money, so Core asks for the owner
  // step-up with its own scope; Core refuses (503) unless the operator switched lessons on. A fresh request id per click, kept across a
  // dropped connection so a retry replays instead of paying twice; a conflict (409) means Core will never answer that id.
  const pendingLessons = new Map();
  // ADR 0049: a publish request id is kept per lesson until Core answers (or refuses with 409), so a retry after a dropped
  // connection returns the same card instead of asking twice.
  const pendingPublish = new Map();
  const TOPICS = ['LeetCode', 'SystemDesign', 'French', 'InterviewStory', 'Communication', 'CSharpDotNet', 'DistributedSystems', 'Databases',
    'ApiSecurity', 'ProductionDevOps', 'PaymentsFintech'];
  const REMOVED = { 'owner-retired': 'you took it out', 'source-paused': 'its source was paused', 'source-not-approved': 'its source is no longer approved',
    'permission-removed': 'its source may no longer be used for lessons', 'terms-changed': 'its source\'s terms changed' };
  function lessonButton(source, page) {
    return button(`Ask for a lesson from version ${page.sequence}`, async () => {
      const token = generation; const key = `${source.key}/${page.sequence}`;
      try {
        if (loadedEpoch === null) throw Error('Refresh the sources before asking for a lesson.');
        if (!pendingLessons.has(key)) pendingLessons.set(key, { requestId: crypto.randomUUID() });
        const request = pendingLessons.get(key);
        const outcome = await api(`/lab/v1/sources/${encodeURIComponent(source.key)}/versions/${page.sequence}/lesson`, request, 'POST', false,
          { 'X-Jarvis-Data-Epoch': String(loadedEpoch) });
        // LROUTE-L1: only this request's own entry is removed, never a newer one taken after a reconnect.
        if (pendingLessons.get(key) === request) pendingLessons.delete(key);
        if (token !== generation) return;
        const why = outcome.state === 'Rejected' ? ` (failed the ${outcome.rejectedCheck} check; nothing was kept)` : outcome.reason ? `: ${outcome.reason}` : '';
        notice(`${source.name}: lesson ${String(outcome.state).toLowerCase()}${why}.`, outcome.state !== 'Stored');
        const box = document.querySelector(`[data-lessons="${CSS.escape(source.key)}"]`); if (box) await showLessons(source, box);
      } catch (error) {
        if (error.status === 409 && token === generation) pendingLessons.delete(key);
        if (token === generation) notice(error.message, true);
      }
    });
  }

  // ADR 0048 §8: a source's lessons. Each shows where it came from, its licence and that it is AI-written and unverified; quotes are
  // shown as quotes. The owner accepts or rejects a draft. Withdrawn lessons have no text left. Read-only listing needs no step-up.
  async function showLessons(source, box) {
    const token = generation;
    try {
      const view = await api(`/lab/v1/sources/${encodeURIComponent(source.key)}/lessons`);
      if (token !== generation) return;
      box.replaceChildren(node('h4', `Lessons (${view.items.length})`));
      if (!view.enabled) box.append(node('p', 'Asking for lessons is switched off on this Core.'));
      if (!view.items.length) box.append(node('p', 'No lessons yet.'));
      for (const item of view.items) box.append(lessonCard(source, item));
    } catch (error) { if (token === generation) notice(error.message, true); }
  }

  // ADR 0054: the owner's notes on a source. Core decides what is shown: the owner's text always; an excerpt or a link only under the
  // source's current permission, otherwise a fixed reason. Video notes always say the transcript is unavailable. Writes carry the epoch.
  const pendingNotes = new Map();
  async function showNotes(source, box, after = null) {
    const token = generation;
    try {
      const page = await api(`/lab/v1/sources/${encodeURIComponent(source.key)}/notes${after ? `?after=${encodeURIComponent(after)}` : ''}`);
      if (token !== generation) return;
      if (!after) box.replaceChildren(node('h4', 'Notes'), noteForm(source, box));
      box.querySelector('[data-more-notes]')?.remove();
      if (!after && !page.notes.length) box.append(node('p', 'No notes yet.'));
      for (const note of page.notes) box.append(noteCard(source, box, note));
      if (page.next) { const more = button('More notes', () => showNotes(source, box, page.next)); more.dataset.moreNotes = 'true'; box.append(more); }
    } catch (error) { if (token === generation) notice(error.message, true); }
  }

  function noteCard(source, box, note) {
    const card = node('div', '', 'list-item'); card.dataset.note = note.id;
    card.append(node('p', note.text));
    if (note.videoNotice) card.append(node('p', `${note.videoNotice} At ${note.timestampSeconds} s.`));
    else card.append(node('p', `Version ${note.versionSequence}, characters ${note.start}–${note.start + note.length}`));
    if (note.excerpt) {
      const quote = node('blockquote', note.truncated ? `${note.excerpt}…` : note.excerpt); quote.dataset.excerpt = 'true'; card.append(quote);
      card.append(node('p', `${note.licence}${note.privateUseOnly ? ' · private use only' : ''}`));
    }
    if (note.link) card.append(link('Open the source', note.link));
    for (const withheld of note.withheld) { const why = node('p', withheld.message); why.dataset.withheld = withheld.reason; card.append(why); }
    if (note.questionForLater) card.append(node('p', 'Question for later'));
    const actions = node('div', '', 'actions');
    // Edit in place: the owner's text and the question-for-later flag, against the revision shown (a stale one is refused).
    const editor = document.createElement('textarea'); editor.setAttribute('aria-label', 'Edit note'); editor.maxLength = 2000; editor.hidden = true;
    const save = button('Save note', async () => {
      const token = generation;
      try {
        await api(`/lab/v1/notes/${note.id}`, { expectedRevision: note.revision, text: editor.value, questionForLater: note.questionForLater }, 'PUT', false,
          { 'X-Jarvis-Data-Epoch': String(loadedEpoch) });
        if (token === generation) await showNotes(source, box);
      } catch (error) { if (token === generation) notice(error.message, true); }
    });
    save.hidden = true;
    card.append(editor, save);
    actions.append(button('Edit', () => { editor.value = note.text; editor.hidden = false; save.hidden = false; }), button('Delete', async () => {
      const token = generation;
      try {
        await api(`/lab/v1/notes/${note.id}/delete`, {}, 'POST', false, { 'X-Jarvis-Data-Epoch': String(loadedEpoch) });
        if (token === generation) await showNotes(source, box);
      } catch (error) { if (token === generation) notice(error.message, true); }
    }));
    card.append(actions);
    return card;
  }

  // Add a note: to a stored page (version, start and length of the place) or to a video under the source (URL and time). A request id
  // is kept per form until Core answers, so a retry after a dropped connection replays instead of adding twice.
  function noteForm(source, box) {
    const form = node('form', '', 'stack'); form.dataset.noteForm = source.key;
    const field = (label, type = 'text') => { const input = document.createElement('input'); input.type = type; input.setAttribute('aria-label', label); return input; };
    const text = document.createElement('textarea'); text.setAttribute('aria-label', 'Note'); text.maxLength = 2000;
    const version = field('Version', 'number'), start = field('Start', 'number'), length = field('Length', 'number');
    const video = field('Video address', 'url'), time = field('Time in seconds', 'number');
    const later = field('Question for later', 'checkbox');
    form.append(node('p', 'Add a note to a stored page place, or to a video and a time.'), text, version, start, length, video, time, later,
      button('Add note', async event => {
        event?.preventDefault?.();
        const token = generation;
        let key = null;
        try {
          if (loadedEpoch === null) throw Error('Refresh the sources before adding a note.');
          const body = video.value
            ? { text: text.value, videoUrl: video.value, timestampSeconds: Number(time.value), questionForLater: later.checked }
            : { text: text.value, versionSequence: Number(version.value), start: Number(start.value), length: Number(length.value), questionForLater: later.checked };
          key = `${source.key}:${JSON.stringify(body)}`;
          if (!pendingNotes.has(key)) pendingNotes.set(key, crypto.randomUUID());
          await api(`/lab/v1/sources/${encodeURIComponent(source.key)}/notes`, { requestId: pendingNotes.get(key), ...body }, 'POST', false,
            { 'X-Jarvis-Data-Epoch': String(loadedEpoch) });
          pendingNotes.delete(key);
          if (token === generation) { form.reset(); await showNotes(source, box); }
        } catch (error) {
          // A definitive refusal ends only this note's request; other forms' unanswered requests keep their ids for a safe retry (E216-1).
          if ((error.status === 409 || error.status === 400) && key !== null) pendingNotes.delete(key);
          if (token === generation) notice(error.message, true);
        }
      }));
    return form;
  }

  function lessonCard(source, item) {
    const card = node('div', '', 'list-item'); card.dataset.lesson = item.id;
    const answer = item.content ? JSON.parse(item.content) : null;
    const lesson = answer?.Lesson ?? answer?.lesson; const question = answer?.Question ?? answer?.question;
    card.append(node('strong', lesson ? (lesson.Title ?? lesson.title) : 'Withdrawn lesson'));
    card.append(node('p', 'AI-written from this page; not verified.'));
    card.append(node('p', `${item.attribution}${item.privateUseOnly ? ' · private use only' : ''} · version ${item.versionSequence} · ${item.status}`));
    // LROUTE-L2 (ADR 0048 §8): the page and the licence as links. Only http(s) addresses become links.
    const links = node('p', ''); const page = /https?:\/\/[^\s()]+/.exec(item.attribution ?? '')?.[0]; const licence = licenceLink(item.licence);
    if (page) links.append(link('Open the page', page));
    if (licence) { if (page) links.append(' · '); links.append(link(`Licence: ${item.licence}`, licence)); }
    if (links.childNodes.length) card.append(links);
    if (lesson) {
      const points = document.createElement('ul');
      for (const point of lesson.KeyPoints ?? lesson.keyPoints ?? []) {
        const li = document.createElement('li'); li.append(node('p', point.Point ?? point.point));
        const quote = document.createElement('blockquote'); quote.textContent = point.Quote ?? point.quote; li.append(quote); points.append(li);
      }
      card.append(points);
    }
    if (question) {
      card.append(node('h5', 'Practice question'), node('p', question.Prompt ?? question.prompt), node('p', `Outline: ${question.ReferenceOutline ?? question.referenceOutline}`));
      for (const follow of question.FollowUps ?? question.followUps ?? []) card.append(node('p', `Follow-up: ${follow}`));
    }
    // ADR 0049 §7: where the lesson stands in practice.
    if (item.status === 'Published') card.append(node('p', `In practice under ${item.publishedDomain}. Checked by Core's rules; accepted by you.`));
    if (item.status === 'Retired' || item.status === 'Quarantined')
      card.append(node('p', `Taken out of practice: ${REMOVED[item.removedReason] ?? 'it can no longer be used'}. It can't be put back.`));
    const lessonActions = node('div', '', 'actions');
    // LPBR-L2: forget is given the exact request that was sent, so an answer can only clear its own entry, never a newer one.
    const send = (label, path, body, done, forget) => lessonActions.append(button(label, async () => {
      const token = generation; let request;
      try {
        if (loadedEpoch === null) throw Error('Refresh the sources first.');
        request = body();
        await api(`/lab/v1/lessons/${item.id}/${path}`, request, 'POST', false, { 'X-Jarvis-Data-Epoch': String(loadedEpoch) });
        forget?.(request);
        if (token !== generation) return;
        notice(done);
        await showLessons(source, card.parentElement);
      } catch (error) { if (error.status === 409 && token === generation) forget?.(request); if (token === generation) notice(error.message, true); }
    }));
    if (item.status === 'Accepted') {
      if (!source.practiceDomain) card.append(node('p', 'Set this source\'s practice topic before adding its lessons to practice.'));
      // LPBR-L2: a kept request is reused only for the same revision; a lesson that changed since gets a new request.
      send('Add to practice', 'publish', () => {
        if (pendingPublish.get(item.id)?.expectedRevision !== item.revision) pendingPublish.set(item.id, { requestId: crypto.randomUUID(), expectedRevision: item.revision });
        return pendingPublish.get(item.id);
      }, 'Added to practice.', request => { if (pendingPublish.get(item.id) === request) pendingPublish.delete(item.id); });
    }
    if (item.status === 'Published') send('Take out of practice', 'retire', () => ({ expectedRevision: item.revision }), 'Taken out of practice.');
    if (lessonActions.childNodes.length) card.append(lessonActions);
    if (item.status === 'Draft' || item.status === 'Accepted' || item.status === 'Rejected') {
      const actions = node('div', '', 'actions');
      const review = (label, accept) => actions.append(button(label, async () => {
        const token = generation;
        try {
          if (loadedEpoch === null) throw Error('Refresh the sources first.');
          await api(`/lab/v1/lessons/${item.id}/review`, { expectedRevision: item.revision, accept }, 'POST', false, { 'X-Jarvis-Data-Epoch': String(loadedEpoch) });
          if (token !== generation) return;
          notice(`Lesson ${accept ? 'accepted' : 'rejected'}.`);
          await showLessons(source, card.parentElement);
        } catch (error) { if (token === generation) notice(error.message, true); }
      }));
      if (item.status !== 'Accepted') review('Accept', true);
      if (item.status !== 'Rejected') review('Reject', false);
      card.append(actions);
    }
    return card;
  }

  function link(text, href) {
    const a = document.createElement('a'); a.textContent = text; a.href = href; a.target = '_blank'; a.rel = 'noopener noreferrer'; return a;
  }

  // The deed of a Creative Commons licence named like "CC BY-NC-ND 4.0"; null for any other licence text.
  function licenceLink(licence) {
    const m = /^CC (BY(?:-(?:NC|SA|ND))*) (\d\.\d)$/.exec(String(licence ?? '').trim());
    return m ? `https://creativecommons.org/licenses/${m[1].toLowerCase()}/${m[2]}/` : null;
  }

  // Supplement §3: what has been fetched per source, from Core's counts. Shown only for a source with something to count.
  function fetchedLine(tally) {
    // The newest version of any status (stored, quarantined or removed) is a fetch, not necessarily something still stored.
    const last = tally.lastRetrievedAt ? ` · last fetched ${new Date(tally.lastRetrievedAt).toLocaleString()}`
      : tally.lastRequestAt ? ` · last requested ${new Date(tally.lastRequestAt).toLocaleString()}` : '';
    const trouble = [[tally.refused, 'refused'], [tally.discarded, 'discarded'], [tally.unfinished, 'unfinished']].filter(([count]) => count > 0).map(([count, word]) => `${count} ${word}`).join(', ');
    return `Fetched: ${tally.stored} stored, ${tally.quarantined} quarantined, ${tally.purged} removed · ${tally.requests} requests${trouble ? ` (${trouble})` : ''}${last}`;
  }

  function render(sources, summary = { fetchingEnabled: false, sources: [] }) {
    list.replaceChildren();
    const fetching = node('p', summary.fetchingEnabled ? 'Fetching is switched on for this Core.' : 'Fetching is switched off on this Core. Sites can be approved, but no page is requested.');
    fetching.dataset.fetching = String(summary.fetchingEnabled); list.append(fetching);
    const tallies = new Map(summary.sources.map(tally => [tally.sourceKey, tally]));
    for (const source of sources) {
      const row = node('div', '', 'list-item'); row.dataset.source = source.key;
      row.append(node('strong', `${source.name} · ${source.state}`), node('p', source.root));
      row.append(node('p', source.terms
        ? `Terms: ${source.terms.licence}, checked ${source.terms.checkedOn} by ${source.terms.reviewer}${source.terms.privateUseOnly ? ' · private use only' : ''}`
        : 'No terms check recorded: link only.'));
      row.append(node('p', `Allowed now: ${source.permitted || 'nothing'}${source.mayFetch ? ' · may be fetched' : ''}${source.neverFetch ? ' · never fetched' : ''}`));
      const topic = node('p', `Practice topic: ${source.practiceDomain ?? 'not set'}`); topic.dataset.topic = source.key; row.append(topic);
      if (tallies.has(source.key)) { const fetched = node('p', fetchedLine(tallies.get(source.key))); fetched.dataset.fetched = source.key; row.append(fetched); }
      const actions = node('div', '', 'actions');
      const action = (label, name) => actions.append(button(label, async () => { if (await act(source.key, { action: name, baseRevision: source.revision })) notice(`${source.name}: ${label.toLowerCase()} done.`); }));
      if ((source.state === 'Proposed' || source.state === 'Paused') && source.terms && !source.neverFetch) action('Approve', 'Approve');
      if (source.state === 'Proposed' || source.state === 'Approved') action('Pause', 'Pause');
      if (source.state !== 'Excluded') action('Exclude', 'Exclude');
      if (source.state !== 'Proposed') action('Restore to proposed', 'RestoreToProposed');
      if (!source.neverFetch && source.state !== 'Excluded') action('Make link-only for good', 'SetNeverFetch');
      const stored = node('div', '', 'stack'); stored.dataset.versions = source.key;
      actions.append(button('Stored pages', () => showVersions(source, stored)));
      const lessons = node('div', '', 'stack'); lessons.dataset.lessons = source.key;
      actions.append(button('Lessons', () => showLessons(source, lessons)));
      const notes = node('div', '', 'stack'); notes.dataset.notes = source.key;
      actions.append(button('Notes', () => showNotes(source, notes)));
      row.append(actions, stored, lessons, notes);
      // Only a source that may store pages gets the form: Core refuses a fetch for one cleared only to derive exercises.
      if (source.state === 'Approved' && /(StoreFull|Excerpt)/.test(source.permitted || '')) row.append(fetchForm(source));
      if (source.state !== 'Excluded') row.append(topicForm(source), requestedForm(source), termsForm(source));
      list.append(row);
    }
    list.append(addForm());
  }

  // ADR 0045: what the owner asks a source to be used for. It never grants anything by itself: Core allows an operation only
  // when it is both asked for here and permitted by the recorded terms check.
  function operationBoxes(form, chosen, labelFor) {
    return OPERATIONS.map(op => {
      const wrap = node('label', op); const box = document.createElement('input'); box.type = 'checkbox';
      box.checked = op === 'Link' || chosen.includes(op); box.disabled = op === 'Link';
      box.setAttribute('aria-label', labelFor(op)); wrap.prepend(box); form.append(wrap); return [op, box];
    });
  }
  const chosenOperations = boxes => boxes.filter(([, box]) => box.checked).map(([op]) => op).join(', ');

  // ADR 0049 owner answer 2: the practice topic, set once per source. Lessons put into practice from this source go under it.
  function topicForm(source) {
    const form = document.createElement('form'); form.className = 'row wrap';
    const select = document.createElement('select'); select.setAttribute('aria-label', `Practice topic for ${source.name}`);
    for (const name of TOPICS) { const option = document.createElement('option'); option.value = name; option.textContent = name; select.append(option); }
    select.value = source.practiceDomain ?? 'SystemDesign';
    const save = document.createElement('button'); save.type = 'submit'; save.textContent = 'Set practice topic';
    form.append(select, save);
    // LPBR-L3: as the other source forms, one request at a time, and an answer after a reconnect says nothing.
    form.addEventListener('submit', async event => {
      event.preventDefault();
      const token = generation; save.disabled = true;
      try {
        if (await act(source.key, { action: 'SetPracticeTopic', baseRevision: source.revision, practiceDomain: select.value })) notice(`${source.name}: practice topic set.`);
      } catch (error) { if (token === generation) notice(error.message, true); }
      finally { save.disabled = false; }
    });
    return form;
  }

  function requestedForm(source) {
    const form = document.createElement('form'); form.className = 'stack';
    form.append(node('h4', 'Asked for'), node('p', `Now: ${source.requested || 'Link'}`));
    const boxes = operationBoxes(form, (source.requested || '').split(', '), op => `${op} asked for ${source.key}`);
    const submit = node('button', 'Save what is asked for'); form.append(submit);
    form.addEventListener('submit', async event => {
      event.preventDefault(); submit.disabled = true;
      const token = generation;   // a failure is reported only while this view is still current
      try {
        if (await act(source.key, { action: 'SetRequested', baseRevision: source.revision, requested: chosenOperations(boxes) })) notice(`${source.name}: asked-for uses saved.`);
      } catch (error) { if (token === generation) notice(error.message, true); } finally { submit.disabled = false; }
    });
    return form;
  }

  // ADR 0045: adding a site. It always starts as proposed and link-only; approval still needs a recorded terms check.
  function addForm() {
    const form = document.createElement('form'); form.className = 'stack'; form.dataset.addSource = '';
    form.append(node('h3', 'Add a site'), node('p', 'A new site starts as proposed and can only be linked until you record a terms check and approve it.'));
    const field = (label, type, attributes = {}) => {
      const wrap = node('label', label); const input = document.createElement('input'); input.type = type; input.required = true;
      Object.assign(input, attributes); input.setAttribute('aria-label', label); wrap.append(input); form.append(wrap); return input;
    };
    const key = field('New site key (lower-case letters, digits and hyphens)', 'text', { pattern: '[a-z0-9-]{1,64}', maxLength: 64 });
    const name = field('New site name', 'text', { maxLength: 200 });
    const root = field('New site address', 'url', { maxLength: 2048 });
    const boxes = operationBoxes(form, [], op => `${op} asked for the new site`);
    const submit = node('button', 'Add site'); form.append(submit);
    form.addEventListener('submit', async event => {
      event.preventDefault(); submit.disabled = true;
      const token = generation;
      try {
        if (loadedEpoch === null) throw Error('Refresh the sources before adding one.');
        await api('/lab/v1/sources', { key: key.value, name: name.value, root: root.value, requested: chosenOperations(boxes) }, 'POST', false, { 'X-Jarvis-Data-Epoch': String(loadedEpoch) });
        if (token !== generation) return;
        const added = name.value;
        await load();
        if (token === generation) notice(`${added}: added as proposed.`);
      } catch (error) { if (token === generation) notice(error.message, true); } finally { submit.disabled = false; }
    });
    return form;
  }

  async function load() {
    const token = generation;
    // The epoch is read with the list, and is the one every later change from this view carries.
    const [status, sources, pin, summary] = await Promise.all([api('/privacy/status'), api('/lab/v1/sources'), api('/lab/v1/source-pin'), api('/lab/v1/sources/summary')]);
    if (token !== generation) return;
    loadedEpoch = status.epoch; render(sources, summary); renderPin(pin);
  }

  return { load, clear() { generation++; loadedEpoch = null; pendingLessons.clear(); pendingPublish.clear(); list.replaceChildren(); pinInput.value = ''; pinState.textContent = ''; pinSubmit.textContent = 'Set PIN'; pinActions.replaceChildren(); } };
}
