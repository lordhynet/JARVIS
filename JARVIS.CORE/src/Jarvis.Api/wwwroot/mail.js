// ADR 0094 slice 1: Gmail sign-in and connected accounts, in Connections. Core keeps the accounts, the sign-in state and the protected
// sign-ins; the browser holds nothing but what is on screen. Google's consent page opens in a new tab and returns to the static
// /mail-callback.html, which removes the code from its address and hands it back here over a same-origin BroadcastChannel; only the tab
// that started that sign-in (matching its state) posts it to Core, with owner step-up. If owner access expired while the owner was at
// Google, the code waits here until the owner unlocks it again. Text enters the DOM through textContent only. No mail is read or sent.
export const SIGN_IN_CHANNEL = 'jarvis-mail-signin';

export function initMail({ api, node, button, notice }) {
  const card = node('div', '', 'card'); card.id = 'gmail';
  document.querySelector('[data-panel=settings]').append(card);
  let generation = 0, epoch = null, status = null, pending = null, waiting = null, open = null;
  const message = node('p', '', 'muted'); message.setAttribute('role', 'status'); message.setAttribute('aria-live', 'polite');
  const channel = typeof BroadcastChannel === 'function' ? new BroadcastChannel(SIGN_IN_CHANNEL) : null;
  const write = (path, body) => api(path, body, 'POST', false, { 'X-Jarvis-Data-Epoch': String(epoch) });
  const expired = error => error?.ownerAccess || (error?.status === 403 && /owner (elevation|access)/i.test(error.message || ''));

  channel?.addEventListener('message', event => {
    const reply = event.data;
    if (!pending || reply?.type !== 'google-reply' || typeof reply.state !== 'string' || reply.state !== pending.state) return;
    channel.postMessage({ type: 'received', state: reply.state });
    const started = pending; pending = null; open = null;
    if (typeof reply.code !== 'string' || !reply.code) { message.textContent = 'Google sign-in was cancelled or refused. Nothing was connected.'; draw(); return; }
    finish({ code: reply.code, state: reply.state, label: started.label });
  });

  async function finish(reply) {
    const token = generation; waiting = null; message.textContent = `Finishing the Gmail connection for “${reply.label}”…`; draw();
    try {
      const account = await write('/mail/google/complete', { code: reply.code, state: reply.state });
      if (token !== generation) return;
      message.textContent = account.canSend ? `Connected ${account.address}. JARVIS can read it, and later can send from it only with your approval.`
        : `Connected ${account.address} read-only: Google didn't allow sending.`;
      await load(false);
    } catch (error) {
      if (token !== generation) return;
      // ADR 0094 review note: owner access lasts five minutes, the sign-in ten. Keep the code and ask the owner to unlock again.
      if (expired(error)) { waiting = reply; message.textContent = 'Owner access expired while you were at Google. Enter the owner key under Browser access, then choose Finish connecting.'; }
      else { message.textContent = error.message; notice(error.message, true); }
      draw();
    }
  }

  async function start(label) {
    if (epoch === null) throw Error('Open Connections again before connecting Gmail.');
    const token = generation;
    const begun = await write('/mail/google/sign-in', { label });
    if (token !== generation) return;
    pending = { state: new URL(begun.authorizationUrl).searchParams.get('state'), label }; waiting = null;
    open = begun.authorizationUrl;
    message.textContent = `Continue to Google to sign in to the account for “${label}”. Come back to this tab when Google is done. The sign-in expires at ${new Date(begun.expiresAt).toLocaleTimeString()}.`;
    draw();
  }

  function account(a) {
    const item = node('div', '', 'list-item'); item.dataset.mailAccount = a.id;
    const needsSignIn = a.state === 'needs-sign-in';
    item.append(node('strong', `${a.label} · ${a.address}`),
      node('p', needsSignIn ? 'Sign in again: Google no longer accepts JARVIS’s sign-in for this account.' : a.canSend ? 'Connected: read, and send only with your approval (not yet available).' : 'Connected read-only.'));
    const row = node('div', '', 'row wrap');
    if (needsSignIn) row.append(button('Sign in again', () => start(a.label)));
    else row.append(button('Check', async () => {
      const token = generation; const checked = await write(`/mail/accounts/${a.id}/check`);
      if (token !== generation) return;
      message.textContent = checked.state === 'needs-sign-in' ? `${checked.label}: sign in again.` : `${checked.label}: Google accepts JARVIS’s sign-in.`;
      await load(false);
    }));
    row.append(button('Disconnect', async () => {
      if (!confirm(`Disconnect ${a.address}? JARVIS deletes its sign-in now and asks Google to remove its access.`)) return;
      const token = generation; const receipt = await write(`/mail/accounts/${a.id}/disconnect`, { expectedRevision: a.revision });
      if (token !== generation) return;
      message.textContent = receipt.revocation === 'unconfirmed' ? `Disconnected “${receipt.label}”. ${receipt.advice}` : `Disconnected “${receipt.label}”.`;
      await load(false);
    }));
    item.append(row); return item;
  }

  function draw() {
    card.replaceChildren(node('h2', 'Gmail'));
    if (!status) { card.append(message); return; }
    card.append(node('p', 'JARVIS asks Google for permission to read your email and to send email you approve. Nothing is copied or sent yet.', 'muted'));
    if (!status.configured) { card.append(node('p', status.problem || 'Gmail isn’t set up on this Core.'), message); return; }
    const list = node('div', '', 'list');
    if (!status.accounts.length) list.append(node('p', 'No Gmail accounts connected.', 'muted'));
    for (const a of status.accounts) list.append(account(a));
    card.append(list);
    if (status.accounts.length < status.maxAccounts) {
      const form = node('form', '', 'row wrap'); const label = node('label', 'Label for the account'); const input = node('input');
      input.maxLength = 40; input.required = true; input.placeholder = 'personal, jobs…'; label.append(input);
      const connect = node('button', 'Connect Gmail', 'primary'); connect.type = 'submit'; form.append(label, connect);
      form.addEventListener('submit', async event => {
        event.preventDefault(); connect.disabled = true;
        try { await start(input.value.trim()); } catch (error) { message.textContent = error.message; notice(error.message, true); } finally { connect.disabled = false; }
      });
      card.append(form);
    } else card.append(node('p', `You have ${status.maxAccounts} Gmail accounts connected, the most JARVIS keeps.`, 'muted'));
    if (open) {
      const link = node('a', 'Continue to Google'); link.href = open; link.target = '_blank'; link.rel = 'noopener noreferrer'; link.className = 'button primary';
      card.append(link);
    }
    if (waiting) {
      const again = waiting; card.append(button('Finish connecting', () => finish(again)));
    }
    card.append(message);
  }

  async function load(clearMessage = true) {
    const token = ++generation;
    const [privacy, current] = await Promise.all([api('/privacy/status'), api('/mail/status')]);
    if (token !== generation) return;
    epoch = privacy.epoch; status = current; if (clearMessage && !pending && !waiting) message.textContent = '';
    draw();
  }

  return {
    load,
    clear() { generation++; epoch = null; status = null; pending = null; waiting = null; open = null; message.textContent = ''; card.replaceChildren(); },
  };
}
