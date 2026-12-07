// ADR 0072 slice 3: the owner's timers in the briefing panel. Start, list and cancel through Core; nothing is stored in the browser.
// A timer only notifies (its push is content-free); it never controls a device. Text enters the DOM through textContent only.
export function initTimers({ api, node, button }) {
  const card = node('div', '', 'card'); card.id = 'timers';
  document.querySelector('[data-panel=briefing]').append(card);
  let generation = 0;
  const status = node('p', '', 'muted'); status.setAttribute('role', 'status'); status.setAttribute('aria-live', 'polite');
  const minutes = node('input'); minutes.value = '10'; minutes.setAttribute('aria-label', 'Timer minutes');
  const label = node('input'); label.placeholder = 'Label (optional)'; label.setAttribute('aria-label', 'Timer label'); label.maxLength = 80;
  const list = node('ul', '', 'list');
  const refusal = error => error?.status === 409 ? 'At most 20 timers can run at once.' : 'The timer wasn’t accepted.';
  function draw(timers, token) {
    if (token !== generation) return;
    list.replaceChildren();
    if (!timers.length) { list.append(node('li', 'No timers running.', 'list-item muted')); return; }
    for (const t of timers) {
      const item = node('li', `${t.label} · ends ${new Date(t.dueAt).toLocaleTimeString()}`, 'list-item');
      item.append(button('Cancel', async () => {
        try {
          // TB-M2: report what Core says happened; a timer that already finished or expired was not cancelled.
          const result = await api(`/timers/${t.id}/cancel`, {});
          if (token !== generation) return;
          status.textContent = result?.status === 'done' ? 'That timer had already finished.' : result?.status === 'expired' ? 'That timer had expired.' : 'Timer cancelled.';
          await load();
        }
        catch { if (token === generation) status.textContent = 'The timer couldn’t be cancelled.'; }
      }));
      list.append(item);
    }
  }
  async function load() {
    const token = ++generation;
    card.replaceChildren(node('h2', 'Timers'),
      node('p', 'A timer sends a notification when it ends, even in quiet hours. It never turns anything on or off.', 'muted'),
      minutes, label, button('Start timer', () => start(token)), status, list);
    try { draw(await api('/timers'), token); }
    catch { if (token === generation) list.replaceChildren(node('li', 'Timers are unavailable. Reload to retry.', 'list-item muted')); }
  }
  async function start(token) {
    const value = Number(String(minutes.value).trim());
    if (!Number.isFinite(value) || value <= 0 || value > 1440) { status.textContent = 'Enter minutes from 0.2 to 1,440 (24 hours).'; return; }
    const seconds = Math.round(value * 60);
    if (seconds < 10) { status.textContent = 'Enter minutes from 0.2 to 1,440 (24 hours).'; return; }
    try {
      const timer = await api('/timers', { requestId: crypto.randomUUID(), seconds, label: label.value.trim() || null });
      if (token !== generation) return;
      status.textContent = `${timer.label} started.`; label.value = ''; await load();
    } catch (error) { if (token === generation) status.textContent = refusal(error); }
  }
  // TB-M1: clearing resets every reused element, so nothing from before (a status, a draft label, the list) can reappear.
  return { load, clear() { generation++; status.textContent = ''; label.value = ''; minutes.value = '10'; list.replaceChildren(); card.replaceChildren(); } };
}
